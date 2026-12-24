using System.Security.Cryptography;
using System.Text.Json;
using BeetsMan.Desktop.Adapters.Configuration;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.PeerSync;

/// <summary>Captures and reopens the exact metadata snapshot for the mutually enrolled Direct recipient.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume pins the initial native records, listener records and outbox position across transfer retries.</remarks>
internal sealed class DirectNativeBaselineSource(LiteDbDesktopPlaylistStore store, INativeEditOutbox outbox, NativeWorkspaceCatalog catalog,
    string stageRoot)
{
    /// <summary>Opens a private, verified wire snapshot after checking the live signed consent and source binding.</summary>
    internal async Task<DirectNativeBaselinePayload?> OpenAsync(DirectNativeBaselinePull pull, DirectPeerPublicIdentity local,
        DirectPeerPublicIdentity recipient, CancellationToken token)
    {
        if (pull.AgreementId == Guid.Empty || pull.SnapshotId == Guid.Empty || pull.Offset < 0)
            return null;
        var source = await store.ReadDirectNativeSourceAsync(pull.AgreementId, pull.ScopeDigest, local, recipient, token, enroll: true)
            .ConfigureAwait(false);
        if (source is not Outcome<DirectNativeSourceBinding>.Success { Value: var admitted })
            return null;

        Directory.CreateDirectory(stageRoot);
        var path = Path.Combine(stageRoot, $"{pull.AgreementId:N}-{pull.SnapshotId:N}.native-baseline");
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(Path.GetFullPath(path), DesktopBootstrapEnvironment.ResolvePhysicalPath(path), comparison))
            return null;
        if (!File.Exists(path))
        {
            if (pull.Offset != 0)
                return null;
            var manifest = await CaptureAsync(pull, admitted, local, recipient, token).ConfigureAwait(false);
            if (manifest is null)
                return null;
            await PublishAsync(path, manifest, token).ConfigureAwait(false);
        }
        return await ReadAsync(path, pull, admitted, local.InstanceId, recipient.InstanceId, token).ConfigureAwait(false);
    }

    /// <summary>Fences each source range against current scope, revocation and the still selected native owner.</summary>
    internal async Task<bool> AllowsRangeAsync(DirectNativeBaselinePull pull, DirectNativeBaselinePayload payload, DirectPeerPublicIdentity local,
        DirectPeerPublicIdentity recipient, CancellationToken token)
    {
        var allowed = await store.ReadDirectNativeSourceAsync(pull.AgreementId, pull.ScopeDigest, local, recipient, token).ConfigureAwait(false);
        return allowed is Outcome<DirectNativeSourceBinding>.Success { Value: var verified } && verified == payload.Source;
    }

    /// <summary>Pins the authenticated recipient's durable native publication receipt for subsequent media admission.</summary>
    internal async Task<bool> ConfirmRecipientAsync(DirectNativeBaselinePull pull, DirectNativeBaselinePayload payload,
        DirectNativePeerBaselineReceipt receipt, DirectPeerPublicIdentity local, DirectPeerPublicIdentity recipient, CancellationToken token) =>
        await store.ConfirmDirectNativeBaselineRecipientAsync(pull, payload.Source, receipt, local, recipient, token).ConfigureAwait(false) is
            Outcome<bool>.Success { Value: true };

    private async Task<NativeReplicaBaselineManifest?> CaptureAsync(DirectNativeBaselinePull pull, DirectNativeSourceBinding source,
        DirectPeerPublicIdentity local, DirectPeerPublicIdentity recipient, CancellationToken token)
    {
        var library = source.Binding.LibraryId;
        var before = await outbox.ReadNativeEditDeliveryPositionAsync(library, pull.AgreementId, local.InstanceId, token).ConfigureAwait(false);
        if (before is not Outcome<long>.Success { Value: var position })
            return null;
        var inspected = await catalog.ReadAsync(source.Binding, token).ConfigureAwait(false);
        if (inspected is not Outcome<NativeWorkspaceRows>.Success { Value: var snapshot })
            return null;
        var listeners = await store.ReadDirectNativeSourceListenersAsync(source, snapshot, token).ConfigureAwait(false);
        if (listeners is not Outcome<DirectNativeSourceListenerSnapshot>.Success { Value: var captured })
            return null;
        var after = await outbox.ReadNativeEditDeliveryPositionAsync(library, pull.AgreementId, local.InstanceId, token).ConfigureAwait(false);
        if (after is not Outcome<long>.Success { Value: var current } || current != position)
            return null;
        var authority = await store.ReadDirectNativeSourceAsync(pull.AgreementId, pull.ScopeDigest, local, recipient, token).ConfigureAwait(false);
        if (authority is not Outcome<DirectNativeSourceBinding>.Success { Value: var confirmed } || confirmed != source)
            return null;
        var manifest = new NativeReplicaBaselineManifest(1, new(library, pull.AgreementId, local.InstanceId, pull.SnapshotId),
            recipient.InstanceId, source.AgreementRevision, source.ScopeDigest, position, [.. snapshot.NativeRecords], [.. captured.Records], captured.Retired);
        return NativeReplicaBaselineProtocol.IsValid(manifest) ? manifest : null;
    }

    private static async Task PublishAsync(string path, NativeReplicaBaselineManifest manifest, CancellationToken token)
    {
        var temporary = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true))
            {
                await JsonSerializer.SerializeAsync(file, manifest, NativeReplicaBaselineJson.Default.NativeReplicaBaselineManifest, token)
                    .ConfigureAwait(false);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, path);
        }
        catch (IOException) when (File.Exists(path))
        {
            // The first complete capture owns this snapshot ID.
        }
        finally { File.Delete(temporary); }
    }

    private static async Task<DirectNativeBaselinePayload?> ReadAsync(string path, DirectNativeBaselinePull pull, DirectNativeSourceBinding source,
        Guid local, Guid recipient, CancellationToken token)
    {
        var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, useAsync: true);
        var handedOff = false;
        try
        {
            var saved = await JsonSerializer.DeserializeAsync(file, NativeReplicaBaselineJson.Default.NativeReplicaBaselineManifest, token)
                .ConfigureAwait(false);
            if (!NativeReplicaBaselineProtocol.IsValid(saved) || saved!.Scope != new NativeReplicaOperationKey(source.Binding.LibraryId,
                pull.AgreementId, local, pull.SnapshotId) || saved.RecipientInstanceId != recipient || saved.AgreementRevision != source.AgreementRevision ||
                !string.Equals(saved.ApprovedScopeDigest, pull.ScopeDigest, StringComparison.Ordinal) || pull.Offset > file.Length)
                return null;
            file.Position = 0;
            var sha = Convert.ToHexString(await SHA256.HashDataAsync(file, token).ConfigureAwait(false));
            if (!string.Equals(sha, NativeReplicaBaselineProtocol.Digest(saved), StringComparison.Ordinal))
                return null;
            file.Position = pull.Offset;
            handedOff = true;
            return new(file, source, sha);
        }
        finally
        {
            if (!handedOff)
                await file.DisposeAsync().ConfigureAwait(false);
        }
    }
}

/// <summary>Addresses a recipient's specific Direct snapshot and next requested byte.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume resumes against the original complete native manifest scope.</remarks>
internal sealed record DirectNativeBaselinePull(Guid AgreementId, string ScopeDigest, Guid SnapshotId, long Offset);

/// <summary>Owns the pinned private manifest stream during an authenticated Direct exchange.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment fences each response against the same verified source binding.</remarks>
internal sealed record DirectNativeBaselinePayload(FileStream Stream, DirectNativeSourceBinding Source, string Sha256) : IAsyncDisposable
{
    /// <inheritdoc />
    public ValueTask DisposeAsync() => Stream.DisposeAsync();
}
