using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.PeerSync;

public sealed partial class DirectPeerPairingSession
{
    /// <summary>Offers the exact retained native media manifest of the authenticated recipient's admitted baseline.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment checks live consent before the header and every manifest block.</remarks>
    internal async Task ServeNativeMediaManifestAsync(DirectPeerControlFrame frame, IDirectNativeMediaSource source, CancellationToken token)
    {
        var request = DirectNativeMediaWire.ReadManifestPull(frame);
        if (request.Scope.Baseline.OriginInstanceId != local.InstanceId) return;
        var admission = await source.ReadAsync(request, null, local, Peer, token).ConfigureAwait(false);
        if (admission is null || !NativeReplicaMedia.IsApproved(admission.Approval) || admission.Approval.Manifest.Scope != request.Scope)
            return;
        var body = JsonSerializer.SerializeToUtf8Bytes(admission.Approval.Manifest, NativeReplicaMediaJson.Default.NativeReplicaMediaManifest);
        var digest = admission.Approval.ApprovedManifestDigest;
        if (!await source.AllowsAsync(request, digest, admission.ApprovedRoot, local, Peer, token).ConfigureAwait(false)) return;
        await channel.WriteAsync(new(DirectPeerControlKind.NativeMediaManifest, frame.ScopeId, frame.CorrelationId,
            DirectNativeMediaWire.WriteManifestHeader(new(body.Length, digest))), token).ConfigureAwait(false);
        for (var offset = 0; offset < body.Length;)
        {
            if (!await source.AllowsAsync(request, digest, admission.ApprovedRoot, local, Peer, token).ConfigureAwait(false)) return;
            var count = Math.Min(DirectNativeMediaWire.ChunkBytes, body.Length - offset);
            await channel.WriteAsync(new(DirectPeerControlKind.NativeMediaManifestChunk, frame.ScopeId, frame.CorrelationId,
                DirectNativeMediaWire.WriteManifestChunk(offset, body.AsSpan(offset, count))), token).ConfigureAwait(false);
            offset += count;
        }
    }

    /// <summary>Checks the offered media against the receiver's exact approved native baseline before durable admission.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume bounds the manifest using preapproved paths and memberships.</remarks>
    internal async Task<Outcome<NativeApprovedReplicaMedia>> PullNativeMediaManifestAsync(DirectNativeMediaRequest request,
        NativeApprovedReplicaBaseline baseline, IDirectNativeMediaReceiver receiver, CancellationToken token)
    {
        try
        {
            if (request.Scope != NativeReplicaMedia.ScopeFor(baseline) || request.Scope.Baseline.OriginInstanceId != Peer.InstanceId ||
                !string.Equals(baseline.ApprovedIntentDigest, NativeReplicaProvisioning.ComputeDigest(baseline.Intent), StringComparison.Ordinal))
                return MediaInvalid<NativeApprovedReplicaMedia>("native-media-baseline-mismatch");
            if (!await receiver.AllowsManifestAsync(request, local, Peer, token).ConfigureAwait(false))
                return new Outcome<NativeApprovedReplicaMedia>.Conflict("native-media-authority-changed", null);
            var maximum = MaximumNativeManifestLength(request.Scope, baseline.Intent.Records);
            var agreement = request.Scope.Baseline.AgreementId;
            var correlation = Guid.NewGuid();
            await channel.WriteAsync(new(DirectPeerControlKind.NativeMediaManifestPull, agreement, correlation,
                DirectNativeMediaWire.WriteManifestPull(request)), token).ConfigureAwait(false);
            var header = DirectNativeMediaWire.ReadManifestHeader(await ReadNativeMediaResponseAsync(DirectPeerControlKind.NativeMediaManifest,
                agreement, correlation, token).ConfigureAwait(false));
            if (header.Length > maximum) return MediaInvalid<NativeApprovedReplicaMedia>("native-media-manifest-length-invalid");
            var manifest = await ReadNativeMediaManifestAsync(request, receiver, correlation, header, token).ConfigureAwait(false);
            if (manifest is null) return new Outcome<NativeApprovedReplicaMedia>.Conflict("native-media-authority-changed", null);
            if (!NativeReplicaMedia.MatchesBaseline(manifest, baseline))
                return MediaInvalid<NativeApprovedReplicaMedia>("native-media-manifest-membership-invalid");
            var saved = await receiver.AdmitManifestAsync(request, manifest, local, Peer, token).ConfigureAwait(false);
            if (saved is Outcome<NativeApprovedReplicaMedia>.Success { Value: var retained } &&
                (!NativeReplicaMedia.IsApproved(retained) || retained.Manifest.Scope != request.Scope ||
                 !string.Equals(retained.ApprovedManifestDigest, manifest.ApprovedManifestDigest, StringComparison.Ordinal)))
                return new Outcome<NativeApprovedReplicaMedia>.Conflict("native-media-manifest-owner-changed", null);
            return saved;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return new Outcome<NativeApprovedReplicaMedia>.Cancelled(); }
        catch (Exception error) when (error is InvalidDataException or JsonException)
        { return MediaInvalid<NativeApprovedReplicaMedia>("native-media-manifest-unavailable"); }
        catch (IOException) { return new Outcome<NativeApprovedReplicaMedia>.DependencyFailure("native-media-exchange-unavailable", true); }
    }

    /// <summary>Opens one exact admitted source file and serves its original bounded ranges under current consent.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume retains the safely opened stream and authorizes each requested chunk.</remarks>
    internal async Task ServeNativeMediaFileAsync(DirectPeerControlFrame frame, IDirectNativeMediaSource source, CancellationToken token)
    {
        var request = DirectNativeMediaWire.ReadFileOpen(frame);
        var scope = request.Baseline.Scope;
        if (scope.Baseline.OriginInstanceId != local.InstanceId) return;
        var admission = await source.ReadAsync(request.Baseline, request.ApprovedManifestDigest, local, Peer, token).ConfigureAwait(false);
        if (admission is null || !NativeReplicaMedia.IsApproved(admission.Approval) || admission.Approval.Manifest.Scope != scope ||
            !string.Equals(admission.Approval.ApprovedManifestDigest, request.ApprovedManifestDigest, StringComparison.Ordinal) ||
            admission.Approval.Manifest.Files.FirstOrDefault(file => file.FileId == request.FileId) is not { } file)
            return;
        if (!await CanServeFileAsync(source, request, admission.ApprovedRoot, token).ConfigureAwait(false)) return;
        using var sender = await NativeReplicaMediaOwner.OpenSourceAsync(admission.ApprovedRoot, admission.Approval, file.FileId, token).ConfigureAwait(false);
        if (!await CanServeFileAsync(source, request, admission.ApprovedRoot, token).ConfigureAwait(false)) return;
        await channel.WriteAsync(new(DirectPeerControlKind.NativeMediaFileReady, frame.ScopeId, frame.CorrelationId,
            DirectNativeMediaWire.WriteFileReady(new(request.Key, file.Length, file.Sha256))), token).ConfigureAwait(false);
        long? position = null;
        while (await channel.ReadAsync(token).ConfigureAwait(false) is { } incoming)
        {
            if (incoming.Kind != DirectPeerControlKind.NativeMediaRead || incoming.ScopeId != frame.ScopeId)
                throw new InvalidDataException("The native media read is outside the requested stream.");
            var read = DirectNativeMediaWire.ReadRequest(incoming.Payload, scope);
            if (read.File != request.Key || position.HasValue && position != read.Offset ||
                !string.Equals(read.ContentSha256, file.Sha256, StringComparison.Ordinal))
                throw new InvalidDataException("The native media read does not match the current file.");
            if (!await CanServeFileAsync(source, request, admission.ApprovedRoot, token).ConfigureAwait(false)) return;
            var range = await sender.ReadAsync(request.Key, read.Offset, read.Count, token).ConfigureAwait(false);
            if (!await CanServeFileAsync(source, request, admission.ApprovedRoot, token).ConfigureAwait(false)) return;
            await channel.WriteAsync(new(DirectPeerControlKind.NativeMediaRange, frame.ScopeId, incoming.CorrelationId,
                DirectNativeMediaWire.WriteRange(range)), token).ConfigureAwait(false);
            position = read.Offset + read.Count;
            if (position == file.Length) return;
        }
    }

    /// <summary>Deserializes only the exact identity and byte count announced for this manifest.</summary>
    private async Task<NativeApprovedReplicaMedia?> ReadNativeMediaManifestAsync(DirectNativeMediaRequest request,
        IDirectNativeMediaReceiver receiver, Guid correlation, DirectNativeMediaManifestHeader header, CancellationToken token)
    {
        using var content = new MemoryStream();
        while (content.Position < header.Length)
        {
            if (!await receiver.AllowsManifestAsync(request, local, Peer, token).ConfigureAwait(false)) return null;
            var frame = await ReadNativeMediaResponseAsync(DirectPeerControlKind.NativeMediaManifestChunk, request.Scope.Baseline.AgreementId,
                correlation, token).ConfigureAwait(false);
            content.Write(DirectNativeMediaWire.ReadManifestChunk(frame, content.Position, header.Length));
        }
        content.Position = 0;
        var digest = Convert.ToHexString(await SHA256.HashDataAsync(content, token).ConfigureAwait(false));
        if (!string.Equals(digest, header.Sha256, StringComparison.Ordinal))
            throw new InvalidDataException("The native media manifest digest changed on the wire.");
        content.Position = 0;
        var manifest = await JsonSerializer.DeserializeAsync(content, NativeReplicaMediaJson.Default.NativeReplicaMediaManifest, token).ConfigureAwait(false)
            ?? throw new InvalidDataException("The native media manifest was absent.");
        return new(manifest, digest);
    }

    /// <summary>Derives the maximum legal JSON body from exact paths and members already present in the approved metadata.</summary>
    private static int MaximumNativeManifestLength(NativeReplicaMediaScope scope, IReadOnlyList<NativeReplicaBaselineEntry> records)
    {
        var digest = new string('0', 64);
        var maxFileId = new Guid("ffffffff-ffff-ffff-ffff-ffffffffffff");
        var files = records.Where(entry => entry.Record.Kind == NativeEntityKind.Item && entry.Record.RelativeAudioPath is not null)
            .GroupBy(entry => entry.Record.RelativeAudioPath!, StringComparer.Ordinal).Select(group => new NativeReplicaMediaFile(maxFileId,
                group.Key, long.MaxValue, digest, group.Select(entry => entry.StableEntityId).ToArray())).ToArray();
        return JsonSerializer.SerializeToUtf8Bytes(new NativeReplicaMediaManifest(1, scope, files),
            NativeReplicaMediaJson.Default.NativeReplicaMediaManifest).Length;
    }

    private Task<bool> CanServeFileAsync(IDirectNativeMediaSource source, DirectNativeMediaFileRequest request, string approvedRoot,
        CancellationToken token) => source.AllowsAsync(request.Baseline, request.ApprovedManifestDigest, approvedRoot, local, Peer, token);

    private async Task<ImmutableArray<byte>> ReadNativeMediaResponseAsync(DirectPeerControlKind kind, Guid agreement, Guid correlation,
        CancellationToken token)
    {
        var frame = await channel.ReadAsync(token).ConfigureAwait(false) ?? throw new EndOfStreamException("The native media connection closed.");
        if (frame.Kind != kind || frame.ScopeId != agreement || frame.CorrelationId != correlation)
            throw new InvalidDataException("The native media response does not match the authenticated request.");
        return frame.Payload;
    }

    private static Outcome<T> MediaInvalid<T>(string code) => new Outcome<T>.Invalid([new(code)]);
}
