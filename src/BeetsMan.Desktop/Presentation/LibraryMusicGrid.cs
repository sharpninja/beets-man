using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using CommunityToolkit.Mvvm.Input;

namespace BeetsMan.Desktop.Presentation;

/// <summary>Captures the filter, sort and category requested by the music workspace.</summary>
/// <remarks>2026-12-04: Open a fresh result for each accepted query under TR-MUSICGRID-ARCH-001.</remarks>
public sealed record MusicGridBrowseInput(CatalogCategory Category, CatalogFilter Filter, CatalogSort Sort)
{
    /// <summary>Names the requested Library destination for captions and scoped navigation feedback.</summary>
    /// <remarks>2026-12-15: FR-DESKTOPNAV-001#ac-latest-navigation identifies the requested grouped destination even when it shares the Tracks category.</remarks>
    internal static string DestinationName(CatalogCategory category, CatalogGrouping grouping) => grouping switch
    {
        CatalogGrouping.Artist => nameof(CatalogCategory.Artists),
        CatalogGrouping.Album => nameof(CatalogCategory.Albums),
        _ => category.ToString()
    };
}

/// <summary>Identifies the requested visible range of the current music result.</summary>
/// <remarks>2026-12-04: Keep the result identity across scroll actions for FR-MUSICGRID-001#ac-continuous-scroll.</remarks>
public sealed record MusicGridViewportInput(Guid ResultId, int Start, int Count);

/// <summary>Identifies the rows and groups selected under the active result identity.</summary>
/// <remarks>2026-12-04: Resolve complete ordered memberships for FR-MUSICGRID-001#ac-select-drag-group.</remarks>
public sealed record MusicGridSelectionInput(Guid ResultId, ImmutableArray<MusicGridRowKey> RowKeys, ImmutableArray<int> GroupIds)
{
    /// <summary>Resolves the complete filtered result when the listener explicitly selects it.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query retains rows and Album members beyond the viewport.</remarks>
    public bool EntireResult { get; init; }
}

public sealed partial class LibraryViewModel
{
    private readonly Guid musicGridSurface = Guid.NewGuid();
    private readonly Guid musicPlaylistsSurface = Guid.NewGuid();
    private readonly Dictionary<(CatalogCategory Category, CatalogGrouping Grouping), RetainedMusicView> retainedMusicViews = [];
    private readonly Dictionary<Guid, CatalogRow> musicRowsByTrack = [];
    private readonly Dictionary<Guid, CatalogRow> musicRatingMetadata = [];
    private CancellationTokenSource? musicNavigation;
    private MusicGridBrowseInput? requestedMusicView;
    private OpenNativeMusicGrid? requestedNativeMusicView;
    private MusicGridResult? musicResult;
    private MusicGridRange? musicRange;
    private MusicGridSelection? musicSelection;
    private Guid? actionableMusicResult;

    /// <summary>Gets the destination most recently requested by the listener.</summary>
    /// <remarks>2026-12-04: Preserve the requested view and its scoped recovery when navigation fails for FR-DESKTOPNAV-001.</remarks>
    public MusicGridBrowseInput? RequestedMusicView => requestedMusicView;

    /// <summary>Gets the displayed result, including the last accepted view when its refresh fails.</summary>
    /// <remarks>2026-12-04: Keep the view's accepted rows while scoped recovery is presented for FR-DESKTOPNAV-001.</remarks>
    public MusicGridResult? MusicResult => musicResult;

    /// <summary>Gets the current available viewport rows.</summary>
    /// <remarks>2026-12-04: Retain a range of one continuously scrollable result for FR-MUSICGRID-001.</remarks>
    public MusicGridRange? MusicRange => musicRange;

    /// <summary>Gets complete ordered row identities for the latest selection in the live result.</summary>
    /// <remarks>2026-12-04: Preserve repeated occurrences across selection, drag, playlist and playback for TEST-MUSICGRID-001.</remarks>
    public MusicGridSelection? MusicSelection => musicSelection;

    /// <summary>Gets whether grid actions can use the currently displayed result identity.</summary>
    /// <remarks>2026-12-04: Keep retained rows visible and guard effects until the newest result is accepted for TR-MUSICGRID-ARCH-001.</remarks>
    public bool HasActionableMusicResult => actionableMusicResult is not null;
    internal bool IsPersonalMusicCatalog => selectedCatalog is null;
    internal Microsoft.Extensions.Logging.ILogger MusicGridLogger => Services.Logger;

    /// <summary>Opens the requested filtered and sorted music result.</summary>
    /// <remarks>2026-12-04: Cancel superseded workspace navigation and accept only the current projection for FR-DESKTOPNAV-001.</remarks>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task OpenMusicGridAsync(MusicGridBrowseInput input, CancellationToken token) => NavigateMusicGridAsync(input, token);

    /// <summary>Searches the complete continuous music result.</summary>
    /// <remarks>2026-12-04: Give Search the same result and cancellation contract as Library for FR-MUSICGRID-001.</remarks>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task SearchMusicAsync(string? text, CancellationToken token)
    {
        SearchText = text ?? string.Empty;
        var sort = requestedMusicView?.Sort is { Key: not CatalogSortKey.PlaylistOrder } current ? current : new(CatalogSortKey.TrackNumber);
        return NavigateMusicGridAsync(new(CatalogCategory.Search, new(Text: SearchText), sort), token);
    }

    /// <summary>Opens albums for the requested artist without applying the previous track grouping.</summary>
    /// <remarks>2026-12-04: Use the same cancellable workspace navigation for FR-DESKTOPNAV-001.</remarks>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task OpenMusicArtistAsync(Guid artistId, CancellationToken token) => NavigateMusicGridAsync(
        new(CatalogCategory.Albums, new(ArtistId: artistId), new(CatalogSortKey.TrackNumber)), token);

    /// <summary>Opens the selected album's complete song order in the shared grid.</summary>
    /// <remarks>2026-12-04: Retain the actual catalog track number for FR-MUSICGRID-001.</remarks>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task OpenMusicAlbumAsync(Guid albumId, CancellationToken token) => NavigateMusicGridAsync(
        new(CatalogCategory.Tracks, new(AlbumId: albumId), new(CatalogSortKey.TrackNumber)), token);

    /// <summary>Loads the complete saved-playlist navigation independently of the music grid.</summary>
    /// <remarks>2026-12-04: Keep exact saved versions available for Library and Sync without a continuation action for FR-MUSICGRID-001.</remarks>
    [RelayCommand]
    private async Task LoadMusicPlaylistsAsync(CancellationToken token)
    {
        var scope = Scope;
        var sort = new CatalogSort(CatalogSortKey.Title);
        var opening = new OpenMusicGrid(musicPlaylistsSurface, CatalogCategory.Playlists, new(), sort, InitialCount: 128);
        MusicGridResult? current = null;
        await ReadAsync(opening, "saved-music-playlists", incoming => current = incoming, token,
            incoming => incoming.SurfaceId == musicPlaylistsSurface && incoming.Sort == sort && incoming.Category == CatalogCategory.Playlists,
            preserveFailure: true);
        if (current is not { } result || result.Initial.ResultId != result.ResultId || result.Initial.Start != 0 ||
            result.Initial.Rows.Length > result.Count || result.Count > 0 && result.Initial.Rows.IsDefaultOrEmpty)
            return;

        var rows = ImmutableArray.CreateBuilder<CatalogRow>(result.Count);
        var range = result.Initial;
        while (true)
        {
            rows.AddRange(range.Rows.Select(row => row.Record));
            if (rows.Count == result.Count)
                break;
            if (token.IsCancellationRequested || Scope != scope)
                return;
            MusicGridRange? next = null;
            var start = rows.Count;
            await ReadAsync(new ReadMusicGridRange(musicPlaylistsSurface, result.ResultId, start, 128), "saved-music-playlists-range",
                incoming => next = incoming, token, incoming => incoming.ResultId == result.ResultId && incoming.Start == start &&
                    !incoming.Rows.IsDefaultOrEmpty && incoming.Rows.Length <= result.Count - start, preserveFailure: true);
            if (next is not { } accepted)
                return;
            range = accepted;
        }
        var projection = new CatalogPage(result.Category, result.Filter, sort, result.Revision, rows.MoveToImmutable(), IsOffline: result.IsOffline);
        await PostAsync(scope, () => SetProperty(ref savedPlaylists, projection, nameof(SavedPlaylists)));
    }

    /// <summary>Sorts the selected catalog view while retaining its filter and grouping.</summary>
    /// <remarks>2026-12-04: Replace the active result on a displayed column-sort gesture for FR-MUSICGRID-001.</remarks>
    /// <remarks>2026-12-13: Keep the exact native filter and separate header order for FR-NATIVELIBRARY-001#ac-native-query.</remarks>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task SortMusicGridAsync(CatalogSort sort, CancellationToken token)
    {
        if (requestedNativeMusicView is { } native)
            return NavigateNativeMusicGridAsync(native with { DisplaySort = sort }, token);
        return requestedMusicView is { } current
            ? NavigateMusicGridAsync(current with { Sort = sort with { Grouping = current.Sort.Grouping } }, token)
            : Task.CompletedTask;
    }

    /// <summary>Opens a Library grouping destination with the current filtered track result.</summary>
    /// <remarks>2026-12-04: Drive grouping through Library navigation for FR-MUSICGRID-001#ac-library-navigation-grouping.</remarks>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task NavigateLibraryGroupAsync(CatalogGrouping grouping, CancellationToken token)
    {
        if (!Enum.IsDefined(grouping))
            return Task.CompletedTask;
        var current = requestedMusicView;
        var tracks = current?.Category is CatalogCategory.Library or CatalogCategory.Tracks or CatalogCategory.Search;
        var filter = tracks ? current!.Filter : new CatalogFilter();
        var sort = tracks ? current!.Sort : new CatalogSort(CatalogSortKey.TrackNumber);
        return NavigateMusicGridAsync(new(CatalogCategory.Tracks, filter, sort with { Grouping = grouping }), token);
    }

    /// <summary>Returns from a grouped track result to the same filtered and sorted tracks without grouping.</summary>
    /// <remarks>2026-12-04: Preserve the approved ungrouped return path for FR-MUSICGRID-001#ac-library-navigation-grouping.</remarks>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task NavigateLibraryTracksAsync(CancellationToken token) =>
        requestedMusicView is { Category: CatalogCategory.Tracks, Sort.Grouping: not CatalogGrouping.None }
            ? NavigateLibraryGroupAsync(CatalogGrouping.None, token)
            : NavigateMusicGridAsync(new(CatalogCategory.Tracks, new(), new(CatalogSortKey.TrackNumber)), token);

    /// <summary>Reads a visible range of the same result.</summary>
    /// <remarks>2026-12-04: Keep selection state when the realized range changes for FR-MUSICGRID-001#ac-continuous-scroll.</remarks>
    /// <remarks>2026-12-15: FR-NATIVELIBRARY-001#ac-native-query keeps the accepted native owner on retained viewport rows.</remarks>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task ShowMusicGridRangeAsync(MusicGridViewportInput input, CancellationToken token)
    {
        var current = musicResult;
        if (actionableMusicResult != input.ResultId || current is null)
            return Task.CompletedTask;
        var nativeOwner = requestedNativeMusicView?.ExpectedOwner;
        return ReadAsync(new ReadMusicGridRange(musicGridSurface, input.ResultId, input.Start, input.Count), "music-grid-viewport",
            range => ApplyMusicRange(current, range, nativeOwner), token,
            range => actionableMusicResult == range.ResultId && range.Start == input.Start);
    }

    /// <summary>Loads virtualized rows or measurement inputs without replacing the accepted viewport.</summary>
    /// <remarks>2026-12-04: Keep scroll and fit reads within the same result for FR-MUSICGRID-001.</remarks>
    internal async Task<MusicGridRange?> ReadMusicRangeAsync(MusicGridViewportInput input, CancellationToken token, bool forViewport = true)
    {
        if (actionableMusicResult != input.ResultId)
            return null;
        MusicGridRange? read = null;
        var stale = false;
        var slot = $"music-data-{input.Start}-{forViewport}";
        await ReadAsync(new ReadMusicGridRange(musicGridSurface, input.ResultId, input.Start, input.Count), slot,
            incoming =>
            {
                read = incoming;
                if (forViewport)
                {
                    RememberMusicRows(incoming.Rows);
                    SetRatingCommand.NotifyCanExecuteChanged();
                }
            }, token, incoming => actionableMusicResult == incoming.ResultId && incoming.Start == input.Start,
            preserveFailure: true, observe: result => stale = result is Outcome<MusicGridRange>.Conflict { Code: "stale-music-grid-result" });
        if (stale && forViewport && actionableMusicResult == input.ResultId)
            await RefreshRequestedMusicGridAsync(token, preserveFailure: true);
        return read?.ResultId == actionableMusicResult ? read : null;
    }

    /// <summary>Queries the exact current action selection across the complete result.</summary>
    /// <remarks>2026-12-04: Supply selection and ordered drag payloads for FR-MUSICGRID-001#ac-select-drag-group.</remarks>
    [RelayCommand(AllowConcurrentExecutions = true)]
    private Task SelectMusicGridAsync(MusicGridSelectionInput input, CancellationToken token) => ResolveMusicSelectionAsync(input, token);

    /// <summary>Returns the ordered selection accepted for a click or drag under the current result.</summary>
    /// <remarks>2026-12-04: Bind the actual destination payload to the resolved group for FR-MUSICGRID-001#ac-select-drag-group.</remarks>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query and FR-LIBRARY-002#ac-batch-local reopen an invalidated result without replaying its selection.</remarks>
    internal async Task<MusicGridSelection?> ResolveMusicSelectionAsync(MusicGridSelectionInput input, CancellationToken token,
        bool preserveFailure = false)
    {
        if (actionableMusicResult != input.ResultId)
            return null;
        MusicGridSelection? resolved = null;
        var stale = false;
        await ReadAsync(new ResolveMusicGridSelection(musicGridSurface, input.ResultId, input.RowKeys, input.GroupIds)
        {
            EntireResult = input.EntireResult
        }, "music-grid-selection",
            value =>
            {
                resolved = value;
                RememberMusicRows(value.Rows);
                SetProperty(ref musicSelection, value, nameof(MusicSelection));
                SelectedIds = [.. value.Rows.Select(row => row.Key.CatalogId).Distinct()];
            }, token, value => actionableMusicResult == value.ResultId, preserveFailure,
            observe: result => stale = result is Outcome<MusicGridSelection>.Conflict { Code: "stale-music-grid-result" });
        if (stale && actionableMusicResult == input.ResultId)
            await RefreshRequestedMusicGridAsync(token, preserveFailure: true);
        return resolved?.ResultId == actionableMusicResult ? resolved : null;
    }

    /// <summary>Opens an ordered native result through the same continuous music surface as all Library destinations.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query preserves range, sort, selection and activation ownership while native beets determines the result order.</remarks>
    internal Task<bool> NavigateNativeMusicGridAsync(OpenNativeMusicGrid request, CancellationToken token, long minimumRevision = 0,
        bool preserveFailure = false)
    {
        var category = request.Kind == BeetsMan.Host.Contracts.V1.NativeEntityKind.Album ? CatalogCategory.Albums : CatalogCategory.Tracks;
        var input = new MusicGridBrowseInput(category, new(), request.DisplaySort ?? new(CatalogSortKey.Title));
        return NavigateMusicGridAsync(input, request with { SurfaceId = musicGridSurface }, result =>
            result.Category == category && result.Sort == input.Sort && result.Revision >= minimumRevision &&
            result.NativeQuery is { } query && query.Kind == request.Kind && query.DisplaySort == request.DisplaySort &&
            query.Terms.SequenceEqual(request.Terms), token, preserveFailure);
    }

    /// <summary>Reopens the current result request through its existing native or ordinary owner.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query retains exact native terms and header sort during viewport and catalog refresh.</remarks>
    private Task<bool> RefreshRequestedMusicGridAsync(CancellationToken token, long minimumRevision = 0, bool preserveFailure = false) =>
        requestedNativeMusicView is { } native ? NavigateNativeMusicGridAsync(native, token, minimumRevision, preserveFailure) :
        requestedMusicView is { } view ? NavigateMusicGridAsync(view, token, minimumRevision, preserveFailure) : Task.FromResult(false);

    /// <summary>Identifies the exact current result to use in a separate approved native review.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-bulk-review shares the native selection with the ordinary Library interaction owner.</remarks>
    internal ResolveMusicGridSelection? CurrentNativeSelection(bool entire) =>
        musicResult is { } current && actionableMusicResult == current.ResultId &&
        (entire || musicSelection?.ResultId == current.ResultId)
            ? new ResolveMusicGridSelection(musicGridSurface, current.ResultId,
                entire ? [] : [.. musicSelection!.Rows.Select(row => row.Key)], []) { EntireResult = entire }
            : null;

    private Task<bool> NavigateMusicGridAsync(MusicGridBrowseInput input, CancellationToken token, long minimumRevision = 0,
        bool preserveFailure = false) => NavigateMusicGridAsync(input, new OpenMusicGrid(musicGridSurface, input.Category, input.Filter, input.Sort),
            result => result.Category == input.Category && result.Filter == input.Filter && result.Sort == input.Sort && result.Revision >= minimumRevision,
            token, preserveFailure);

    /// <summary>Fences ordinary and native grid requests under one cancellable navigation slot.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query applies the chosen stock sequence under the existing shared music surface.</remarks>
    /// <remarks>2026-12-15: FR-DESKTOPNAV-001#ac-latest-navigation retains rows only for the exact current dataset. FR-LIBRARY-001#ac-browse uses the complete filter, and FR-NATIVELIBRARY-001#ac-native-query uses the scoped native request.</remarks>
    private Task<bool> NavigateMusicGridAsync(MusicGridBrowseInput input, IQuery<MusicGridResult> query, Predicate<MusicGridResult> matches,
        CancellationToken token, bool preserveFailure = false)
    {
        if (!IsActive || token.IsCancellationRequested)
            return Task.FromResult(false);

        StopMusicNavigation();
        musicNavigation = CancellationTokenSource.CreateLinkedTokenSource(token);
        DiscardQuery("music-grid-viewport");
        DiscardQuery("music-grid-selection");
        musicRowsByTrack.Clear();
        SetActionableMusicResult(null);
        var native = query as OpenNativeMusicGrid;
        requestedNativeMusicView = native;
        SetProperty(ref requestedMusicView, input, nameof(RequestedMusicView));
        if (retainedMusicViews.TryGetValue((input.Category, input.Sort.Grouping), out var retained) && retained.Matches(input.Filter, native))
            ApplyMusicRange(retained.Result, retained.Range, retain: false);
        else
            ClearMusicProjection();

        return ReadAsync(query, "music-grid-navigation", result =>
        {
            SetActionableMusicResult(result.ResultId);
            SetProperty(ref musicSelection, null, nameof(MusicSelection));
            SelectedIds = [];
            SetProperty(ref availability, null, nameof(Availability));
            ApplyMusicRange(result, result.Initial, native?.ExpectedOwner);
        }, musicNavigation.Token, result => requestedMusicView == input && result.SurfaceId == musicGridSurface && matches(result),
            preserveFailure, logNavigationFailure: true);
    }

    private void ApplyMusicRange(MusicGridResult result, MusicGridRange range, NativeCatalogScope? nativeOwner = null, bool retain = true)
    {
        var wasOffline = IsCatalogOffline;
        SetProperty(ref musicResult, result, nameof(MusicResult));
        SetProperty(ref musicRange, range, nameof(MusicRange));
        RememberMusicRows(range.Rows);
        if (retain)
            retainedMusicViews[(result.Category, result.Sort.Grouping)] = new(result, range, nativeOwner);

        var projection = new CatalogPage(result.Category, result.Filter, result.Sort, result.Revision,
            [.. range.Rows.Select(row => row.Record)], IsOffline: result.IsOffline);
        SetProperty(ref page, projection, nameof(Page));
        SettleRatingProjections(projection);
        if (wasOffline != IsCatalogOffline)
            OnPropertyChanged(nameof(IsCatalogOffline));
        OnWriteAvailabilityChanged();
    }

    private void ClearMusicProjection()
    {
        SetProperty(ref musicResult, null, nameof(MusicResult));
        SetProperty(ref musicRange, null, nameof(MusicRange));
        SetProperty(ref musicSelection, null, nameof(MusicSelection));
        SetProperty(ref page, null, nameof(Page));
        SelectedIds = [];
    }

    private void RememberMusicRows(ImmutableArray<MusicGridRow> rows)
    {
        foreach (var row in rows)
        {
            musicRowsByTrack[row.Key.CatalogId] = row.Record;
            if (row.Record.TrackRevision > 0)
                musicRatingMetadata[row.Key.CatalogId] = row.Record;
        }
    }

    private void SetActionableMusicResult(Guid? result)
    {
        var available = HasActionableMusicResult;
        actionableMusicResult = result;
        if (available != HasActionableMusicResult)
            OnPropertyChanged(nameof(HasActionableMusicResult));
    }

    private void StopMusicNavigation()
    {
        if (musicNavigation is not { } previous)
            return;
        musicNavigation = null;
        previous.Cancel();
        previous.Dispose();
    }

    private void ResetMusicGrid()
    {
        StopMusicNavigation();
        retainedMusicViews.Clear();
        musicRowsByTrack.Clear();
        musicRatingMetadata.Clear();
        SetActionableMusicResult(null);
        requestedNativeMusicView = null;
        SetProperty(ref requestedMusicView, null, nameof(RequestedMusicView));
        ClearMusicProjection();
    }

    protected override void OnDisposed() => ResetMusicGrid();

    /// <summary>Stores the latest accepted range for a category and grouping with its exact dataset identity.</summary>
    /// <remarks>2026-12-15: FR-LIBRARY-001#ac-browse and FR-NATIVELIBRARY-001#ac-native-query keep retained rows scoped while the header sort changes.</remarks>
    private sealed record RetainedMusicView(MusicGridResult Result, MusicGridRange Range, NativeCatalogScope? NativeOwner)
    {
        internal bool Matches(CatalogFilter filter, OpenNativeMusicGrid? native) =>
            native is null
                ? NativeOwner is null && Result.NativeQuery is null && Result.Filter == filter
                : NativeOwner == native.ExpectedOwner && !native.Terms.IsDefault && Result.NativeQuery is { } criteria &&
                    criteria.Kind == native.Kind && criteria.Terms.AsSpan().SequenceEqual(native.Terms.AsSpan());
    }
}
