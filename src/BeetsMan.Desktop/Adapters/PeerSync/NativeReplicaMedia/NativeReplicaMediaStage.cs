using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.NativeIntake;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.PeerSync;

/// <summary>Returns verified resident or competing state, or an explicitly opened transfer session.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume keeps existing and staged audio separate until ownership and contents verify.</remarks>
internal sealed record NativeReplicaMediaStageAdmission(NativeReplicaMediaReadback Readback, NativeReplicaMediaStage? Stage = null);

/// <summary>Holds the receiver's exclusively opened private media stage for the exact approved file.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume uses independently verified, durably flushed prefixes and publishes without replacement.</remarks>
internal sealed class NativeReplicaMediaStage(string approvedRoot, NativeReplicaMediaFileKey key, NativeReplicaMediaFile file,
    FileStream stream, DirectPeerAudioStage stage, Guid slot, NativeImportAudioStamp? predecessor) : IDisposable
{
    /// <summary>Returns the exact local prefix that has been independently read or flushed.</summary>
    internal NativeReplicaMediaCheckpoint Checkpoint => new(key, stage.Offset.VerifiedBytes, stage.Offset.PrefixDigest);

    /// <summary>Verifies a contiguous range and flushes it before returning the next owning checkpoint.</summary>
    /// <remarks>The caller serializes the session, rechecks consent and persists the returned checkpoint before requesting the next range.</remarks>
    internal async Task<NativeReplicaMediaCheckpoint> AppendAsync(NativeReplicaMediaRange range, CancellationToken token)
    {
        if (range.File != key) throw new InvalidDataException("The audio range is outside the approved file transfer.");
        await stage.AppendAsync(new(range.Offset, range.Bytes, range.Sha256), token).ConfigureAwait(false);
        return Checkpoint;
    }

    /// <summary>Publishes the exact complete file and independently observes the resulting destination.</summary>
    /// <remarks>The caller serializes current consent, publication and the owning receipt, supplying the already persisted complete checkpoint.</remarks>
    internal NativeReplicaMediaReadback Publish(NativeReplicaMediaCheckpoint durable, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (durable != Checkpoint)
            return new(key, NativeReplicaMediaStatus.Conflict, 0, null, "native-media-checkpoint-changed");
        if (!stage.IsComplete)
            return new(key, NativeReplicaMediaStatus.Partial, Checkpoint.VerifiedBytes, Checkpoint.PrefixSha256, "native-media-stage-incomplete");
        try
        {
            if (!NativeReplicaMediaOwner.OwnsStage(approvedRoot, slot, key))
                return new(key, NativeReplicaMediaStatus.Conflict, 0, null, "native-media-stage-owner-conflict");
            using var destination = DirectPeerAudioDestination.Open(approvedRoot, file.RelativePath, createDirectories: true);
            var content = NativeReplicaMediaOwner.Content(file);
            if (predecessor is not null)
                return PublishReplacement(destination, content, predecessor, token);
            var status = destination.Publish(stream, content);
            if (status is not (DirectPeerAudioStatus.Existing or DirectPeerAudioStatus.Available) ||
                destination.CheckExisting(content) != DirectPeerAudioStatus.Existing)
                return new(key, NativeReplicaMediaStatus.Conflict, 0, null, "native-media-destination-conflict");
            return new(key, status == DirectPeerAudioStatus.Available ? NativeReplicaMediaStatus.Complete : NativeReplicaMediaStatus.Reused,
                file.Length, file.Sha256);
        }
        catch (InvalidDataException) { return new(key, NativeReplicaMediaStatus.Conflict, 0, null, "native-media-destination-conflict"); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { return new(key, NativeReplicaMediaStatus.Unavailable, 0, null, "native-media-destination-unavailable"); }
    }

    /// <summary>Uses the existing protected no-overwrite candidate and guarded predecessor publication.</summary>
    /// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-baseline-resume retains exact predecessor identity on publication and checks the installed generation before a replay can create another candidate.</remarks>
    private NativeReplicaMediaReadback PublishReplacement(DirectPeerAudioDestination destination, DirectPeerAudioContent content,
        NativeImportAudioStamp previous, CancellationToken token)
    {
        var replacement = NativeReplicaMediaOwner.ImportReplacement(approvedRoot, key, file, previous);
        var owner = new NativeImportReplacementFileOwner();
        if (destination.CheckExisting(content) == DirectPeerAudioStatus.Existing)
        {
            var installed = owner.VerifyPublishedAsync(replacement, token).GetAwaiter().GetResult();
            if (installed is Outcome<bool>.Success { Value: true })
                return new(key, NativeReplicaMediaStatus.Complete, file.Length, file.Sha256);
            return destination.CheckExisting(content) == DirectPeerAudioStatus.Existing
                ? new(key, NativeReplicaMediaStatus.Reused, file.Length, file.Sha256)
                : new(key, NativeReplicaMediaStatus.Conflict, 0, null, "native-import-audio-destination-conflict");
        }
        using var candidate = DirectPeerAudioDestination.Open(approvedRoot, replacement.IncomingRelativePath, createDirectories: false);
        if (candidate.Publish(stream, content) is not (DirectPeerAudioStatus.Available or DirectPeerAudioStatus.Existing))
            return new(key, NativeReplicaMediaStatus.Conflict, 0, null, "native-import-audio-candidate-conflict");
        var published = owner.PublishAsync(replacement, token).GetAwaiter().GetResult();
        if (published is Outcome<bool>.Success { Value: true } &&
            destination.CheckExisting(content) == DirectPeerAudioStatus.Existing)
            return new(key, NativeReplicaMediaStatus.Complete, file.Length, file.Sha256);
        return new(key, NativeReplicaMediaStatus.Conflict, 0, null, "native-import-audio-destination-conflict");
    }

    /// <inheritdoc />
    public void Dispose()
    {
        stage.Dispose();
        stream.Dispose();
    }
}
