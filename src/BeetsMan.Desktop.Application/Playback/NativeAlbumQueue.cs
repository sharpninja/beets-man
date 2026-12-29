using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;

namespace BeetsMan.Desktop.Application.Playback;

/// <summary>Identifies a single catalog album and the catalog selected for its playback.</summary>
/// <remarks>2026-12-29: Track album ownership for FR-PLAYQUEUE-001#ac-mode-order and FR-TRACKVERSION-001#ac-album-precedence.</remarks>
public sealed record NativeAlbumQueueIdentity(RecordingCatalogScope Catalog, Guid AlbumId, string Title, DirectPeerCatalogTarget? DirectCatalog);

/// <summary>Identifies one durable catalog album member and its admitted presentation order.</summary>
/// <remarks>2026-12-29: Keep repeated track references distinct for FR-PLAYQUEUE-001#ac-checked-occurrence.</remarks>
public readonly record struct NativeAlbumQueueMember(Guid MemberId, Guid TrackId, int DiscNumber, int TrackNumber);

/// <summary>Contains the complete membership returned by the selected catalog.</summary>
/// <remarks>2026-12-29: Preserve album membership separately from the visible grid page for FR-PLAYQUEUE-001#ac-mode-order.</remarks>
public sealed record NativeAlbumQueueSource(NativeAlbumQueueIdentity Identity, ImmutableArray<NativeAlbumQueueMember> Members);

/// <summary>Identifies a durable unchecked member independently of a catalog projection instance.</summary>
/// <remarks>2026-12-29: Scope retained checks to the source library, album and member for FR-PLAYQUEUE-001#ac-check-persistence.</remarks>
public readonly record struct UncheckedAlbumMember(Guid LibraryId, Guid AlbumId, Guid MemberId);

/// <summary>Reads all members of the selected catalog album.</summary>
/// <remarks>2026-12-29: Use native membership instead of a selected grid page for FR-PLAYQUEUE-001#ac-mode-order.</remarks>
public sealed record ReadNativeAlbumQueue(Guid AlbumId) : IQuery<NativeAlbumQueueSource>;

/// <summary>Switches the live queue to the catalog album captured by the current selection.</summary>
/// <remarks>2026-12-29: Keep the owner's retained queue and album checks separate for FR-PLAYQUEUE-001#ac-check-persistence.</remarks>
public sealed record LoadNativeAlbumQueue(Guid SessionId, long ExpectedQueueRevision, NativeAlbumQueueSource Source) : ICommand<PlaybackState>;

/// <summary>Loads and checkpoints the selected catalog album in the single playback session.</summary>
/// <remarks>2026-12-29: Validate source membership before switching modes for TEST-PLAYQUEUE-001#ac-mock-then-bind.</remarks>
public sealed partial class PlaybackSessionHandlers : ICommandHandler<LoadNativeAlbumQueue, PlaybackState>
{
    /// <inheritdoc />
    public Task<Outcome<PlaybackState>> HandleAsync(LoadNativeAlbumQueue command, CommandContext context, CancellationToken token) =>
        RunCommandAsync(command.SessionId, command, context, ct => LoadAlbumQueueAsync(command, context.Request, ct), token);

    /// <summary>Activates complete album order and reapplies only that album's durable checks.</summary>
    /// <remarks>2026-12-29: Leave the manual queue and saved playlist records intact for FR-PLAYQUEUE-001#ac-mode-order.</remarks>
    /// <remarks>2026-12-29: Read choices from the source store with legacy checkpoint fallback for FR-PLAYQUEUE-001#ac-check-persistence.</remarks>
    /// <remarks>2026-12-29: Revalidate the captured native Album owner before reading its choices for FR-TRACKVERSION-001#ac-album-precedence.</remarks>
    private async Task<Outcome<PlaybackState>> LoadAlbumQueueAsync(LoadNativeAlbumQueue command, RequestContext request, CancellationToken token)
    {
        if (command.ExpectedQueueRevision != state.Queue.QueueRevision)
            return Conflict("stale-playback-queue", state.Queue.QueueRevision);
        var (album, members) = command.Source;
        if (album.DirectCatalog != request.DirectCatalog ||
            album.DirectCatalog is { } target && target.LocalCatalogId != album.Catalog.LocalCatalogId ||
            album.Catalog.LibraryId == Guid.Empty || album.Catalog.LocalCatalogId == Guid.Empty ||
            album.AlbumId == Guid.Empty || string.IsNullOrWhiteSpace(album.Title) ||
            members.IsDefaultOrEmpty || members.Any(member => member.MemberId == Guid.Empty || member.TrackId == Guid.Empty) ||
            members.Select(member => member.MemberId).Distinct().Count() != members.Length)
            return Invalid("invalid-queue-album-membership");
        if (LocalAlbumOwnerChanged(album))
            return Conflict("album-playback-owner-changed", state.Queue.QueueRevision);
        var saved = await ReadAlbumSourceChecksAsync(new AlbumSourceCheckScope.NativeAlbum(album.Catalog.LibraryId, album.AlbumId), token)
            .ConfigureAwait(false);
        if (saved is not Outcome<ImmutableDictionary<string, bool>>.Success choices)
            return CopyFailure(saved);
        var reset = await CancelAutomaticFadeAsync(token).ConfigureAwait(false);
        if (reset is not Outcome<PlaybackState>.Success)
            return reset;
        var uncheckedMembers = state.Queue.UncheckedAlbumMembers;
        foreach (var member in members)
        {
            if (!choices.Value.TryGetValue(AlbumSourceCheckEdit.NativeChoice(member.TrackId, member.MemberId), out var isChecked))
                continue;
            var key = new UncheckedAlbumMember(album.Catalog.LibraryId, album.AlbumId, member.MemberId);
            if (uncheckedMembers.Contains(key) == isChecked)
                uncheckedMembers = isChecked ? uncheckedMembers.Remove(key) : uncheckedMembers.Add(key);
        }
        var queue = state.Queue with
        {
            QueueRevision = checked(state.Queue.QueueRevision + 1),
            UncheckedAlbumMembers = uncheckedMembers,
            Entries = [.. members.OrderBy(member => member.DiscNumber).ThenBy(member => member.TrackNumber).ThenBy(member => member.MemberId)
                .Select(member => new QueueEntry(member.MemberId, member.TrackId, album.AlbumId)
                { IsChecked = !uncheckedMembers.Contains(new(album.Catalog.LibraryId, album.AlbumId, member.MemberId)) })],
            NativeAlbum = album, OpticalAlbum = null, DirectCatalog = album.DirectCatalog, Shuffle = false,
            BackingPlaylist = null, BackingPlaylistName = null, AutoSave = false,
            SaveStatus = QueueSaveStatus.NotRequested, SaveReceipt = null, BatchSave = null
        };
        var manual = playlistBinding is null && !state.Queue.IsAlbum ? state.Queue.Entries : retainedManualQueue;
        return await StoreUnbackedQueueAsync(queue, manual, token).ConfigureAwait(false);
    }

    /// <summary>Identifies a captured local Album whose native owner has since changed.</summary>
    /// <remarks>2026-12-29: Fence Album choice and audio reads for FR-PLAYQUEUE-001#ac-check-persistence and FR-TRACKVERSION-001#ac-album-precedence.</remarks>
    private bool LocalAlbumOwnerChanged(NativeAlbumQueueIdentity album) =>
        album.DirectCatalog is null && recordingSources is { } source && source.ActiveCatalog != album.Catalog;
}
