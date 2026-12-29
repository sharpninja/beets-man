using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Playback;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BeetsMan.Desktop.Presentation;

/// <summary>Captures the displayed criteria and cursor for one catalog read.</summary>
public sealed record CatalogBrowseInput(CatalogCategory Category, CatalogFilter Filter, CatalogSort Sort, string? Page = null);

/// <summary>Captures the displayed revision for a favorite edit.</summary>
public sealed record FavoriteEdit(Guid TrackId, bool IsFavorite, long Revision);

/// <summary>Owns the Library's catalog, selection, and explicit playback gestures.</summary>
/// <remarks>2026-11-24: Bind FR-LIBRARY-001#ac-browse and ac-offline, plus the offline favorite intent in FR-RECORDS-001#ac-offline.</remarks>
public sealed partial class LibraryViewModel(PresentationServices services, Guid ownerId, PlaybackPresentation playback)
    : PresentationViewModel(services, ownerId)
{
    private CatalogPage? page;
    private bool? replicaOffline;
    private CatalogPage? savedPlaylists;
    private TrackAvailabilitySnapshot? availability;
    private DirectPeerCatalogTarget? selectedCatalog;
    private ImmutableDictionary<Guid, FavoriteState> favorites = ImmutableDictionary<Guid, FavoriteState>.Empty;
    private readonly Dictionary<Guid, long> favoriteWrites = [];

    [ObservableProperty] private string searchText = string.Empty;
    [ObservableProperty] private ImmutableArray<Guid> selectedIds = [];

    /// <summary>Gets the latest visible catalog results and criteria.</summary>
    public CatalogPage? Page => page;

    /// <summary>Gets whether the displayed catalog is currently served from cache while live refresh is unavailable.</summary>
    /// <remarks>2026-11-27: Keep the latest registered refresh result independent of any in-flight page for FR-LIBRARY-001#ac-offline.</remarks>
    public bool IsCatalogOffline => replicaOffline ?? page?.IsOffline == true;

    /// <summary>Projects a registered-feed observation on the active Library's UI scheduler.</summary>
    /// <remarks>2026-11-27: Refresh the caption and playback eligibility without replacing the grid for FR-LIBRARY-001#ac-offline.</remarks>
    internal Task ReceiveCatalogConnectivityAsync(bool online) => PostAsync(Scope, () =>
    {
        if (selectedCatalog is not null)
            return;
        var previous = IsCatalogOffline;
        replicaOffline = !online;
        if (previous == IsCatalogOffline)
            return;
        OnPropertyChanged(nameof(IsCatalogOffline));
        OnWriteAvailabilityChanged();
    });

    /// <summary>Gets the saved playlist navigation rows without replacing the Details grid.</summary>
    /// <remarks>2026-11-26: Keep the STB10 drag source visible alongside the catalog for FR-FILESYNC-001#ac-playlist-drop.</remarks>
    public CatalogPage? SavedPlaylists => savedPlaylists;

    /// <summary>Gets availability from the matching catalog selection.</summary>
    public TrackAvailabilitySnapshot? Availability => availability;

    /// <summary>Gets the accepted playback result from the most recent explicit selection action.</summary>
    /// <remarks>2026-11-27: Route STB03 after the initiating Play request succeeds for FR-PLAYER-001#ac-transport.</remarks>
    internal PlaybackState? PlayedSelection { get; private set; }

    /// <summary>Gets the favorite values received for tracks in this scope.</summary>
    public ImmutableDictionary<Guid, FavoriteState> Favorites => favorites;

    protected override Guid WriteOwner => playback.SessionId;
    protected override DirectPeerCatalogTarget? CatalogForRequest(object request) => selectedCatalog;

    /// <summary>Starts fresh Library and playlist pages for the selected catalog on the owning UI thread.</summary>
    /// <remarks>2026-11-30: Keep overlapping private and shared row identities isolated for FR-PEERSYNC-001#ac-committed-records.</remarks>
    internal Task ChangeCatalogAsync(DirectPeerCatalogTarget? target, CancellationToken token)
    {
        if (selectedCatalog == target || !IsActive)
            return Task.CompletedTask;

        var sort = CurrentSort;
        var wasOffline = IsCatalogOffline;
        var sharedGridOpen = RequestedMusicView is not null;
        selectedCatalog = target;
        Activate(Scope.OwnerId);
        ResetMusicGrid();
        SetProperty(ref savedPlaylists, null, nameof(SavedPlaylists));
        SetProperty(ref availability, null, nameof(Availability));
        SetProperty(ref favorites, ImmutableDictionary<Guid, FavoriteState>.Empty, nameof(Favorites));
        favoriteWrites.Clear();
        ResetRatingScope();
        SelectedIds = [];
        SearchText = string.Empty;
        PlayedSelection = null;
        replicaOffline = null;
        if (wasOffline)
            OnPropertyChanged(nameof(IsCatalogOffline));
        GroupCatalogCommand.NotifyCanExecuteChanged();
        OnWriteAvailabilityChanged();
        var tracks = sharedGridOpen
            ? NavigateMusicGridAsync(new(CatalogCategory.Tracks, new(), sort), token)
            : LoadAsync(CatalogCategory.Tracks, new(), sort, null, token);
        return Task.WhenAll(tracks, sharedGridOpen ? LoadMusicPlaylistsAsync(token) : LoadSavedPlaylistsAsync(null, token));
    }

    [RelayCommand]
    private Task BrowseAsync(CatalogBrowseInput input, CancellationToken token) =>
        LoadAsync(input.Category, input.Filter, input.Sort, input.Page, token);

    /// <summary>Starts the current track query again with the selected grouping.</summary>
    /// <remarks>2026-11-27: Keep the accepted filter and sort and reset paging for FR-LIBRARY-003#ac-music-grouping.</remarks>
    [RelayCommand(CanExecute = nameof(CanGroupCatalog), AllowConcurrentExecutions = true)]
    private Task GroupCatalogAsync(CatalogGrouping grouping, CancellationToken token) =>
        page is { } current && CanGroupCatalog(grouping)
            ? LoadAsync(current.Category, current.Filter, current.Sort with { Grouping = grouping }, null, token)
            : Task.CompletedTask;

    /// <summary>Allows grouping on accepted track pages and validates the selected group key.</summary>
    /// <remarks>2026-11-27: Keep navigation records outside track grouping for FR-LIBRARY-003#ac-music-grouping.</remarks>
    private bool CanGroupCatalog(CatalogGrouping grouping) =>
        page?.Category is CatalogCategory.Library or CatalogCategory.Tracks or CatalogCategory.Search && Enum.IsDefined(grouping);

    /// <summary>Loads saved playlist navigation at its own query slot.</summary>
    /// <remarks>2026-11-26: Preserve the current Details selection and exact playlist revisions for FR-LIBRARY-001#ac-browse.</remarks>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task LoadSavedPlaylistsAsync(string? cursor, CancellationToken token)
    {
        var prior = savedPlaylists;
        if (cursor is not null && cursor != prior?.NextPage)
            return Task.CompletedTask;
        var sort = new CatalogSort(CatalogSortKey.Title);
        return ReadAsync(new BrowseCatalog(CatalogCategory.Playlists, new(), sort, cursor), "saved-playlists", incoming =>
        {
            var combined = cursor is not null && prior is not null
                ? incoming with { Rows = [.. prior.Rows.Concat(incoming.Rows).DistinctBy(row => row.Id)] }
                : incoming;
            SetProperty(ref savedPlaylists, combined, nameof(SavedPlaylists));
        }, token, incoming => incoming.Category == CatalogCategory.Playlists && incoming.Sort == sort &&
            incoming.Revision >= (savedPlaylists?.Revision ?? 0), preserveFailure: true);
    }

    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task SearchAsync(string? text, CancellationToken token)
    {
        SearchText = text ?? string.Empty;
        return LoadAsync(CatalogCategory.Search, new CatalogFilter(Text: SearchText), CurrentSort, null, token);
    }

    [RelayCommand]
    private Task ClearSearchAsync(CancellationToken token) => SearchAsync(string.Empty, token);

    /// <summary>Opens albums for the selected artist.</summary>
    /// <remarks>2026-11-27: Remove track grouping when opening the album navigation for FR-LIBRARY-003#ac-music-grouping.</remarks>
    [RelayCommand]
    private Task OpenArtistAsync(Guid artistId, CancellationToken token) =>
        LoadAsync(CatalogCategory.Albums, new CatalogFilter(ArtistId: artistId), CurrentSort with { Grouping = CatalogGrouping.None }, null, token);

    [RelayCommand]
    private Task OpenAlbumAsync(Guid albumId, CancellationToken token) =>
        LoadAsync(CatalogCategory.Tracks, new CatalogFilter(AlbumId: albumId), new CatalogSort(CatalogSortKey.TrackNumber), null, token);

    [RelayCommand]
    private Task RefreshAvailabilityAsync(ImmutableArray<Guid> tracks, CancellationToken token) =>
        ReadAsync(new GetTrackAvailability(tracks), "availability", next => SetProperty(ref availability, next, nameof(Availability)), token,
            next => next.Revision >= (page?.Revision ?? 0) && next.Revision >= (availability?.Revision ?? 0));

    /// <summary>Loads the favorite's host revision and pending local value for FR-RECORDS-001#ac-offline.</summary>
    [RelayCommand]
    private Task InspectFavoriteAsync(Guid trackId, CancellationToken token)
    {
        var before = favoriteWrites.GetValueOrDefault(trackId);
        return ReadAsync(new GetFavorite(trackId), $"favorite-{trackId:N}", ApplyFavorite, token,
            incoming => favoriteWrites.GetValueOrDefault(trackId) == before && AcceptsFavorite(trackId, incoming));
    }

    [RelayCommand]
    private Task SetFavoriteAsync(FavoriteEdit input, CancellationToken token) => WriteAsync(new SetFavorite(input.TrackId, input.IsFavorite, input.Revision),
        incoming =>
        {
            favoriteWrites[input.TrackId] = favoriteWrites.GetValueOrDefault(input.TrackId) + 1;
            ApplyFavorite(incoming);
        }, token, incoming => AcceptsFavorite(input.TrackId, incoming), writeOwner: Scope.OwnerId);

    private bool AcceptsFavorite(Guid track, FavoriteState incoming) => incoming.TrackId == track &&
        incoming.Revision >= (Favorites.GetValueOrDefault(track)?.Revision ?? 0);

    private void ApplyFavorite(FavoriteState incoming) => SetProperty(ref favorites, Favorites.SetItem(incoming.TrackId, incoming), nameof(Favorites));

    [RelayCommand(CanExecute = nameof(CanEnqueueMany))]
    private Task PlaySelectionAsync(ImmutableArray<Guid> tracks, CancellationToken token)
    {
        PlayedSelection = null;
        return EnqueueAsync(tracks, EnqueueMode.PlayNow, token, result => PlayedSelection = result);
    }

    [RelayCommand(CanExecute = nameof(CanEnqueueOne))]
    private Task PlayTrackAsync(Guid trackId, CancellationToken token) => EnqueueAsync([trackId], EnqueueMode.PlayNow, token);

    /// <summary>Plays the activated row's recording while carrying the specific source occurrence.</summary>
    /// <remarks>2026-12-04: Preserve saved and draft occurrence identity for FR-MUSICGRID-001#ac-shared-control.</remarks>
    [RelayCommand]
    private Task PlayMusicOccurrenceAsync(MusicGridRowKey row, CancellationToken token) =>
        EnqueueAsync([row.CatalogId], EnqueueMode.PlayNow, token, sourceOccurrence: row);

    [RelayCommand(CanExecute = nameof(CanEnqueueOne))]
    private Task PlaySearchResultAsync(Guid trackId, CancellationToken token) => EnqueueAsync([trackId], EnqueueMode.PlayNow, token);

    [RelayCommand(CanExecute = nameof(CanEnqueueMany))]
    private Task PlayPlaylistAsync(ImmutableArray<Guid> tracks, CancellationToken token) => EnqueueAsync(tracks, EnqueueMode.PlayNow, token);

    [RelayCommand(CanExecute = nameof(CanEnqueueMany))]
    private Task QueueAlbumAsync(ImmutableArray<Guid> tracks, CancellationToken token) => EnqueueAsync(tracks, EnqueueMode.Append, token);

    /// <summary>Loads the exact native album rather than the displayed page of tracks.</summary>
    /// <remarks>2026-12-29: Bind the album action to the captured catalog and queue for FR-PLAYQUEUE-001#ac-mode-order.</remarks>
    [RelayCommand(CanExecute = nameof(CanQueueNativeAlbum))]
    private async Task QueueNativeAlbumAsync(Guid albumId, CancellationToken token)
    {
        var catalog = selectedCatalog;
        var revision = playback.State?.Queue.QueueRevision ?? 0;
        NativeAlbumQueueSource? source = null;
        var accepted = await ReadAsync(new ReadNativeAlbumQueue(albumId), "queue-album", value => source = value, token,
            value => value.Identity.AlbumId == albumId && catalog == selectedCatalog && SelectedIds.Contains(albumId));
        if (accepted && source is not null && catalog == selectedCatalog && SelectedIds.Contains(albumId))
            await WriteAsync(new LoadNativeAlbumQueue(playback.SessionId, revision, source), playback.Apply, token, playback.Accepts);
    }

    /// <summary>Enables the album action for one displayed source.</summary>
    /// <remarks>2026-12-29: Queue album order is defined by its admitted membership for FR-PLAYQUEUE-001#ac-mode-order.</remarks>
    private bool CanQueueNativeAlbum(Guid albumId) => CanWrite && albumId != Guid.Empty;

    [RelayCommand(CanExecute = nameof(CanEnqueueMany))]
    private Task AddToQueueAsync(ImmutableArray<Guid> tracks, CancellationToken token) => EnqueueAsync(tracks, EnqueueMode.Append, token);

    protected override void OnWriteAvailabilityChanged()
    {
        PlaySelectionCommand.NotifyCanExecuteChanged(); PlayTrackCommand.NotifyCanExecuteChanged();
        PlaySearchResultCommand.NotifyCanExecuteChanged(); PlayPlaylistCommand.NotifyCanExecuteChanged();
        QueueAlbumCommand.NotifyCanExecuteChanged(); QueueNativeAlbumCommand.NotifyCanExecuteChanged(); AddToQueueCommand.NotifyCanExecuteChanged();
        SetRatingCommand.NotifyCanExecuteChanged();
    }

    private CatalogSort CurrentSort => page?.Sort is { Key: not CatalogSortKey.PlaylistOrder } sort
        ? sort : new(CatalogSortKey.TrackNumber);
    private bool CanEnqueueMany(ImmutableArray<Guid> tracks) => CanWrite && !tracks.IsDefaultOrEmpty && tracks.Any(IsPlayable);
    private bool CanEnqueueOne(Guid trackId) => CanWrite && IsPlayable(trackId);

    /// <summary>Uses local availability and the latest catalog status to decide whether a track can play.</summary>
    /// <remarks>2026-11-27: Recheck unknown local availability against live feed status for FR-LIBRARY-001#ac-offline.</remarks>
    private bool IsPlayable(Guid id)
    {
        if (id == Guid.Empty)
            return false;
        var status = Availability?.Tracks.TryGetValue(id, out var known) == true ? known :
            Page?.Rows.FirstOrDefault(row => row.Id == id)?.Availability ??
            MusicSelection?.Rows.FirstOrDefault(row => row.Key.CatalogId == id)?.Record.Availability ?? TrackAvailability.Unknown;
        return status == TrackAvailability.Downloaded || status == TrackAvailability.Unknown && !IsCatalogOffline;
    }

    private Task LoadAsync(CatalogCategory category, CatalogFilter filter, CatalogSort sort, string? cursor, CancellationToken token, bool preserveFailure = false) =>
        ReadAsync(new BrowseCatalog(category, filter, sort, cursor), "catalog", ApplyCatalog, token,
            result => result.Category == category && result.Filter == filter && result.Sort == sort && result.Revision >= (page?.Revision ?? 0), preserveFailure);

    /// <summary>Refreshes displayed rows after visiting Direct Sync while retaining the accepted browse criteria.</summary>
    /// <remarks>2026-11-30: Show newly verified local media on return for FR-PEERSYNC-001#ac-missing-audio.</remarks>
    /// <remarks>2026-12-13: Preserve the requested native owner, terms and column sort for FR-NATIVELIBRARY-001#ac-native-query.</remarks>
    internal Task RefreshAfterDirectSyncAsync(CancellationToken token) => RequestedMusicView is not null
        ? RefreshRequestedMusicGridAsync(token, preserveFailure: true)
        : page is { } current ? LoadAsync(current.Category, current.Filter, current.Sort, null, token, preserveFailure: true) : Task.CompletedTask;

    /// <summary>Refreshes the current track browse when the host job's revision is available locally.</summary>
    /// <remarks>2026-11-27: Keep the accepted filter, grouping and sort when projecting STB18 for FR-BEETS-001#ac-edit and ac-recover.</remarks>
    internal Task<bool> RefreshMaintenanceCatalogAsync(long revision, CancellationToken token)
    {
        if (selectedCatalog is not null || page is not { Category: CatalogCategory.Library or CatalogCategory.Tracks or CatalogCategory.Search } current)
            return Task.FromResult(false);
        if (current.Revision >= revision)
            return Task.FromResult(true);
        if (RequestedMusicView is not null)
            return RefreshRequestedMusicGridAsync(token, minimumRevision: revision, preserveFailure: true);
        return ReadAsync(new BrowseCatalog(current.Category, current.Filter, current.Sort), "maintenance-catalog", ApplyCatalog, token,
            result => ReferenceEquals(page, current) && result.Category == current.Category && result.Filter == current.Filter &&
                result.Sort == current.Sort && result.Revision >= revision, preserveFailure: true);
    }

    /// <summary>Applies the latest accepted catalog page and re-evaluates the controls that depend on its rows.</summary>
    /// <remarks>2026-11-27: Notify consumers of status changes when no live refresh observation is available for FR-LIBRARY-001#ac-offline.</remarks>
    /// <remarks>2026-11-27: Re-evaluate Group by when the displayed category changes for FR-LIBRARY-003#ac-music-grouping.</remarks>
    private void ApplyCatalog(CatalogPage incoming)
    {
        var previous = IsCatalogOffline;
        SetProperty(ref page, incoming, nameof(Page));
        GroupCatalogCommand.NotifyCanExecuteChanged();
        SettleRatingProjections(incoming);
        if (previous != IsCatalogOffline)
            OnPropertyChanged(nameof(IsCatalogOffline));
        SelectedIds = [.. SelectedIds.Where(id => incoming.Rows.Any(row => row.Id == id))];
        SetProperty(ref availability, null, nameof(Availability));
        OnWriteAvailabilityChanged();
    }

    /// <summary>Applies the acknowledged queue snapshot before continuing a selection action.</summary>
    /// <remarks>2026-11-27: Supply the initiating view with its accepted Play result for FR-DISPATCH-001#ac-update.</remarks>
    private Task EnqueueAsync(ImmutableArray<Guid> tracks, EnqueueMode mode, CancellationToken token, Action<PlaybackState>? accepted = null,
        MusicGridRowKey? sourceOccurrence = null)
    {
        if (!CanEnqueueMany(tracks))
            return Task.CompletedTask;
        return WriteAsync(new EnqueueTracks(playback.SessionId, [.. tracks.Where(IsPlayable)], mode) { SourceOccurrence = sourceOccurrence }, result =>
        {
            playback.Apply(result);
            accepted?.Invoke(result);
        }, token, playback.Accepts);
    }
}
