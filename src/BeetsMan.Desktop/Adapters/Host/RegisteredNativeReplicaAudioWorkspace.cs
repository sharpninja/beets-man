using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.Host;

/// <summary>Resumes exact Registered Host files without interfering with the already published local metadata owner.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume verifies private prefix, complete bytes, scope, and current consent before each publication.</remarks>
internal sealed class RegisteredNativeReplicaAudioWorkspace(LiteDbDesktopPlaylistStore store, IRegisteredNativeReplicaEnrollmentHost enrollment,
    HttpRegisteredNativeReplicaAudioHost source, string stageRoot) : IRegisteredNativeReplicaAudioWorkspace
{
    private readonly SemaphoreSlim lane = new(1, 1);

    /// <inheritdoc />
    public async Task<Outcome<RegisteredNativeReplicaAudioProgress>> StartAsync(StartRegisteredNativeReplicaAudio command, CancellationToken token)
    {
        try
        {
            await lane.WaitAsync(token).ConfigureAwait(false);
            try { return await StartOnLaneAsync(command, token).ConfigureAwait(false); }
            finally { lane.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new Outcome<RegisteredNativeReplicaAudioProgress>.Cancelled();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            return new Outcome<RegisteredNativeReplicaAudioProgress>.DependencyFailure("native-replica-audio-receiving-path-unavailable", true);
        }
    }

    private async Task<Outcome<RegisteredNativeReplicaAudioProgress>> StartOnLaneAsync(StartRegisteredNativeReplicaAudio command,
        CancellationToken token)
    {
        var authorized = await ObserveAuthorityAsync(command, token).ConfigureAwait(false);
        if (authorized is not Outcome<NativeReplicaEnrollmentSnapshot>.Success)
            return Forward<NativeReplicaEnrollmentSnapshot, RegisteredNativeReplicaAudioProgress>(authorized);
        var granted = await store.ReadRegisteredNativeAudioGrantAsync(command, token).ConfigureAwait(false);
        if (granted is not Outcome<RegisteredNativeAudioGrant>.Success { Value: var grant })
            return Forward<RegisteredNativeAudioGrant, RegisteredNativeReplicaAudioProgress>(granted);

        var metadata = await ReadLocalManifestAsync(grant, token).ConfigureAwait(false);
        if (metadata is null)
            return new Outcome<RegisteredNativeReplicaAudioProgress>.Conflict("native-replica-audio-local-metadata-changed", null);
        var pulled = await source.ReadManifestAsync(command.Reviewed, grant.Request, token).ConfigureAwait(false);
        if (pulled is not Outcome<NativeApprovedReplicaMedia>.Success { Value: var media })
            return Forward<NativeApprovedReplicaMedia, RegisteredNativeReplicaAudioProgress>(pulled);
        if (!NativeReplicaMedia.MatchesBaseline(media, grant.Request.Scope, metadata.Records))
            return new Outcome<RegisteredNativeReplicaAudioProgress>.Conflict("native-replica-audio-membership-changed", null);

        var pinned = await store.AdmitRegisteredNativeAudioAsync(grant, media, token).ConfigureAwait(false);
        if (pinned is not Outcome<NativeApprovedReplicaMedia>.Success)
            return Forward<NativeApprovedReplicaMedia, RegisteredNativeReplicaAudioProgress>(pinned);
        var files = ImmutableArray.CreateBuilder<NativeReplicaMediaReadback>(media.Manifest.Files.Length);
        for (var ordinal = 0; ordinal < media.Manifest.Files.Length; ordinal++)
        {
            var read = await ReceiveFileAsync(grant, media.Manifest.Files[ordinal], media.ApprovedManifestDigest, ordinal, token)
                .ConfigureAwait(false);
            if (read is not Outcome<NativeReplicaMediaReadback>.Success { Value: var result })
                return Forward<NativeReplicaMediaReadback, RegisteredNativeReplicaAudioProgress>(read);
            files.Add(result);
        }
        var readbacks = files.MoveToImmutable();
        return new Outcome<RegisteredNativeReplicaAudioProgress>.Success(new(media.ApprovedManifestDigest,
            NativeReplicaMedia.IsComplete(media, readbacks), readbacks));
    }

    private async Task<Outcome<NativeReplicaMediaReadback>> ReceiveFileAsync(RegisteredNativeAudioGrant grant,
        NativeReplicaMediaFile file, string manifestDigest, int ordinal, CancellationToken token)
    {
        var permission = await ObserveAuthorityAsync(grant.Command, token).ConfigureAwait(false);
        if (permission is not Outcome<NativeReplicaEnrollmentSnapshot>.Success)
            return Forward<NativeReplicaEnrollmentSnapshot, NativeReplicaMediaReadback>(permission);

        var key = new NativeReplicaMediaFileKey(grant.Request.Scope, manifestDigest, file.FileId);
        var saved = await store.ReadRegisteredNativeAudioCheckpointAsync(grant, key, file, ordinal, token).ConfigureAwait(false);
        if (saved is not Outcome<NativeReplicaMediaCheckpoint>.Success { Value: var checkpoint })
            return Forward<NativeReplicaMediaCheckpoint, NativeReplicaMediaReadback>(saved);
        var opened = await NativeReplicaMediaOwner.OpenStageAsync(grant.MusicRoot, key, file, checkpoint, token).ConfigureAwait(false);
        if (opened.Stage is null)
        {
            return opened.Readback.Status is NativeReplicaMediaStatus.Reused or NativeReplicaMediaStatus.Conflict
                ? await store.CommitRegisteredNativeAudioAsync(grant, file, ordinal, checkpoint,
                    root => NativeReplicaMediaOwner.Preview(root, key, file), token).ConfigureAwait(false)
                : new Outcome<NativeReplicaMediaReadback>.Success(opened.Readback);
        }

        using var stage = opened.Stage;
        while (checkpoint.VerifiedBytes < file.Length)
        {
            var pulled = await source.ReadRangeAsync(grant.Command.Reviewed, grant.Request, manifestDigest, file, checkpoint.VerifiedBytes, token)
                .ConfigureAwait(false);
            if (pulled is not Outcome<NativeReplicaMediaRange>.Success { Value: var range })
            {
                // Reobserve after rejection so a remote revocation also closes the local write fence.
                var current = await ObserveAuthorityAsync(grant.Command, token).ConfigureAwait(false);
                return current is Outcome<NativeReplicaEnrollmentSnapshot>.Success
                    ? Forward<NativeReplicaMediaRange, NativeReplicaMediaReadback>(pulled)
                    : Forward<NativeReplicaEnrollmentSnapshot, NativeReplicaMediaReadback>(current);
            }
            var next = await stage.AppendAsync(range, token).ConfigureAwait(false);
            var persisted = await store.SaveRegisteredNativeAudioCheckpointAsync(grant, file, ordinal, checkpoint, next, token)
                .ConfigureAwait(false);
            if (persisted is not Outcome<NativeReplicaMediaCheckpoint>.Success { Value: var retained })
                return Forward<NativeReplicaMediaCheckpoint, NativeReplicaMediaReadback>(persisted);
            checkpoint = retained;
        }

        permission = await ObserveAuthorityAsync(grant.Command, token).ConfigureAwait(false);
        if (permission is not Outcome<NativeReplicaEnrollmentSnapshot>.Success)
            return Forward<NativeReplicaEnrollmentSnapshot, NativeReplicaMediaReadback>(permission);
        return await store.CommitRegisteredNativeAudioAsync(grant, file, ordinal, checkpoint,
            _ => stage.Publish(checkpoint, token), token).ConfigureAwait(false);
    }

    private Task<Outcome<NativeReplicaEnrollmentSnapshot>> ObserveAuthorityAsync(StartRegisteredNativeReplicaAudio command,
        CancellationToken token) => RegisteredNativeReplicaBaselineWorkspace.ObserveAuthorityAsync(store, enrollment, command.Reviewed, token);

    private async Task<NativeReplicaBaselineManifest?> ReadLocalManifestAsync(RegisteredNativeAudioGrant grant, CancellationToken token)
    {
        var request = grant.Request;
        var scope = request.Scope;
        var path = Path.Combine(stageRoot, scope.Baseline.AgreementId.ToString("N"), scope.Baseline.OperationId.ToString("N"), "baseline.json");
        if (!RegisteredNativeReplicaBaselineWorkspace.IsPhysical(path) || !RegisteredNativeReplicaBaselineWorkspace.IsPhysical(grant.MusicRoot) ||
            RegisteredNativeReplicaBaselineWorkspace.Overlaps(grant.MusicRoot, stageRoot))
            return null;
        var stream = File.OpenRead(path);
        await using var disposal = stream.ConfigureAwait(false);
        var digest = Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));
        if (!string.Equals(digest, scope.SourceManifestDigest, StringComparison.Ordinal))
            return null;
        stream.Position = 0;
        var manifest = await JsonSerializer.DeserializeAsync(stream, NativeReplicaBaselineJson.Default.NativeReplicaBaselineManifest, token)
            .ConfigureAwait(false);
        return NativeReplicaBaselineProtocol.IsValid(manifest) && manifest!.Scope == scope.Baseline &&
            manifest.RecipientInstanceId == grant.Command.Reviewed.Terms.DesktopInstanceId && manifest.AgreementRevision == request.AgreementRevision &&
            manifest.StartingCheckpoint == grant.StartingCheckpoint && string.Equals(manifest.ApprovedScopeDigest, request.ScopeDigest, StringComparison.Ordinal) &&
            string.Equals(NativeReplicaBaselineProtocol.Digest(manifest), digest, StringComparison.Ordinal) ? manifest : null;
    }

    private static Outcome<TResult> Forward<T, TResult>(Outcome<T> failure) => failure switch
    {
        Outcome<T>.Invalid invalid => new Outcome<TResult>.Invalid(invalid.Issues),
        Outcome<T>.Conflict conflict => new Outcome<TResult>.Conflict(conflict.Code, conflict.ActualRevision),
        Outcome<T>.Cancelled => new Outcome<TResult>.Cancelled(),
        Outcome<T>.DependencyFailure dependency => new Outcome<TResult>.DependencyFailure(dependency.Code, dependency.Retryable),
        _ => throw new InvalidOperationException("A successful media result cannot be forwarded as a failure.")
    };
}
