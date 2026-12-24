using System.Security.Cryptography;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Host.Application;

/// <summary>Reconciles immutable Registered edit audio after the owning ordered metadata publication.</summary>
/// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-native-pending-track and ac-durable-reconciliation keep partial uploads private and scope every range to the exact publication.</remarks>
internal sealed class HostRegisteredEditMedia(string stageRoot, IHostRegisteredEditMediaStore store)
{
    private readonly SemaphoreSlim lane = new(1, 1);

    internal Task<HostOutcome<RegisteredNativeEditMediaProgress>> UploadAsync(Guid library, AuthenticatedHostInstance caller,
        UploadRegisteredNativeEditMediaRange request, CancellationToken token) =>
        OnLaneAsync<RegisteredNativeEditMediaProgress>(async () =>
        {
            if (request is null || !RegisteredNativeEditMediaProtocol.IsReference(request.Reference) ||
                !RegisteredNativeEditMediaProtocol.IsRange(request.Reference, request.Offset, request.Bytes, request.Sha256))
                return Conflict<RegisteredNativeEditMediaProgress>("registered-edit-media-range-invalid");
            if (library != caller.LibraryId || request.Reference.Metadata.LibraryId != library)
                return new HostOutcome<RegisteredNativeEditMediaProgress>.Forbidden();
            return await UploadOnLaneAsync(request, caller, token).ConfigureAwait(false);
        }, token);

    internal Task<HostOutcome<RegisteredNativeEditMediaRange>> ReadRangeAsync(Guid library, AuthenticatedHostInstance caller,
        ReadRegisteredNativeEditMediaRange request, CancellationToken token) =>
        OnLaneAsync<RegisteredNativeEditMediaRange>(async () =>
        {
            if (request is null || !RegisteredNativeEditMediaProtocol.IsReference(request.Reference) ||
                !RegisteredNativeEditMediaProtocol.IsOffset(request.Reference, request.Offset))
                return Conflict<RegisteredNativeEditMediaRange>("registered-edit-media-range-invalid");
            if (library != caller.LibraryId || request.Reference.Metadata.LibraryId != library)
                return new HostOutcome<RegisteredNativeEditMediaRange>.Forbidden();
            return await ServeOnLaneAsync(request, caller, token).ConfigureAwait(false);
        }, token);

    internal Task<HostOutcome<IReadOnlyList<HostRegisteredEditMediaCheckpoint>>> ReadBaselineSourcesAsync(RegisteredNativeReplicaAudioRequest request,
        long checkpoint, AuthenticatedHostInstance caller, CancellationToken token) =>
        store.ReadBaselineSourcesAsync(request, checkpoint, caller, token);

    /// <summary>Reads only the independently measured published generation selected under the authorized baseline.</summary>
    internal async Task<NativeReplicaMediaRange> ReadBaselineRangeAsync(RegisteredNativeEditedBaselineSource source, NativeReplicaMediaFileKey key,
        NativeReplicaMediaFile file, long offset, byte[] expectedDigest, CancellationToken token)
    {
        using var slot = OpenStage(source.Reference, create: false);
        using var current = slot.OpenExisting();
        if (current is null || current.Length != file.Length || source.Reference.Media.Length != file.Length ||
            !string.Equals(source.Reference.Media.Sha256, file.Sha256, StringComparison.Ordinal))
            throw new InvalidDataException("The registered edit baseline source changed.");
        var bytes = new byte[(int)Math.Min(NativeReplicaMedia.RangeBytes, file.Length - offset)];
        var digest = Convert.ToHexString(expectedDigest);
        if (!await ReadExactRangeAsync(current, source.FileIdentity, offset, bytes, digest, token).ConfigureAwait(false))
            throw new InvalidDataException("The registered edit baseline range changed.");
        return new(key, offset, [.. bytes], digest);
    }

    /// <summary>Writes or idempotently reads one exact author range and independently persists its progress.</summary>
    private async Task<HostOutcome<RegisteredNativeEditMediaProgress>> UploadOnLaneAsync(UploadRegisteredNativeEditMediaRange request,
        AuthenticatedHostInstance caller, CancellationToken token)
    {
        var media = request.Reference;
        var checkedScope = await store.ReadAsync(request.Access, media, caller, author: true, token).ConfigureAwait(false);
        if (checkedScope is not HostOutcome<HostRegisteredEditMediaCheckpoint>.Success { Value: var previous })
            return checkedScope.PropagateFailure<RegisteredNativeEditMediaProgress>();
        if (request.Offset > previous.Progress.VerifiedBytes)
            return Conflict<RegisteredNativeEditMediaProgress>("registered-edit-media-offset-ahead");

        using var slot = OpenStage(media, create: request.Offset == previous.Progress.VerifiedBytes);
        if (request.Offset < previous.Progress.VerifiedBytes)
        {
            using var existing = slot.OpenExisting();
            return existing is not null && await MatchesRetainedRangeAsync(existing, previous, request.Offset, request.Sha256, token).ConfigureAwait(false)
                ? await ReadAuthorizedReplayAsync(request, caller, previous, token).ConfigureAwait(false)
                : Conflict<RegisteredNativeEditMediaProgress>("registered-edit-media-range-replay-mismatch");
        }

        using var file = slot.OpenStagingStream();
        var candidate = await AppendAsync(file, previous, request, token).ConfigureAwait(false);
        if (candidate is null)
            return Conflict<RegisteredNativeEditMediaProgress>("registered-edit-media-prefix-or-content-changed");
        var saved = await store.SaveAsync(request.Access, media, caller, previous, candidate, CancellationToken.None).ConfigureAwait(false);
        return saved is HostOutcome<HostRegisteredEditMediaCheckpoint>.Success { Value: var exact }
            ? new HostOutcome<RegisteredNativeEditMediaProgress>.Success(exact.Progress)
            : saved.PropagateFailure<RegisteredNativeEditMediaProgress>();
    }

    /// <summary>Preserves unexplained file bytes and verifies every admitted prefix before advancing the receipt.</summary>
    private static async Task<HostRegisteredEditMediaCheckpoint?> AppendAsync(FileStream file, HostRegisteredEditMediaCheckpoint prior,
        UploadRegisteredNativeEditMediaRange request, CancellationToken token)
    {
        var identity = DirectPeerAudioDestination.ReadOwnedAudioFileIdentity(file).Identity;
        var offset = prior.Progress.VerifiedBytes;
        var end = offset + request.Bytes.Length;
        if (file.Length < offset || file.Length > end ||
            prior.FileIdentity is not null && !string.Equals(prior.FileIdentity, identity, StringComparison.Ordinal))
            return null;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        if (!await VerifyPrefixAsync(file, prior, hash, token).ConfigureAwait(false))
            return null;
        var retained = checked((int)(file.Length - offset));
        if (retained > 0)
        {
            var partial = new byte[retained];
            await file.ReadExactlyAsync(partial, token).ConfigureAwait(false);
            if (!request.Bytes.AsSpan(0, retained).SequenceEqual(partial))
                return null;
        }

        hash.AppendData(request.Bytes);
        var digest = Convert.ToHexString(hash.GetCurrentHash());
        var complete = end == request.Reference.Media.Length;
        if (complete && !string.Equals(request.Reference.Media.Sha256, digest, StringComparison.Ordinal))
            return null;

        await file.WriteAsync(request.Bytes.AsMemory(retained), token).ConfigureAwait(false);
        file.Flush(flushToDisk: true);
        file.Position = offset;
        var reopened = new byte[request.Bytes.Length];
        await file.ReadExactlyAsync(reopened, token).ConfigureAwait(false);
        if (file.Length != end || !request.Bytes.AsSpan().SequenceEqual(reopened) ||
            !string.Equals(identity, DirectPeerAudioDestination.ReadOwnedAudioFileIdentity(file).Identity, StringComparison.Ordinal))
            return null;
        return new(new(request.Reference, end, digest, complete), identity,
            [.. prior.RangeDigests, .. Convert.FromHexString(request.Sha256)]);
    }

    /// <summary>Reconstructs the original verified prefix on reopen without adopting additional staged bytes.</summary>
    private static async Task<bool> VerifyPrefixAsync(FileStream file, HostRegisteredEditMediaCheckpoint prior, IncrementalHash hash, CancellationToken token)
    {
        file.Position = 0;
        var buffer = new byte[NativeReplicaMedia.RangeBytes];
        for (var remaining = prior.Progress.VerifiedBytes; remaining > 0;)
        {
            var count = (int)Math.Min(remaining, buffer.Length);
            await file.ReadExactlyAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            hash.AppendData(buffer.AsSpan(0, count));
            remaining -= count;
        }
        return string.Equals(Convert.ToHexString(hash.GetCurrentHash()), prior.Progress.PrefixSha256, StringComparison.Ordinal);
    }

    /// <summary>Rechecks active authority before acknowledging a previously accepted range.</summary>
    private async Task<HostOutcome<RegisteredNativeEditMediaProgress>> ReadAuthorizedReplayAsync(UploadRegisteredNativeEditMediaRange request,
        AuthenticatedHostInstance caller, HostRegisteredEditMediaCheckpoint previous, CancellationToken token)
    {
        var current = await store.ReadAsync(request.Access, request.Reference, caller, author: true, token).ConfigureAwait(false);
        return current is HostOutcome<HostRegisteredEditMediaCheckpoint>.Success { Value: var exact }
            ? exact.Matches(previous) ? new HostOutcome<RegisteredNativeEditMediaProgress>.Success(exact.Progress)
                : Conflict<RegisteredNativeEditMediaProgress>("registered-edit-media-checkpoint-changed")
            : current.PropagateFailure<RegisteredNativeEditMediaProgress>();
    }

    /// <summary>Returns a measured range from the exact complete spool only after a second live recipient authorization.</summary>
    private async Task<HostOutcome<RegisteredNativeEditMediaRange>> ServeOnLaneAsync(ReadRegisteredNativeEditMediaRange request,
        AuthenticatedHostInstance caller, CancellationToken token)
    {
        var initial = await store.ReadAsync(request.Access, request.Reference, caller, author: false, token).ConfigureAwait(false);
        if (initial is not HostOutcome<HostRegisteredEditMediaCheckpoint>.Success { Value: var source })
            return initial.PropagateFailure<RegisteredNativeEditMediaRange>();
        if (!source.Progress.Complete)
            return new HostOutcome<RegisteredNativeEditMediaRange>.Unavailable("registered-edit-media-pending");
        using var slot = OpenStage(request.Reference, create: false);
        using var file = slot.OpenExisting();
        if (file is null || file.Length != request.Reference.Media.Length)
            return Conflict<RegisteredNativeEditMediaRange>("registered-edit-media-spool-changed");

        var count = (int)Math.Min(NativeReplicaMedia.RangeBytes, request.Reference.Media.Length - request.Offset);
        var bytes = new byte[count];
        var digest = RangeDigest(source, request.Offset);
        if (!await ReadExactRangeAsync(file, source.FileIdentity, request.Offset, bytes, digest, token).ConfigureAwait(false))
            return Conflict<RegisteredNativeEditMediaRange>("registered-edit-media-spool-changed");

        var current = await store.ReadAsync(request.Access, request.Reference, caller, author: false, token).ConfigureAwait(false);
        return current is HostOutcome<HostRegisteredEditMediaCheckpoint>.Success { Value: var exact }
            ? exact.Matches(source) ? new HostOutcome<RegisteredNativeEditMediaRange>.Success(new(request.Reference, request.Offset, bytes, digest))
                : Conflict<RegisteredNativeEditMediaRange>("registered-edit-media-checkpoint-changed")
            : current.PropagateFailure<RegisteredNativeEditMediaRange>();
    }

    private static async Task<bool> MatchesRetainedRangeAsync(FileStream file, HostRegisteredEditMediaCheckpoint checkpoint, long offset,
        string digest, CancellationToken token)
    {
        var count = (int)Math.Min(NativeReplicaMedia.RangeBytes, checkpoint.Progress.Reference.Media.Length - offset);
        return offset + count <= checkpoint.Progress.VerifiedBytes && string.Equals(RangeDigest(checkpoint, offset), digest, StringComparison.Ordinal) &&
            await ReadExactRangeAsync(file, checkpoint.FileIdentity, offset, new byte[count], digest, token).ConfigureAwait(false);
    }

    private static async Task<bool> ReadExactRangeAsync(FileStream file, string? identity, long offset, byte[] bytes, string expected, CancellationToken token)
    {
        var observed = DirectPeerAudioDestination.ReadOwnedAudioFileIdentity(file);
        if (file.Length < offset + bytes.Length || !string.Equals(identity, observed.Identity, StringComparison.Ordinal))
            return false;
        file.Position = offset;
        await file.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        return observed == DirectPeerAudioDestination.ReadOwnedAudioFileIdentity(file) &&
            string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), expected, StringComparison.Ordinal);
    }

    private static string RangeDigest(HostRegisteredEditMediaCheckpoint checkpoint, long offset) =>
        Convert.ToHexString(checkpoint.RangeDigests.AsSpan(checked((int)(offset / NativeReplicaMedia.RangeBytes) * 32), 32));

    private DirectPeerAudioDestination OpenStage(RegisteredNativeEditMediaReference reference, bool create) =>
        DirectPeerAudioDestination.OpenStaging(stageRoot, reference.Metadata.AgreementId, RegisteredNativeEditMediaProtocol.TransferId(reference), create);

    private async Task<HostOutcome<TResult>> OnLaneAsync<TResult>(Func<Task<HostOutcome<TResult>>> work, CancellationToken token)
    {
        try
        {
            await lane.WaitAsync(token).ConfigureAwait(false);
            try { return await work().ConfigureAwait(false); }
            finally { lane.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return new HostOutcome<TResult>.Cancelled(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return new HostOutcome<TResult>.Unavailable("registered-edit-media-private-spool-unavailable");
        }
    }

    private static HostOutcome<TResult> Conflict<TResult>(string code) => new HostOutcome<TResult>.Rejected(code, Conflict: true);
}
