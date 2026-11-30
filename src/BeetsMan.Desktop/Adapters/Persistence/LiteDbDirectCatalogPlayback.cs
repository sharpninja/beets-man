using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Connects the player to the verified local media and history of a selected shared catalog.</summary>
/// <remarks>2026-11-30: Bind FR-PLAYER-001#ac-transport and FR-RECORDS-001#ac-offline without a private track ID fallback.</remarks>
internal sealed class DirectCatalogPlayback(LiteDbDesktopPlaylistStore store, LiteDbCatalogReader primary, string musicRoot) : ISharedPlaybackCatalog
{
    private readonly LocalCatalogMedia media = new(musicRoot);

    /// <inheritdoc />
    public async Task<Outcome<SharedPlaybackMedia>> ResolveAsync(DirectPeerCatalogTarget target, Guid track, CancellationToken token)
    {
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
    internal Task<Outcome<SharedPlaybackCheckpoint>> SaveCheckpointWithDirectPlayAsync(DirectPeerCatalogTarget target, PlaybackCheckpoint checkpoint,
        long expectedRevision, RecordPlay play, CancellationToken token) => OnLaneAsync(() => TransactPeerAgreement<SharedPlaybackCheckpoint>(repository =>
    {
        if (target.AgreementId == Guid.Empty || target.LocalCatalogId == Guid.Empty || play.PlayId == Guid.Empty || play.TrackId == Guid.Empty ||
            play.PlayedAtUtc.Offset != TimeSpan.Zero || play.PlayedAtUtc.UtcTicks == 0)
            return new Outcome<SharedPlaybackCheckpoint>.Invalid([new("invalid-playback-history")]);

        var identity = database.GetCollection<BsonDocument>("direct_peer_identity").FindById("device");
        if (identity is null)
            return new Outcome<SharedPlaybackCheckpoint>.Invalid([new("direct-peer-catalog-unavailable")]);
        var local = ReadDirectIdentity(identity).Identity;
        var admitted = DirectPeerRecordJournal.ResolveCatalogInTransaction(repository, target, local, true, CatalogEntityKind.Play);
        if (admitted is not Outcome<DirectPeerBaselineProgress>.Success { Value: var progress })
        {
            // If consent changed after the backend started, keep local playback usable and suppress the unapproved write.
            var localCheckpoint = checkpoint.ActivePlay?.PlayId == play.PlayId ? checkpoint with { ActivePlay = null } : checkpoint;
            var localSave = SaveCheckpoint(localCheckpoint, expectedRevision);
            return localSave is Outcome<PlaybackCheckpoint>.Success { Value: var kept }
                ? new Outcome<SharedPlaybackCheckpoint>.Success(new(kept, false))
                : DirectCatalogFailure<PlaybackCheckpoint, SharedPlaybackCheckpoint>(localSave);
        }

        var saved = SaveCheckpoint(checkpoint, expectedRevision);
        if (saved is not Outcome<PlaybackCheckpoint>.Success)
        {
            if (saved is not Outcome<PlaybackCheckpoint>.Conflict { Code: "stale-playback-checkpoint" } || !IsCommittedPlaybackCheckpoint(checkpoint))
                return DirectCatalogFailure<PlaybackCheckpoint, SharedPlaybackCheckpoint>(saved);
        }
        var scope = new LibraryBatchScope(target.AgreementId, local.InstanceId) { IsDirectPeer = true };
        var record = RecordDirectPlay(repository, local, progress, target, scope, play.PlayId, play);
        return record is Outcome<RecordedPlay>.Success ? new Outcome<SharedPlaybackCheckpoint>.Success(new(checkpoint, true)) :
            DirectCatalogFailure<RecordedPlay, SharedPlaybackCheckpoint>(record);
    }, token), token);
}
