using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BeetsMan.Desktop.Adapters.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.PeerSync;

public sealed partial class DirectPeerPairingSession
{
    /// <summary>Streams only the authenticated recipient's pinned native snapshot.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment checks the current complete consent before any offer or resumed bytes.</remarks>
    internal async Task ServeNativeBaselineAsync(DirectPeerControlFrame request, DirectNativeBaselineSource source, CancellationToken wire,
        CancellationToken durable)
    {
        var pull = DirectNativeBaselineWire.ReadPull(request);
        await using var payload = await source.OpenAsync(pull, local, Peer, durable).ConfigureAwait(false);
        if (payload is null)
            return;
        var length = payload.Stream.Length;
        var scope = request.ScopeId;
        var correlation = request.CorrelationId;
        var header = DirectNativeBaselineWire.WriteHeader(new(pull.SnapshotId, length, payload.Sha256));
        await channel.WriteAsync(new(DirectPeerControlKind.NativeBaselineManifest, scope, correlation, header), wire).ConfigureAwait(false);
        var buffer = new byte[DirectNativeBaselineWire.ChunkBytes];
        while (payload.Stream.Position < length)
        {
            if (!await source.AllowsRangeAsync(pull, payload, local, Peer, wire).ConfigureAwait(false))
                return;
            var at = payload.Stream.Position;
            var count = (int)Math.Min(buffer.Length, length - at);
            await payload.Stream.ReadExactlyAsync(buffer.AsMemory(0, count), wire).ConfigureAwait(false);
            await channel.WriteAsync(new(DirectPeerControlKind.NativeBaselineChunk, scope, correlation,
                DirectNativeBaselineWire.WriteChunk(at, buffer.AsSpan(0, count))), wire).ConfigureAwait(false);
        }
        var applied = await ReadResponseAsync(DirectPeerControlKind.NativeBaselineApplied, scope, correlation, wire).ConfigureAwait(false);
        var observed = DirectNativeBaselineWire.ReadReceipt(applied);
        if (observed.LocalCatalogId != Guid.Empty && string.Equals(observed.ManifestDigest, payload.Sha256, StringComparison.Ordinal) &&
            await source.ConfirmRecipientAsync(pull, payload, observed, local, Peer, durable).ConfigureAwait(false))
            await channel.WriteAsync(new(DirectPeerControlKind.NativeBaselineApplied, scope, correlation, applied), wire).ConfigureAwait(false);
    }

    /// <summary>Resumes a private snapshot file and sends its receipt only after durable native publication.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume checks the complete byte digest and both owner identities before publishing.</remarks>
    internal async Task<Outcome<DirectNativeBaselineReceipt>> PullNativeBaselineAsync(DirectNativeBaselinePull pull, string stagePath,
        Func<NativeReplicaBaselineManifest, CancellationToken, Task<Outcome<DirectNativeBaselineReceipt>>> publish,
        CancellationToken token, CancellationToken durable)
    {
        var scope = pull.AgreementId;
        var correlation = Guid.NewGuid();
        var authorityPath = stagePath + ".sha256";
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(Path.GetFullPath(stagePath), DesktopBootstrapEnvironment.ResolvePhysicalPath(stagePath), comparison) ||
            !string.Equals(Path.GetFullPath(authorityPath), DesktopBootstrapEnvironment.ResolvePhysicalPath(authorityPath), comparison))
            return new Outcome<DirectNativeBaselineReceipt>.Invalid([new("native-replica-staged-manifest-path-invalid")]);
        var priorLength = File.Exists(stagePath) ? new FileInfo(stagePath).Length : 0L;
        if (priorLength > 0 && !File.Exists(authorityPath))
            return new Outcome<DirectNativeBaselineReceipt>.Conflict("native-replica-staged-manifest-owner-missing", null);
        pull = pull with { Offset = priorLength };
        await channel.WriteAsync(new(DirectPeerControlKind.NativeBaselinePull, scope, correlation, DirectNativeBaselineWire.WritePull(pull)), token)
            .ConfigureAwait(false);
        var announced = DirectNativeBaselineWire.ReadHeader(
            await ReadResponseAsync(DirectPeerControlKind.NativeBaselineManifest, scope, correlation, token).ConfigureAwait(false));
        if (announced.SnapshotId != pull.SnapshotId || announced.Length <= 0 || priorLength > announced.Length)
            return new Outcome<DirectNativeBaselineReceipt>.Conflict("native-replica-announced-manifest-changed", null);

        var sealedHeader = FormattableString.Invariant($"{scope:N}/{pull.ScopeDigest}/{Peer.InstanceId:N}/{local.InstanceId:N}/{pull.SnapshotId:N}/{announced.Length}/{announced.Sha256}");
        if (!await RetainManifestHeaderAsync(authorityPath, sealedHeader, token).ConfigureAwait(false))
            return new Outcome<DirectNativeBaselineReceipt>.Conflict("native-replica-staged-manifest-owner-changed", null);
        await using var staged = new FileStream(stagePath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None,
            DirectNativeBaselineWire.ChunkBytes, useAsync: true);
        if (staged.Length != priorLength)
            return new Outcome<DirectNativeBaselineReceipt>.Conflict("native-replica-staging-position-changed", null);
        staged.Position = priorLength;
        while (staged.Position < announced.Length)
        {
            var chunk = await ReadResponseAsync(DirectPeerControlKind.NativeBaselineChunk, scope, correlation, token).ConfigureAwait(false);
            if (!DirectNativeBaselineWire.IsExpectedChunk(chunk, staged.Position, announced.Length))
                return new Outcome<DirectNativeBaselineReceipt>.Invalid([new("native-replica-baseline-chunk-invalid")]);
            await staged.WriteAsync(chunk.AsMemory()[DirectNativeBaselineWire.ChunkPrefix..], token).ConfigureAwait(false);
            staged.Flush(flushToDisk: true);
        }

        staged.Position = 0;
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(staged, token).ConfigureAwait(false));
        if (!string.Equals(hash, announced.Sha256, StringComparison.Ordinal))
            return new Outcome<DirectNativeBaselineReceipt>.Conflict("native-replica-staged-manifest-digest-mismatch", null);
        staged.Position = 0;
        var manifest = await JsonSerializer.DeserializeAsync(staged, NativeReplicaBaselineJson.Default.NativeReplicaBaselineManifest, token)
            .ConfigureAwait(false);
        if (!NativeReplicaBaselineProtocol.IsValid(manifest) || manifest!.Scope.AgreementId != scope ||
            manifest.Scope.OperationId != pull.SnapshotId || manifest.Scope.OriginInstanceId != Peer.InstanceId ||
            manifest.RecipientInstanceId != local.InstanceId || !string.Equals(manifest.ApprovedScopeDigest, pull.ScopeDigest, StringComparison.Ordinal) ||
            !string.Equals(NativeReplicaBaselineProtocol.Digest(manifest), hash, StringComparison.Ordinal))
            return new Outcome<DirectNativeBaselineReceipt>.Invalid([new("native-replica-source-manifest-invalid")]);

        var published = await publish(manifest, durable).ConfigureAwait(false);
        if (published is not Outcome<DirectNativeBaselineReceipt>.Success { Value: var readback })
            return published;
        var receipt = DirectNativeBaselineWire.WriteReceipt(hash, readback.LocalCatalogId, readback.ApprovalDigest);
        await channel.WriteAsync(new(DirectPeerControlKind.NativeBaselineApplied, scope, correlation, receipt), token).ConfigureAwait(false);
        var accepted = await ReadResponseAsync(DirectPeerControlKind.NativeBaselineApplied, scope, correlation, token).ConfigureAwait(false);
        if (!receipt.AsSpan().SequenceEqual(accepted.AsSpan()))
            throw new InvalidDataException("The Direct peer returned a different native baseline receipt.");
        return published;
    }

    private static async Task<bool> RetainManifestHeaderAsync(string path, string expected, CancellationToken token)
    {
        if (File.Exists(path))
            return string.Equals(await File.ReadAllTextAsync(path, token).ConfigureAwait(false), expected, StringComparison.Ordinal);
        var temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, useAsync: true))
            {
                await file.WriteAsync(Encoding.UTF8.GetBytes(expected), token).ConfigureAwait(false);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, path);
            return true;
        }
        catch (IOException) when (File.Exists(path))
        {
            return string.Equals(await File.ReadAllTextAsync(path, token).ConfigureAwait(false), expected, StringComparison.Ordinal);
        }
        finally { File.Delete(temporary); }
    }
}
