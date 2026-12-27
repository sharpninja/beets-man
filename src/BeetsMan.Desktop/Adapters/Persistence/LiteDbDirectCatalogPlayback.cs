using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Connects the player to the verified local media and history of a selected shared catalog.</summary>
/// <remarks>2026-11-30: Bind FR-PLAYER-001#ac-transport and FR-RECORDS-001#ac-offline without a private track ID fallback.</remarks>
internal sealed class DirectCatalogPlayback(LiteDbDesktopPlaylistStore store, LiteDbCatalogReader primary, string musicRoot,
    DirectNativeCatalogViews? native = null, IPlaybackLoudnessAnalyzer? analysis = null) : ISharedPlaybackCatalog
{
    private readonly LocalCatalogMedia media = new(musicRoot);
    private readonly NativePlaybackPolicyResolver policyResolver = new(store, analysis);

    /// <inheritdoc />
    /// <remarks>2026-12-27: Verify every eligible file under the admitted Direct owner for FR-TRACKVERSION-001#ac-album-precedence.</remarks>
    public async Task<Outcome<RecordingVersionDecision?>> ResolveRecordingAsync(DirectPeerCatalogTarget target, QueueEntry occurrence,
        RecordingSelectionMode mode, Guid? explicitTrack, CancellationToken token)
    {
        if (native is null)
            return Legacy();
        var selection = await store.ReadDirectNativeCatalogAsync(target, false, token).ConfigureAwait(false);
        if (selection is not Outcome<SelectedDirectNativeCatalog?>.Success { Value: var owner })
            return LiteDbDesktopPlaylistStore.DirectCatalogFailure<SelectedDirectNativeCatalog?, RecordingVersionDecision?>(selection);
        if (owner is null)
            return Legacy();
        var opened = await native.OpenAsync(target, owner, false, token).ConfigureAwait(false);
        if (opened is not Outcome<DirectNativeCatalogViews.CatalogView>.Success { Value: var view })
            return LiteDbDesktopPlaylistStore.DirectCatalogFailure<DirectNativeCatalogViews.CatalogView, RecordingVersionDecision?>(opened);
        var scope = new RecordingCatalogScope(owner.Binding.LibraryId, target.LocalCatalogId);
        var request = await view.Reader.ReadRecordingRequestAsync(new(scope, occurrence, mode, explicitTrack),
            new(Guid.NewGuid(), owner.LocalInstanceId) { DirectCatalog = target }, verifyLocalFiles: false, token).ConfigureAwait(false);
        if (request is not Outcome<RecordingVersionRequest>.Success { Value: var facts })
            return LiteDbDesktopPlaylistStore.DirectCatalogFailure<RecordingVersionRequest, RecordingVersionDecision?>(request);
        if (mode == RecordingSelectionMode.Automatic && explicitTrack is null && facts.AlbumContextResolved &&
            facts.ConfirmedVersions.IsEmpty)
            return Legacy();
        if (facts is not { AlbumContextResolved: true, Original: { } original })
            return Resolve(facts);

        var candidates = ImmutableArray.CreateBuilder<RecordingVersionCandidate>();
        RecordingVersionCandidate? verifiedOriginal = null;
        foreach (var candidate in facts.ConfirmedVersions.Prepend(original))
        {
            var mediaResult = await ResolveNativeAsync(view, target, owner, candidate.TrackId, token).ConfigureAwait(false);
            var verified = mediaResult switch
            {
                Outcome<SharedPlaybackMedia>.Success { Value: var found } => candidate with { LocalPath = found.LocalPath },
                Outcome<SharedPlaybackMedia>.DependencyFailure { Code: "shared-media-unavailable" } => candidate,
                _ => null
            };
            if (verified is null)
                return LiteDbDesktopPlaylistStore.DirectCatalogFailure<SharedPlaybackMedia, RecordingVersionDecision?>(mediaResult);
            if (candidate.TrackId == original.TrackId)
                verifiedOriginal = verified;
            else
                candidates.Add(verified);
        }
        return Resolve(facts with { Original = verifiedOriginal, ConfirmedVersions = candidates.ToImmutable() });

        static Outcome<RecordingVersionDecision?> Legacy() => new Outcome<RecordingVersionDecision?>.Success(null);
        static Outcome<RecordingVersionDecision?> Resolve(RecordingVersionRequest facts) =>
            new Outcome<RecordingVersionDecision?>.Success(RecordingVersionResolver.Resolve(facts));
    }

    /// <inheritdoc />
    public Task<Outcome<SharedPlaybackMedia>> ResolveAsync(DirectPeerCatalogTarget target, Guid track, CancellationToken token) =>
        ResolveMediaAsync(target, track, null, preparePolicy: false, token);

    /// <inheritdoc />
    /// <remarks>2026-12-27: Resolve native settings only for the file being prepared for FR-PLAYBACKPROFILE-001#ac-eq-profiles and ac-loudness.</remarks>
    public Task<Outcome<SharedPlaybackMedia>> ResolveForPreparationAsync(DirectPeerCatalogTarget target, Guid track, Guid? albumContext,
        CancellationToken token) => ResolveMediaAsync(target, track, albumContext, preparePolicy: true, token);

    /// <summary>Resolves Direct media and optionally carries the selected native track's policy to the output.</summary>
    private async Task<Outcome<SharedPlaybackMedia>> ResolveMediaAsync(DirectPeerCatalogTarget target, Guid track, Guid? albumContext,
        bool preparePolicy, CancellationToken token)
    {
        if (native is not null)
        {
            var nativeSelection = await store.ReadDirectNativeCatalogAsync(target, false, token).ConfigureAwait(false);
            if (nativeSelection is not Outcome<SelectedDirectNativeCatalog?>.Success { Value: var selection })
                return LiteDbDesktopPlaylistStore.DirectCatalogFailure<SelectedDirectNativeCatalog?, SharedPlaybackMedia>(nativeSelection);
            if (selection is { } owner)
            {
                var opened = await native.OpenAsync(target, owner, false, token).ConfigureAwait(false);
                if (opened is not Outcome<DirectNativeCatalogViews.CatalogView>.Success { Value: var view })
                    return LiteDbDesktopPlaylistStore.DirectCatalogFailure<DirectNativeCatalogViews.CatalogView, SharedPlaybackMedia>(opened);
                var verified = await ResolveNativeAsync(view, target, owner, track, token).ConfigureAwait(false);
                if (!preparePolicy || verified is not Outcome<SharedPlaybackMedia>.Success { Value: var file })
                    return verified;
                var input = await view.Reader.ReadDirectPlaybackPolicyInputAsync(owner.Binding.LibraryId,
                    target, track, albumContext, token).ConfigureAwait(false);
                if (input is not Outcome<NativePlaybackPolicyInput>.Success { Value: var settings })
                    return LiteDbDesktopPlaylistStore.DirectCatalogFailure<NativePlaybackPolicyInput, SharedPlaybackMedia>(input);
                var policy = await policyResolver.ResolveAsync(settings, token, file.LocalPath).ConfigureAwait(false);
                return policy is Outcome<ResolvedNativePlaybackPolicy>.Success { Value: var result }
                    ? new Outcome<SharedPlaybackMedia>.Success(file with { Policy = result })
                    : LiteDbDesktopPlaylistStore.DirectCatalogFailure<ResolvedNativePlaybackPolicy, SharedPlaybackMedia>(policy);
            }
        }
        var received = await store.ReadDirectReceivedAudioAsync(target, track, token).ConfigureAwait(false);
        if (received is not Outcome<DirectPeerReceivedAudio?>.Success { Value: var receipt })
            return LiteDbDesktopPlaylistStore.DirectCatalogFailure<DirectPeerReceivedAudio?, SharedPlaybackMedia>(received);
        if (receipt is not null)
        {
            try
            {
                using var destination = DirectPeerAudioDestination.Open(receipt.Root, receipt.RelativePath, createDirectories: false);
                return destination.CheckExisting(receipt.Content) == DirectPeerAudioStatus.Existing
                    ? new Outcome<SharedPlaybackMedia>.Success(new(destination.LocalPath, receipt.RecordHistory)) : Unavailable();
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) { return Unavailable(); }
        }

        var lookup = await store.ReadDirectPlaybackTrackAsync(target, track, token).ConfigureAwait(false);
        if (lookup is not Outcome<(string RelativePath, bool RecordHistory)>.Success { Value: var selected })
            return lookup switch
            {
                Outcome<(string, bool)>.Cancelled => new Outcome<SharedPlaybackMedia>.Cancelled(),
                Outcome<(string, bool)>.Invalid invalid => new Outcome<SharedPlaybackMedia>.Invalid(invalid.Issues),
                Outcome<(string, bool)>.Conflict conflict => new Outcome<SharedPlaybackMedia>.Conflict(conflict.Code, conflict.ActualRevision),
                Outcome<(string, bool)>.DependencyFailure failure => new Outcome<SharedPlaybackMedia>.DependencyFailure(failure.Code, failure.Retryable),
                _ => throw new InvalidOperationException("Unexpected selected playback track result.")
            };

        var resolved = media.Resolve(selected.RelativePath);
        if (resolved is not (TrackAvailability.Downloaded, { } path))
            return Unavailable();

        // The verified baseline source may reuse its own track only when both catalog records resolve to the same file.
        var local = await primary.ResolveTrackAsync(track, token).ConfigureAwait(false);
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return local switch
        {
            Outcome<(TrackAvailability, string?)>.Success { Value: (TrackAvailability.Downloaded, { } known) } when path.Equals(known, comparison)
                => new Outcome<SharedPlaybackMedia>.Success(new(path, selected.RecordHistory)),
            Outcome<(TrackAvailability, string?)>.Cancelled => new Outcome<SharedPlaybackMedia>.Cancelled(),
            Outcome<(TrackAvailability, string?)>.DependencyFailure failure => new Outcome<SharedPlaybackMedia>.DependencyFailure(failure.Code, failure.Retryable),
            _ => Unavailable()
        };
    }

    /// <summary>Verifies the native audio against the current receipt in the admitted view.</summary>
    /// <remarks>2026-12-27: Share the opened view between native media verification and policy selection for TR-PLAYBACKPROFILE-ARCH-001#ac-contract.</remarks>
    private async Task<Outcome<SharedPlaybackMedia>> ResolveNativeAsync(DirectNativeCatalogViews.CatalogView opened, DirectPeerCatalogTarget target,
        SelectedDirectNativeCatalog selected, Guid track, CancellationToken token)
    {
        var recordHistory = opened.Selection is { IsActive: true };
        var relativePath = opened.Reader.NativeRelativePath(track);
        if (selected.IsSource)
        {
            var generation = await store.ReadDirectNativeImportGenerationAsync(target, track, relativePath, token).ConfigureAwait(false);
            if (generation is not Outcome<(bool HasGeneration, DirectPeerReceivedAudio? Receipt)>.Success { Value: var current })
                return LiteDbDesktopPlaylistStore.DirectCatalogFailure<(bool, DirectPeerReceivedAudio?), SharedPlaybackMedia>(generation);
            if (current.HasGeneration)
                return ResolveVerifiedNativeAudio(current.Receipt, recordHistory);
            var local = await opened.Reader.ResolveTrackAsync(track, token).ConfigureAwait(false);
            return local switch
            {
                Outcome<(TrackAvailability, string?)>.Success { Value: (TrackAvailability.Downloaded, { } path) } =>
                    new Outcome<SharedPlaybackMedia>.Success(new(path, recordHistory)),
                Outcome<(TrackAvailability, string?)>.Success => Unavailable(),
                _ => LiteDbDesktopPlaylistStore.DirectCatalogFailure<(TrackAvailability, string?), SharedPlaybackMedia>(local)
            };
        }

        var received = await store.ReadDirectNativeReceivedAudioAsync(target, track, relativePath, token).ConfigureAwait(false);
        if (received is not Outcome<DirectPeerReceivedAudio?>.Success { Value: var receipt })
            return LiteDbDesktopPlaylistStore.DirectCatalogFailure<DirectPeerReceivedAudio?, SharedPlaybackMedia>(received);
        return ResolveVerifiedNativeAudio(receipt, recordHistory);
    }

    /// <summary>Opens only the current recording with the accepted full content digest.</summary>
    /// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-native-pending-track applies the same verification to either Direct enrollment role.</remarks>
    private static Outcome<SharedPlaybackMedia> ResolveVerifiedNativeAudio(DirectPeerReceivedAudio? receipt, bool recordHistory)
    {
        if (receipt is null)
            return Unavailable();
        try
        {
            using var destination = DirectPeerAudioDestination.Open(receipt.Root, receipt.RelativePath, createDirectories: false);
            return destination.CheckExisting(receipt.Content) == DirectPeerAudioStatus.Existing
                ? new Outcome<SharedPlaybackMedia>.Success(new(destination.LocalPath, recordHistory && receipt.RecordHistory)) : Unavailable();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) { return Unavailable(); }
    }

    /// <inheritdoc />
    public Task<Outcome<SharedPlaybackCheckpoint>> SavePlayAsync(DirectPeerCatalogTarget target, PlaybackCheckpoint checkpoint, long revision,
        RecordPlay play, CancellationToken token) => store.SaveCheckpointWithDirectPlayAsync(target, checkpoint, revision, play, token);

    private static Outcome<SharedPlaybackMedia> Unavailable() => new Outcome<SharedPlaybackMedia>.DependencyFailure("shared-media-unavailable", true);
}

public sealed partial class LiteDbDesktopPlaylistStore
{
    /// <summary>Reads the selected source's current shared track and its local play publication authority.</summary>
    /// <remarks>2026-11-30: Keep an imported record separate from locally owned bytes for TR-PEERSYNC-ARCH-001#ac-scoped-effects.</remarks>
    internal Task<Outcome<(string RelativePath, bool RecordHistory)>> ReadDirectPlaybackTrackAsync(DirectPeerCatalogTarget target, Guid track,
        CancellationToken token) => InDirectCatalogAsync<(string, bool)>(target, false, (repository, local, progress) =>
    {
        var manifest = progress.Manifest!;
        if (manifest.SourceId != local.InstanceId || manifest.LibraryId != target.LocalCatalogId ||
            ReadDirectTrack(repository, manifest, track) is not { HasConflict: false, Change.Entity: ReplicaTrack selected })
            return new Outcome<(string, bool)>.DependencyFailure("shared-media-unavailable", true);
        var writesPlay = DirectPeerRecordJournal.ResolveCatalogInTransaction(repository, target, local, true, CatalogEntityKind.Play)
            is Outcome<DirectPeerBaselineProgress>.Success;
        return new Outcome<(string, bool)>.Success((selected.RelativePath, writesPlay));
    }, token, CatalogEntityKind.Track);

    /// <summary>Commits the exact shared occurrence and local playback checkpoint in one transaction.</summary>
    /// <remarks>2026-11-30: Roll back a failed shared history write and recheck current consent for FR-RECORDS-001#ac-offline.</remarks>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation reuses the accepted native play on checkpoint replay.</remarks>
    internal Task<Outcome<SharedPlaybackCheckpoint>> SaveCheckpointWithDirectPlayAsync(DirectPeerCatalogTarget target, PlaybackCheckpoint checkpoint,
        long expectedRevision, RecordPlay play, CancellationToken token) => OnLaneAsync(() => TransactPeerAgreement<SharedPlaybackCheckpoint>(repository =>
    {
        if (target.AgreementId == Guid.Empty || target.LocalCatalogId == Guid.Empty || play.PlayId == Guid.Empty || play.TrackId == Guid.Empty ||
            play.PlayedAtUtc.Offset != TimeSpan.Zero || play.PlayedAtUtc.UtcTicks == 0)
            return new Outcome<SharedPlaybackCheckpoint>.Invalid([new("invalid-playback-history")]);

        if (repository.Find(target.AgreementId) is { Transcript.Terms.IsCompleteNativeReplica: true } agreement)
        {
            var native = ResolveDirectNativeCatalog(repository, target, true, token);
            if (native is Outcome<SelectedDirectNativeCatalog?>.Conflict { Code: "direct-peer-agreement-revoked" })
                return SaveUnrecordedDirectPlay(checkpoint, expectedRevision, play);
            if (native is not Outcome<SelectedDirectNativeCatalog?>.Success { Value: { } selected })
                return DirectCatalogFailure<SelectedDirectNativeCatalog?, SharedPlaybackCheckpoint>(native);
            return SaveRecordedDirectPlay(checkpoint, expectedRevision, replay =>
                RecordNativeDirectPlay(selected, agreement, play.PlayId, play, allowNew: !replay));
        }

        var identity = database.GetCollection<BsonDocument>("direct_peer_identity").FindById("device");
        if (identity is null)
            return new Outcome<SharedPlaybackCheckpoint>.Invalid([new("direct-peer-catalog-unavailable")]);
        var local = ReadDirectIdentity(identity).Identity;
        var admitted = DirectPeerRecordJournal.ResolveCatalogInTransaction(repository, target, local, true, CatalogEntityKind.Play);
        if (admitted is not Outcome<DirectPeerBaselineProgress>.Success { Value: var progress })
            return SaveUnrecordedDirectPlay(checkpoint, expectedRevision, play);

        var scope = new LibraryBatchScope(target.AgreementId, local.InstanceId) { IsDirectPeer = true };
        return SaveRecordedDirectPlay(checkpoint, expectedRevision, _ => RecordDirectPlay(repository, local, progress, target, scope, play.PlayId, play));
    }, token), token);

    private Outcome<SharedPlaybackCheckpoint> SaveRecordedDirectPlay(PlaybackCheckpoint checkpoint, long expectedRevision,
        Func<bool, Outcome<RecordedPlay>> recordPlay)
    {
        var saved = SaveCheckpoint(checkpoint, expectedRevision);
        var replay = saved is Outcome<PlaybackCheckpoint>.Conflict { Code: "stale-playback-checkpoint" } &&
            IsCommittedPlaybackCheckpoint(checkpoint);
        if (saved is not Outcome<PlaybackCheckpoint>.Success && !replay)
            return DirectCatalogFailure<PlaybackCheckpoint, SharedPlaybackCheckpoint>(saved);
        var record = recordPlay(replay);
        return record is Outcome<RecordedPlay>.Success ? new Outcome<SharedPlaybackCheckpoint>.Success(new(checkpoint, true)) :
            DirectCatalogFailure<RecordedPlay, SharedPlaybackCheckpoint>(record);
    }

    private Outcome<SharedPlaybackCheckpoint> SaveUnrecordedDirectPlay(PlaybackCheckpoint checkpoint, long expectedRevision, RecordPlay play)
    {
        var localCheckpoint = checkpoint.ActivePlay?.PlayId == play.PlayId ? checkpoint with { ActivePlay = null } : checkpoint;
        var saved = SaveCheckpoint(localCheckpoint, expectedRevision);
        if (saved is Outcome<PlaybackCheckpoint>.Conflict { Code: "stale-playback-checkpoint" } && IsCommittedPlaybackCheckpoint(localCheckpoint))
            return new Outcome<SharedPlaybackCheckpoint>.Success(new(localCheckpoint, false));
        return saved is Outcome<PlaybackCheckpoint>.Success { Value: var kept }
            ? new Outcome<SharedPlaybackCheckpoint>.Success(new(kept, false))
            : DirectCatalogFailure<PlaybackCheckpoint, SharedPlaybackCheckpoint>(saved);
    }
}
