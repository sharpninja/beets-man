using System.Collections.Immutable;
using System.ComponentModel;
using System.Globalization;
using System.Windows.Input;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using BeetsMan.Desktop.Application.MediaJobs;
using BeetsMan.Desktop.Application.NativeIntake;
using Microsoft.Extensions.Logging;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Desktop.Presentation;
using CommunityToolkit.Mvvm.ComponentModel;

namespace BeetsMan.Desktop.Views;

/// <summary>Displays catalog navigation, the Details grid, and playlist edits in one window.</summary>
/// <remarks>2026-11-26: Bind the approved STB02 and STB03 catalog and inline draft actions for FR-LIBRARY-001#ac-browse, ac-offline and FR-DISPATCH-001#ac-routing.</remarks>
/// <remarks>2026-11-26: Sort across the complete result set and allow column resizing for FR-LIBRARY-001#ac-browse.</remarks>
/// <remarks>2026-11-27: Bind app-owned spacing to the accepted layout for TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout.</remarks>
internal sealed partial class LibraryView : UserControl
{
    internal const string SaveGlyph = "F0 M 1,1 H 9 L 12,4 V 12 H 1 Z M 3,2 H 8 V 5 H 3 Z M 3,7 H 10 V 11 H 3 Z";
    private static readonly CatalogSort DefaultSort = new(CatalogSortKey.TrackNumber);
    private readonly LibraryViewModel library;
    private readonly DirectPeerSyncView? directSync;
    private readonly PlaylistDraftViewModel draft;
    private readonly Dictionary<Guid, CatalogRow> tracks = [];
    private readonly PlaybackBar? playbackBar;
    private readonly PlayerPresentationsView? presentations;
    private readonly NowPlayingView? nowPlaying;
    private readonly QueueView? compactQueue;
    private readonly QueueView? mainQueue;
    private readonly QueueView? nowPlayingQueue;
    private readonly QueueView? visualizerQueue;
    private readonly LibraryBatchControls? batchControls;
    private readonly GuidedImportPanel? guidedImport;
    private readonly MediaJobsDialog? media;
    private readonly LibraryMaintenancePanel? maintenance;
    private readonly NativeGuidedIntakePanel? nativeIntake;
    private readonly NativeLibraryQueryPanel? nativeQuery;
    private readonly NativeMaintenanceReviewPanel? nativeMaintenance;
    private readonly WrapPanel legacyLibraryActions = new WrapPanel { Orientation = Orientation.Horizontal }.WithSpacing(itemGap: 8, lineGap: 8);
    private readonly PlaylistSaveError? playlistSaveError;
    private readonly TagEditPanel? tags;
    private readonly Button? loadSavedIntoQueue;
    private readonly Dictionary<Guid, (PlaylistVersion Version, string Name, long? FeedRevision)> savedReceipts = [];
    private HashSet<Guid> visualSelection = [];
    private SavedMenuItem[] visibleSaved = [];
    private readonly ShellViewModel? shell;
    private readonly StackPanel savedControls = new StackPanel().WithSpacing(gap: 3);
    private readonly TextBlock heading = Heading("Library", 29);
    private readonly TextBlock catalogStatus = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock draftStatus = new() { TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel savedNamesPanel = DesktopTheme.StyleDataList(new StackPanel()).WithSpacing(gap: 3);
    private readonly TextBox search = new() { PlaceholderText = "Search the library", MinWidth = 160 };
    private readonly TextBox playlistName = new() { PlaceholderText = "Playlist name" };
    private readonly MusicGridControl<PlaylistLine> draftRows = new() { MinHeight = 100 };
    private readonly List<PlaylistLine> playlistLines = [];
    private DataGridCollectionView? playlistLinesView;
    private Guid? displayedDraftId;
    private readonly Dictionary<DataGridColumn, (string Title, CatalogSortKey Sort)> detailColumns = [];
    private readonly Dictionary<Workspace, Button> primaryNavigation = [];
    private readonly Dictionary<CatalogCategory, Button> catalogNavigation = [];
    private readonly Dictionary<CatalogGrouping, Button> groupNavigation = [];
    private Button? queueNavigation;
    private readonly MusicGridControl<LibraryDetail> details = new()
    {
        GridLinesVisibility = DataGridGridLinesVisibility.All, HeadersVisibility = DataGridHeadersVisibility.Column
    };
    private readonly Button play;
    private readonly Button enqueue;
    private readonly Button? trackDetailsButton;
    private readonly Button openArtist;
    private readonly Button openAlbum;
    private readonly Button add;
    private readonly Button retryCatalog;
    private readonly Button? requestAudio;
    private readonly Grid playlistEditor;
    private Border? arrivalDraftDialog;
    private bool replacingRows;
    private bool selectedWholeGroup;
    private bool projectingName;
    private CatalogCategory? displayedCategory;
    private MusicGridResult? displayedResult;
    private (PresentationScope Scope, CatalogCategory Category, CatalogFilter Filter, ImmutableArray<MusicGridRowKey> Keys)? pendingGroupingSelection;
    private CancellationTokenSource? selectionRestore;
    private Action? showLibrary;
    private Action? showQueue;
    private Action? showPlaylist;

    /// <summary>Binds one catalog and one playlist owner to the shared details and list panes.</summary>
    /// <remarks>2026-11-26: Open the host Sync directory while preserving Android arrival and playlist owners for FR-FILESYNC-001#ac-mirror and ac-arrival.</remarks>
    /// <remarks>2026-11-26: Keep the same Settings shell while switching to SCR32 for FR-SETTINGS-001#ac-shortcuts.</remarks>
    /// <remarks>2026-11-26: Keep SCR29 in the normal Settings shell for FR-BEETS-001#ac-open and FR-CONFIG-001#ac-defaults.</remarks>
    /// <remarks>2026-11-26: Compose SCR36 to SCR38 around the existing host job owner for FR-BEETS-001#ac-import.</remarks>
    /// <remarks>2026-11-26: Open SCR39 and its accepted job from the selected Details track for FR-BEETS-001#ac-edit.</remarks>
    /// <remarks>2026-11-27: Bind SCR04 to the inline draft and shell for FR-DISPATCH-001#ac-update.</remarks>
    /// <remarks>2026-11-27: Follow the approved STB03 Library route for FR-LIBRARY-001#ac-browse and FR-PLAYER-001#ac-transport.</remarks>
    /// <remarks>2026-11-27: Share the saved CLI profile names with Now Playing for FR-CLI-001#ac-switch.</remarks>
    /// <remarks>2026-11-27: Bind Library Group by to the accepted catalog query for FR-LIBRARY-003#ac-music-grouping.</remarks>
    /// <remarks>2026-11-27: Host SCR40 and SCR41 in the originating Details workspace for FR-BEETS-001#ac-edit and ac-recover.</remarks>
    /// <remarks>2026-11-27: Host the approved Instances tab and its owned dialogs for FR-RECORDS-001#ac-register.</remarks>
    /// <remarks>2026-11-27: Host Records and both review dialogs for FR-RECORDS-001#ac-notify, ac-replicate and ac-offline.</remarks>
    /// <remarks>2026-11-30: Route standalone Sync to Direct Sync for FR-PEERSYNC-001#ac-discovery.</remarks>
    /// <remarks>2026-12-13: Host the approved media job states and CD Settings handoff for FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc and ac-convert-extract.</remarks>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query, ac-bulk-review and ac-import-retag mount the approved actions around the existing music grid.</remarks>
    internal LibraryView(LibraryViewModel library, PlaylistDraftViewModel draft, SyncWorkspaceView? sync = null, ShellViewModel? shell = null,
        PlaybackViewModel? player = null, QueueViewModel? queue = null, LibraryBatchViewModel? batch = null, SettingsViewModel? settings = null,
        ExtensionsViewModel? extensions = null, CliPlaybackViewModel? cliPlayback = null, DiagnosticsViewModel? diagnostics = null,
        Func<Control, Task<Guid?>>? pickPluginPackage = null, ShortcutsViewModel? shortcuts = null, BootstrapSettings? storage = null,
        bool hasHost = false, HostLibraryViewModel? importHost = null, string? hostName = null, TagEditViewModel? tagEditor = null,
        ActionErrorViewModel? actionError = null, ReplicaViewModel? replica = null, RegistryConnection? registry = null, DirectPeerSyncView? directSync = null,
        Func<PointerPressedEventArgs, IDataTransfer, DragDropEffects, Task<DragDropEffects>>? transferCatalogDrag = null,
        HostLibraryViewModel? maintenanceHost = null, MediaJobViewModel? mediaJobs = null,
        Func<MediaImportTarget?>? mediaImportTarget = null, ILogger? mediaLogger = null,
        NativeLibraryViewModel? nativeLibraryModel = null, NativeIntakeViewModel? nativeIntakeModel = null,
        NativeTrackDetailsViewModel? trackDetailsModel = null, DesktopVideoServices? video = null, Func<Guid>? selectBundledVideo = null)
    {
        this.library = library;
        this.directSync = directSync;
        this.draft = draft;
        this.shell = shell;
        if (nativeLibraryModel is not null && mediaLogger is not null)
        {
            nativeMaintenance = new(nativeLibraryModel, library, mediaLogger);
            nativeQuery = new(nativeLibraryModel, library, mediaLogger, nativeMaintenance.OpenReadTagsAsync, nativeMaintenance.OpenBulkReviewAsync);
            nativeQuery.FilteredSelectionResolved += PresentResolvedGridSelection;
        }
        if (nativeIntakeModel is not null)
            nativeIntake = new(nativeIntakeModel, mediaLogger, selectedTracks: ResolveNativeRetagTracksAsync);
        if (mediaJobs is not null && shell is not null && mediaImportTarget is not null && mediaLogger is not null)
            media = new(mediaJobs, mediaImportTarget, () => shell.NavigateCommand.Execute(new WorkspaceRoute(Workspace.LibrarySettings)),
                mediaLogger, nativeIntake is null ? null : draft => nativeIntake.OpenPublishedAsync(new(draft.JobId, draft.JobRevision,
                    [.. draft.Files.Select((file, ordinal) => new PublishedMediaMember(ordinal, file.Sha256))])),
                player is null ? null : async (device, disc) =>
                {
                    await player.PlayAudioDiscAsync(device.DeviceId, disc.LayoutDigest, CancellationToken.None);
                    if (player.Failure is { } failure)
                        return failure.Issues.FirstOrDefault()?.Code ?? failure.Code ?? "The audio CD could not be played.";
                    if (player.State?.Queue.OpticalAlbum?.LayoutDigest != disc.LayoutDigest)
                        return "Audio CD playback is unavailable.";
                    showQueue?.Invoke();
                    return null;
                });
        if (directSync is not null)
        {
            requestAudio = IconButton("Review missing audio", "Library.RequestAudio", "M 7,1 H 9 V 8 L 12,5 L 13,6 L 8,11 L 3,6 L 4,5 L 7,8 Z M 2,12 H 14 V 14 H 2 Z", null);
            requestAudio.IsVisible = false;
            requestAudio.Click += async (_, _) =>
            {
                if (SelectedMissingAudio() is { } track)
                    await directSync.ReviewMissingAudioAsync(track);
            };
        }
        playlistSaveError = shell is not null && actionError is not null ? new(draft, shell, actionError, playlistName) : null;
        guidedImport = shell is not null && importHost is not null ? new GuidedImportPanel(importHost, shell, hostName, tagEditor) : null;
        maintenance = shell is not null && (maintenanceHost ?? importHost) is { } libraryMaintenance
            ? new LibraryMaintenancePanel(libraryMaintenance, library, shell, hasHost || importHost is not null) : null;
        tags = guidedImport is not null && tagEditor is not null && shell is not null ? new(tagEditor, shell, guidedImport.ShowTagJobAsync) : null;
        playbackBar = player is null ? null : new PlaybackBar(player, track => tracks.GetValueOrDefault(track));
        // 2026-12-27: Library and Now Playing share the same exact-track modal for FR-PLAYBACKPROFILE-001#ac-track-details.
        var videoChoice = video is null || player is null ? null : new VideoChoiceView(video, player);
        var trackDetails = trackDetailsModel is null ? null : new NativeTrackDetailsDialog(trackDetailsModel, () => tracks.Values,
            videoChoice is null ? null : videoChoice.OpenFromDetailsAsync,
            videoChoice is null ? null : videoChoice.ReadPreferenceAsync);
        if (videoChoice is not null && trackDetails is not null)
            videoChoice.PreferenceChanged += trackDetails.ShowVideoPreference;
        if (trackDetails is not null)
        {
            trackDetailsButton = IconButton("Track Details", "Library.TrackDetails",
                "M 2,1 H 14 V 15 H 2 Z M 5,4 H 11 V 5 H 5 Z M 5,7 H 11 V 8 H 5 Z M 5,10 H 10 V 11 H 5 Z", null);
            trackDetailsButton.IsEnabled = false;
            trackDetailsButton.Click += async (_, _) =>
            {
                if (SelectedTrackForDetails() is { } track)
                    await trackDetails.OpenAsync(track);
            };
        }
        nowPlaying = player is not null && shell is not null ? new NowPlayingView(player, shell, track => tracks.GetValueOrDefault(track),
            settings, () => tracks.Keys, extensions, cliPlayback, trackDetails is null ? null : trackDetails.OpenFromPlaybackAsync,
            trackDetails is null ? null : trackDetails.CanOpenFromPlayback, videoChoice is null ? null : videoChoice.OpenFromPlaybackAsync)
            { IsVisible = false } : null;
        batchControls = batch is null ? null : new LibraryBatchControls(batch, track => tracks.GetValueOrDefault(track));
        play = IconButton("Play selected", "Library.PlaySelection", PlaybackBar.PlayIcon, nowPlaying is null ? library.PlaySelectionCommand : null);
        enqueue = IconButton("Add to queue", "Library.AddToQueue", "M 1,1 H 12 V 2 H 1 Z M 1,4 H 12 V 5 H 1 Z M 1,7 H 6 V 8 H 1 Z M 9,7 H 11 V 9 H 13 V 11 H 11 V 13 H 9 V 11 H 7 V 9 H 9 Z", library.AddToQueueCommand);
        openArtist = IconButton("Open artist", "SCR06.C01", "M 8,0 A 3,3 0 1 1 8,6 A 3,3 0 0 1 8,0 Z M 1,15 V 12 A 7,5 0 0 1 15,12 V 15 Z", library.OpenMusicArtistCommand);
        openAlbum = IconButton("Open album", "SCR07.C01", "M 1,3 H 7 L 9,5 H 15 V 14 H 1 Z M 3,1 H 8 L 10,3 H 15 V 4 H 10 L 8,2 H 3 Z", library.OpenMusicAlbumCommand);
        if (nowPlaying is not null && player is not null && shell is not null)
            BindSelectedPlayback(shell, player);
        add = IconButton("Add selected", "Library.Playlist.AddSelected", "M 5,1 H 7 V 5 H 11 V 7 H 7 V 11 H 5 V 7 H 1 V 5 H 5 Z", draft.AddSelectedCommand);
        if (queue is not null)
        {
            void RevealDraft()
            {
                showLibrary?.Invoke();
                showPlaylist?.Invoke();
            }
            compactQueue = new QueueView(queue, draft, id => tracks.GetValueOrDefault(id), compact: true, RevealDraft, library)
                .WithSpacing(margin: new Thickness(15));
            mainQueue = new QueueView(queue, draft, id => tracks.GetValueOrDefault(id), compact: false, RevealDraft, library) { IsVisible = false }
                .WithSpacing(margin: new Thickness(18));
            // 2026-12-29: Every queue projection uses the existing live session for FR-PLAYQUEUE-001#ac-fullscreen-queue.
            if (nowPlaying is not null)
            {
                nowPlayingQueue = new QueueView(queue, draft, id => tracks.GetValueOrDefault(id), compact: true, RevealDraft, library);
                visualizerQueue = new QueueView(queue, draft, id => tracks.GetValueOrDefault(id), compact: true, RevealDraft, library);
            }
            loadSavedIntoQueue = IconButton("Load saved playlist into queue", "Library.Queue.LoadSaved",
                "M 1,1 H 12 V 2 H 1 Z M 1,4 H 12 V 5 H 1 Z M 1,7 H 7 V 8 H 1 Z M 8,7 L 13,10 L 8,13 Z", null);
            loadSavedIntoQueue.IsVisible = false;
            loadSavedIntoQueue.Click += async (_, _) =>
            {
                if (loadSavedIntoQueue.CommandParameter is not PlaylistVersion saved || !queue.LoadPlaylistCommand.CanExecute(saved))
                    return;
                await queue.LoadPlaylistCommand.ExecuteAsync(saved);
                if (queue.Queue?.BackingPlaylist == saved && queue.Failure is null)
                    showQueue?.Invoke();
            };
            queue.LoadPlaylistCommand.CanExecuteChanged += (_, _) => loadSavedIntoQueue.IsEnabled = queue.LoadPlaylistCommand.CanExecute(loadSavedIntoQueue.CommandParameter);
        }
        AutomationProperties.SetAutomationId(details, "Library.Details");
        AutomationProperties.SetAutomationId(heading, "Library.CatalogHeading");
        retryCatalog = ButtonFor("Retry", "Library.RetryCatalog", null);
        retryCatalog.IsVisible = false;
        retryCatalog.Click += async (_, _) =>
        {
            if (library.Failure?.Retry is { } retry)
                await retry(CancellationToken.None);
        };
        AutomationProperties.SetAutomationId(playlistName, "Library.Playlist.Name");
        AutomationProperties.SetName(playlistName, "Playlist name");
        AutomationProperties.SetAutomationId(draftRows, "Library.Playlist.Order");
        AutomationProperties.SetName(draftRows, "Playlist order");
        AutomationProperties.SetAutomationId(catalogStatus, "Library.Status");
        AutomationProperties.SetAutomationId(draftStatus, "Library.Playlist.Status");
        AutomationProperties.SetAutomationId(savedNamesPanel, "Library.SavedPlaylists");
        details.SelectionChanged += SelectionChanged;
        details.Sorting += async (_, args) =>
        {
            args.Handled = true;
            await SortLibraryColumnAsync(args.Column);
        };
        details.BindActivation(OpenSelectionAsync, IsRatingInput);
        draftRows.AddTextColumn("Title", nameof(PlaylistLine.Title), row => row.Title, 2, textEms: 9.5);
        draftRows.AddRatingColumn(library, row => row.Metadata, row => row.Entry.EntryId, "Library.Draft.Rating",
            $"{nameof(PlaylistLine.Metadata)}.{nameof(CatalogRow.Rating)}");
        draftRows.BindActivation(row => library.PlayTrackCommand.CanExecute(row.Entry.TrackId)
            ? library.PlayMusicOccurrenceCommand.ExecuteAsync(new(row.Entry.TrackId, row.Entry.EntryId)) : Task.CompletedTask, IsRatingInput);
        BindPlaylistDrag(transferCatalogDrag);
        playlistName.TextChanged += (_, _) =>
        {
            if (!projectingName)
                draft.Name = playlistName.Text ?? string.Empty;
        };

        var section = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto,Auto") }.WithSpacing(rowGap: 12, margin: new Thickness(18));
        ratingReload = TrackRatingRecovery.CreateReload(library, "Library.Rating.Reload");
        Place(section, new StackPanel { Children = { heading, catalogStatus, ratingReload, retryCatalog } }.WithSpacing(gap: 4), 0);
        Place(section, Toolbar(), 1);
        Place(section, details, 2);
        if (maintenance is not null)
            Place(section, maintenance.Status, 4);
        playlistEditor = BuildPlaylistEditor();
        var list = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*") }.WithSpacing(rowGap: 12, margin: new Thickness(15));
        Place(list, Heading("Playlist", 22), 0);
        Place(list, ButtonFor("New playlist", "SCR10.C01", draft.NewCommand), 1);
        Place(list, playlistEditor, 2);

        var layout = new Grid { ColumnDefinitions = new ColumnDefinitions("184,*,285"), RowDefinitions = new RowDefinitions("*,Auto") };
        WorkspaceChrome.SetBackdrop(layout);
        var page = WorkspaceChrome.Card().WithSpacing(margin: new Thickness(0, 5, 8, 5));
        Place(layout, page, 0, 1);
        Grid.SetColumnSpan(page, 2);
        var listPane = WorkspaceChrome.Card(sync is null && compactQueue is null ? list : BuildListTabs(list, sync, compactQueue))
            .WithSpacing(margin: new Thickness(0, 10, 14, 10));
        var plugins = extensions is null ? null : new PluginsView(extensions, pickPluginPackage, selectBundledVideo);
        // 2026-11-26: Share SCR24 between the player and Settings for FR-PLUGINS-001#ac-recovery.
        var pluginDiagnostics = extensions is null ? null : new PluginDiagnosticsReview(extensions, player);
        var settingsPane = settings is not null && shell is not null
            ? new SettingsView(settings, shell, cliPlayback, player, track => tracks.GetValueOrDefault(track), diagnostics, plugins,
                shortcuts, storage, hasHost, sharedNavigation: true, openDiscLookup: media is null ? null :
                    () => _ = media.RunActionAsync(media.OpenDiscAsync),
                openGuidedImport: media is null || nativeIntake is null && guidedImport is null ? null : () =>
                    _ = media.RunActionAsync(() => nativeLibraryModel?.Catalog is not null && nativeIntake is not null ? nativeIntake.OpenAsync() :
                        guidedImport?.OpenSourcesAsync() ?? Task.CompletedTask),
                backToMediaSources: media is null ? null : media.Open) { IsVisible = false } : null;
        layout.SizeChanged += (_, args) =>
        {
            var compact = args.NewSize.Width < 1008;
            var width = new GridLength(compact ? 158 : 184);
            if (layout.ColumnDefinitions[0].Width != width)
                layout.ColumnDefinitions[0].Width = width;
            settingsPane?.SetCompactCategories(compact);
        };
        var instances = shell is not null && replica is not null && registry is not null
            ? new RegisteredInstancesPanel(replica, shell, registry) : null;
        var records = instances is not null && replica is not null && shell is not null ? new ReplicaRecordsPanel(replica, shell) : null;
        var directory = shell is not null ? sync?.CreateDirectory(shell, instances, records, directSync) : null;
        var navigation = Navigation(settingsPane is not null ? shell : null, nowPlaying is not null ? shell : null,
            sync is not null || directSync is not null ? shell : null, directory is not null || directSync is not null, settingsPane?.CategoryNavigation, out var catalogPane);
        settingsPane?.BindNavigationAvailability(navigation);
        showLibrary = () => ShowMainQueue(false);
        showQueue = () => ShowMainQueue(true);
        Place(layout, navigation, 0, 0);
        Place(layout, section, 0, 1);
        Place(layout, listPane, 0, 2);
        if (directory is not null)
        {
            Place(layout, directory, 0, 1);
            Grid.SetColumnSpan(directory, 2);
        }
        if (directSync is not null && directory is null)
        {
            Place(layout, directSync, 0, 1);
            Grid.SetColumnSpan(directSync, 2);
        }
        if (mainQueue is not null)
        {
            Place(layout, mainQueue, 0, 1);
            Grid.SetColumnSpan(mainQueue, 2);
        }
        if (guidedImport is not null)
        {
            Place(layout, guidedImport.Jobs, 0, 1);
            Grid.SetColumnSpan(guidedImport.Jobs, 2);
        }
        if (settingsPane is not null)
        {
            Place(layout, settingsPane, 0, 1);
            Grid.SetColumnSpan(settingsPane, 2);
        }
        Border? windowedNowPlaying = null;
        if (nowPlaying is not null)
        {
            windowedNowPlaying = new Border { Child = nowPlaying };
            Place(layout, windowedNowPlaying, 0, 1);
            Grid.SetColumnSpan(windowedNowPlaying, 2);
        }
        Control workspace = layout;
        if (playbackBar is not null && player is not null && shell is not null)
        {
            presentations = new PlayerPresentationsView(layout, playbackBar, shell, player, extensions,
                track => tracks.GetValueOrDefault(track), pluginDiagnostics?.Dialog, windowedNowPlaying, nowPlayingQueue, visualizerQueue);
            workspace = presentations;
        }
        else if (playbackBar is not null)
        {
            Place(layout, playbackBar, 1);
            Grid.SetColumnSpan(playbackBar, 3);
        }
        var dialogs = new List<Control>();
        if (presentations is null && settingsPane is not null && pluginDiagnostics is not null)
            dialogs.Add(pluginDiagnostics.Dialog);
        if (sync is not null)
        {
            dialogs.Add(sync.LayoutReview);
            dialogs.Add(sync.Review);
            dialogs.Add(sync.TransferReview);
        }
        if (batchControls is not null)
            dialogs.Add(batchControls.Dialog);
        if (arrivalDraftDialog is not null)
            dialogs.Add(arrivalDraftDialog);
        if (directory is not null)
            dialogs.Add(directory.PairingDialog);
        if (instances is not null)
        {
            dialogs.Add(instances.RegistrationDialog);
            dialogs.Add(instances.RevocationDialog);
        }
        if (records is not null)
        {
            dialogs.Add(records.ConflictDialog);
            dialogs.Add(records.SnapshotDialog);
        }
        if (guidedImport is not null)
        {
            dialogs.Add(guidedImport.SourceDialog);
            dialogs.Add(guidedImport.ReviewDialog);
        }
        if (tags is not null)
            dialogs.Add(tags.Dialog);
        if (trackDetails is not null)
            dialogs.Add(trackDetails.Dialog);
        if (maintenance is not null)
            dialogs.Add(maintenance.Dialog);
        if (playlistSaveError is not null)
            dialogs.Add(playlistSaveError.Dialog);
        if (media is not null)
            dialogs.Add(media.Dialog);
        if (nativeQuery is not null)
            dialogs.Add(nativeQuery.Dialog);
        if (nativeMaintenance is not null)
            dialogs.Add(nativeMaintenance.Dialog);
        if (nativeIntake is not null)
            dialogs.Add(nativeIntake.Dialog);
        if (videoChoice is not null)
            dialogs.Add(videoChoice.Dialog);
        Content = dialogs.Count == 0 ? workspace : WorkspaceDialog.Attach(new Grid { Children = { workspace } }, [.. dialogs]);
        if (nativeLibraryModel is not null)
            BindNativeLibraryOwner(nativeLibraryModel, details);
        if (shell is not null && player is not null && shortcuts is not null)
            BindContextualShortcuts(shell, player, shortcuts);
        AttachedToVisualTree += (_, _) =>
        {
            library.PropertyChanged += LibraryChanged;
            draft.PropertyChanged += DraftChanged;
            draft.SaveCommand.PropertyChanged += DraftSaveChanged;
            if ((settingsPane is not null || nowPlaying is not null || directory is not null || directSync is not null || guidedImport is not null) && shell is not null)
            {
                shell.PropertyChanged += WorkspaceChanged;
                ProjectWorkspace();
            }
            PresentCatalog();
            PresentDraft();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            library.PropertyChanged -= LibraryChanged;
            draft.PropertyChanged -= DraftChanged;
            draft.SaveCommand.PropertyChanged -= DraftSaveChanged;
            if ((settingsPane is not null || nowPlaying is not null || directory is not null || directSync is not null || guidedImport is not null) && shell is not null)
                shell.PropertyChanged -= WorkspaceChanged;
        };
        PresentCatalog();
        PresentDraft();

        void ShowMainQueue(bool displayQueue)
        {
            directory?.SetActive(false);
            directSync?.SetActive(false);
            if (settingsPane is not null)
                settingsPane.IsVisible = false;
            if (nowPlaying is not null)
                nowPlaying.IsVisible = false;
            if (guidedImport is not null)
                guidedImport.Jobs.IsVisible = false;
            catalogPane.IsVisible = true;
            if (mainQueue is not null)
                mainQueue.IsVisible = displayQueue;
            section.IsVisible = listPane.IsVisible = !displayQueue || mainQueue is null;
            ProjectNavigation();
        }

        void WorkspaceChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(ShellViewModel.State))
                ProjectWorkspace();
        }

        void ProjectWorkspace()
        {
            var showSync = (directory is not null || directSync is not null) && shell?.State?.Route is { Workspace: Workspace.Sync, PeerId: null };
            var showSettings = settingsPane is not null && (shell?.State?.Route.Workspace == Workspace.Settings ||
                storage is not null && shell?.State?.Route.Workspace == Workspace.LibrarySettings ||
                diagnostics is not null && shell?.State?.Route.Workspace == Workspace.Diagnostics ||
                plugins is not null && shell?.State?.Route.Workspace == Workspace.Extensions ||
                shortcuts is not null && shell?.State?.Route.Workspace == Workspace.Shortcuts);
            var showNowPlaying = nowPlaying is not null && (shell?.State?.Route.Workspace == Workspace.NowPlaying ||
                shell?.State?.Mode == PresentationMode.FullNowPlaying);
            var showJobs = guidedImport is not null && shell?.State?.Route.Workspace == Workspace.LibraryJobs;
            if (showSettings || showNowPlaying || showSync || showJobs)
            {
                catalogPane.IsVisible = showJobs || showSync && directory is not null;
                section.IsVisible = listPane.IsVisible = false;
                if (mainQueue is not null)
                    mainQueue.IsVisible = false;
                if (settingsPane is not null)
                    settingsPane.IsVisible = showSettings;
                if (nowPlaying is not null)
                    nowPlaying.IsVisible = showNowPlaying;
                if (guidedImport is not null)
                    guidedImport.Jobs.IsVisible = showJobs;
                directory?.SetActive(showSync);
                if (directory is null)
                    directSync?.SetActive(showSync);
            }
            else if (settingsPane?.IsVisible == true || nowPlaying?.IsVisible == true || directory?.IsVisible == true || directSync?.IsVisible == true || guidedImport?.Jobs.IsVisible == true)
            {
                var returningFromDirectSync = directSync?.IsVisible == true && shell?.State?.Route.Workspace == Workspace.Library;
                ShowMainQueue(false);
                if (returningFromDirectSync)
                    _ = library.RefreshAfterDirectSyncAsync(CancellationToken.None);
            }
            ProjectNavigation();
        }
    }

    /// <summary>Loads the normal Library overview on the first activation of this view.</summary>
    /// <remarks>2026-11-26: Reuse the STB03 catalog query for FR-LIBRARY-001#ac-browse.</remarks>
    internal Task OpenAsync() => Task.WhenAll(
        library.RequestedMusicView is null ? library.OpenMusicGridCommand.ExecuteAsync(new MusicGridBrowseInput(CatalogCategory.Library, new(), DefaultSort)) : Task.CompletedTask,
        library.SavedPlaylists is null && library.LoadMusicPlaylistsCommand.CanExecute(null)
            ? library.LoadMusicPlaylistsCommand.ExecuteAsync(null) : Task.CompletedTask);

    /// <summary>Switches between the editable draft and the device list without replacing either owner.</summary>
    /// <remarks>2026-11-26: Project Android arrival into the existing Sync pane for FR-FILESYNC-001#ac-arrival.</remarks>
    private Control BuildListTabs(Grid playlist, SyncWorkspaceView? syncList, QueueView? queueList)
    {
        var playlistTab = ButtonFor("Playlist", "Library.List.Playlist", null);
        var tabs = new StackPanel
        {
            Orientation = Orientation.Horizontal,
        }.WithSpacing(gap: 8, margin: new Thickness(15, 10, 15, 0));
        var lists = new Grid();
        var choices = new Dictionary<Control, Button>();
        if (queueList is not null)
            Add(queueList, ButtonFor("Queue", "Library.List.Queue", null));
        Add(playlist, playlistTab);
        showPlaylist = () => Show(playlist);
        if (syncList is not null)
        {
            syncList.WithSpacing(margin: new Thickness(15));
            var syncTab = ButtonFor("Sync", "Library.List.Sync", null);
            syncTab.IsEnabled = syncList.HasMediaHost;
            if (!syncList.HasMediaHost)
            {
                ToolTip.SetTip(syncTab, "Sync requires a registered library host.");
                ToolTip.SetShowOnDisabled(syncTab, true);
            }
            Add(syncList, syncTab);
            syncTab.Click += async (_, _) => await syncList.OpenAsync();
        }
        var panel = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), Children = { tabs, lists } };
        Grid.SetRow(lists, 1);
        WorkspaceRoute? displayedRoute = null;
        var pinDraft = shell is not null && syncList is not null ? PrepareArrivalDraft(playlist) : null;
        if (shell is not null && syncList is not null)
        {
            AttachedToVisualTree += (_, _) =>
            {
                shell.PropertyChanged += ShellChanged;
                ProjectRoute();
            };
            DetachedFromVisualTree += (_, _) => shell.PropertyChanged -= ShellChanged;
        }
        Show(queueList is null ? playlist : queueList);
        return panel;

        void Add(Control content, Button tab)
        {
            choices.Add(content, tab);
            tabs.Children.Add(tab);
            lists.Children.Add(content);
            tab.Click += (_, _) => Show(content);
        }

        void Show(Control active)
        {
            foreach (var (content, tab) in choices)
            {
                content.IsVisible = content == active;
                tab.FontWeight = content == active ? FontWeight.SemiBold : FontWeight.Normal;
            }
        }

        void ShellChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(ShellViewModel.State))
                ProjectRoute();
        }

        void ProjectRoute()
        {
            var current = shell?.State?.Route;
            if (current == displayedRoute)
                return;
            displayedRoute = current;
            if (syncList is { HasMediaHost: true } && current is { Workspace: Workspace.Sync, PeerId: not null })
            {
                pinDraft?.Invoke();
                showLibrary?.Invoke();
                Show(syncList);
            }
        }
    }

    /// <summary>Keeps the same editor visible above an automatic Sync destination until save or dismissal.</summary>
    /// <remarks>2026-11-26: Preserve the window's draft above the new peer in STB21 for FR-FILESYNC-001#ac-arrival.</remarks>
    private Action PrepareArrivalDraft(Grid home)
    {
        var cancel = IconButton("Cancel", "SCR11.C02", "M 1,2 L 2,1 L 7,6 L 12,1 L 13,2 L 8,7 L 13,12 L 12,13 L 7,8 L 2,13 L 1,12 L 6,7 Z", null);
        var contents = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") }.WithSpacing(rowGap: 12);
        Place(contents, Heading("Playlist draft", 22), 0);
        Place(contents, cancel, 2);
        cancel.HorizontalAlignment = HorizontalAlignment.Right;
        var dialog = WorkspaceDialog.Frame(contents);
        dialog.IsVisible = false;
        AutomationProperties.SetAutomationId(dialog, "Library.Playlist.ArrivalDraft");
        arrivalDraftDialog = dialog;
        Cursor? wait = null;
        cancel.Click += (_, _) => Dismiss();
        dialog.KeyDown += (_, args) =>
        {
            if (args.Key != Key.Escape || draft.IsWriting)
                return;
            Dismiss();
            args.Handled = true;
        };
        AttachedToVisualTree += (_, _) => draft.PropertyChanged += DraftUpdated;
        DetachedFromVisualTree += (_, _) =>
        {
            draft.PropertyChanged -= DraftUpdated;
            SetWaiting(false);
        };
        return () =>
        {
            if (dialog.IsVisible || !playlistEditor.IsEffectivelyVisible || draft.Draft is not { } current ||
                draft.Saved is { } saved && saved.DraftId == current.DraftId && saved.DraftRevision == current.Revision && draft.Name == current.Name)
                return;
            home.Children.Remove(playlistEditor);
            Place(contents, playlistEditor, 1);
            dialog.IsVisible = true;
            SetWaiting(draft.IsWriting);
            if (!draft.IsWriting)
                playlistName.Focus();
        };

        void DraftUpdated(object? sender, PropertyChangedEventArgs args)
        {
            if (!dialog.IsVisible)
                return;
            if (args.PropertyName == nameof(PlaylistDraftViewModel.Saved) && draft.Saved is not null ||
                args.PropertyName == nameof(PlaylistDraftViewModel.StagedSave) && draft.StagedSave is not null)
                Dismiss();
            else if (args.PropertyName == nameof(PresentationViewModel.IsWriting))
                SetWaiting(draft.IsWriting);
        }

        void Dismiss()
        {
            if (!dialog.IsVisible)
                return;
            contents.Children.Remove(playlistEditor);
            Place(home, playlistEditor, 2);
            dialog.IsVisible = false;
            SetWaiting(false);
        }

        void SetWaiting(bool waiting)
        {
            contents.IsEnabled = !waiting;
            if (waiting)
            {
                wait ??= new Cursor(StandardCursorType.Wait);
                dialog.Cursor = wait;
            }
            else if (wait is { } cursor)
            {
                dialog.ClearValue(CursorProperty);
                cursor.Dispose();
                wait = null;
            }
        }
    }

    /// <summary>Routes the main workspaces and restores Library when leaving the Sync directory.</summary>
    /// <remarks>2026-11-26: Gate the host-backed Sync entry point for FR-FILESYNC-001#ac-mirror.</remarks>
    /// <remarks>2026-12-15: FR-MUSICGRID-001#ac-library-navigation-grouping opens grouped track rows on Artists and Albums. FR-LIBRARY-001#ac-browse retains separate entity list routes and their actions.</remarks>
    private Control Navigation(ShellViewModel? settingsNavigation, ShellViewModel? playbackNavigation,
        ShellViewModel? syncNavigation, bool hasSync, Control? settingsCategories, out Control catalogPane)
    {
        var destinations = new StackPanel().WithSpacing(gap: 3);
        var openLibrary = Primary(Workspace.Library, "Library", shell,
            "F0 M 1,1 H 5 V 15 H 1 Z M 6,1 H 10 V 15 H 6 Z M 11,2 L 14,1 L 17,14 L 14,15 Z");
        openLibrary.Click += (_, _) =>
        {
            if (shell?.State?.Route.Workspace is null or Workspace.Library)
                showLibrary?.Invoke();
        };
        destinations.Children.Add(openLibrary);
        if (playbackNavigation is not null)
            destinations.Children.Add(Primary(Workspace.NowPlaying, "Now Playing", playbackNavigation,
                "F0 M 8,0 A 8,8 0 1 1 8,16 A 8,8 0 1 1 8,0 Z M 6,4 V 12 L 12,8 Z"));
        if (syncNavigation is not null)
        {
            var sync = Primary(Workspace.Sync, "Sync", syncNavigation,
                "M 1,5 H 12 V 1 L 17,6 L 12,11 V 7 H 1 Z M 16,12 H 5 V 8 L 0,13 L 5,18 V 14 H 16 Z");
            sync.IsEnabled = hasSync;
            if (!hasSync)
            {
                ToolTip.SetTip(sync, "Sync requires a registered library host.");
                ToolTip.SetShowOnDisabled(sync, true);
            }
            destinations.Children.Add(sync);
        }

        var list = new StackPanel().WithSpacing(margin: new Thickness(0, 6, 0, 0), gap: 3);
        foreach (var item in new (string Name, string AutomationId, CatalogCategory Category, CatalogGrouping Grouping)[]
        {
            ("Overview", "Library.Library", CatalogCategory.Library, CatalogGrouping.None),
            ("Artists", "Library.Artists", CatalogCategory.Tracks, CatalogGrouping.Artist),
            ("Albums", "Library.Albums", CatalogCategory.Tracks, CatalogGrouping.Album),
            ("Tracks", "Library.Tracks", CatalogCategory.Tracks, CatalogGrouping.None),
            ("Search", "Library.Search", CatalogCategory.Search, CatalogGrouping.None),
            ("Playlists", "Library.Playlists", CatalogCategory.Playlists, CatalogGrouping.None),
            ("Artist list", "Library.ArtistList", CatalogCategory.Artists, CatalogGrouping.None),
            ("Album list", "Library.AlbumList", CatalogCategory.Albums, CatalogGrouping.None),
            ("Genres", "Library.Group.Genre", CatalogCategory.Tracks, CatalogGrouping.Genre),
            ("Years", "Library.Group.Year", CatalogCategory.Tracks, CatalogGrouping.Year)
        })
        {
            var grouped = item.Grouping != CatalogGrouping.None;
            var tracks = !grouped && item.Category == CatalogCategory.Tracks;
            ICommand command = grouped ? library.NavigateLibraryGroupCommand
                : tracks ? library.NavigateLibraryTracksCommand : library.OpenMusicGridCommand;
            var nav = WorkspaceChrome.NavigationItem(item.Name, item.AutomationId, command);
            if (grouped)
            {
                groupNavigation.Add(item.Grouping, nav);
                nav.CommandParameter = item.Grouping;
            }
            else
            {
                catalogNavigation.Add(item.Category, nav);
                if (!tracks)
                    nav.CommandParameter = new MusicGridBrowseInput(item.Category, new(), DefaultSort);
            }
            nav.Click += async (_, _) =>
            {
                await LeaveSyncDirectory();
                showLibrary?.Invoke();
            };
            list.Children.Add(nav);
        }
        if (mainQueue is not null)
        {
            var openQueue = WorkspaceChrome.NavigationItem("Queue", "Library.OpenQueue", null);
            queueNavigation = openQueue;
            openQueue.Click += async (_, _) =>
            {
                await LeaveSyncDirectory();
                showQueue?.Invoke();
            };
            list.Children.Add(openQueue);
        }
        if (guidedImport is not null)
        {
            list.Children.Add(guidedImport.OpenSourcesButton);
            list.Children.Add(guidedImport.OpenJobsButton);
        }
        if (nativeIntake is not null)
            list.Children.Add(nativeIntake.OpenSourcesButton);
        list.Children.Add(Heading("Saved playlists", 14));
        list.Children.Add(savedNamesPanel);
        list.Children.Add(savedControls);
        catalogPane = new ScrollViewer { Content = list, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
        var navigation = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") }
            .WithSpacing(margin: new Thickness(8, 8), rowGap: 4);
        AutomationProperties.SetAutomationId(navigation, "Workspace.Navigation");
        AutomationProperties.SetName(navigation, "Workspace navigation");
        Place(navigation, destinations, 0);
        Place(navigation, catalogPane, 1);
        if (settingsCategories is not null)
            Place(navigation, settingsCategories, 1);
        if (settingsNavigation is not null)
            Place(navigation, Primary(Workspace.Settings, "Settings", settingsNavigation,
                "M 1,3 H 5 V 1 H 7 V 3 H 16 V 5 H 7 V 7 H 5 V 5 H 1 Z M 1,11 H 10 V 9 H 12 V 11 H 16 V 13 H 12 V 15 H 10 V 13 H 1 Z"), 2);
        return navigation;

        Button Primary(Workspace route, string label, ShellViewModel? owner, string glyph)
        {
            var button = WorkspaceChrome.NavigationItem(label, $"Workspace.{route}", owner?.NavigateCommand, glyph);
            button.CommandParameter = new WorkspaceRoute(route);
            primaryNavigation.Add(route, button);
            return button;
        }

        Task LeaveSyncDirectory() => shell?.State?.Route is { Workspace: Workspace.Sync, PeerId: null } or { Workspace: Workspace.LibraryJobs }
            ? shell.NavigateCommand.ExecuteAsync(new WorkspaceRoute(Workspace.Library)) : Task.CompletedTask;
    }

    private void ProjectNavigation()
    {
        var route = shell?.State?.Route;
        var queueVisible = mainQueue?.IsVisible == true;
        var active = route?.Workspace switch
        {
            Workspace.Settings or Workspace.LibrarySettings or Workspace.Diagnostics or Workspace.Extensions or Workspace.Shortcuts => Workspace.Settings,
            Workspace.NowPlaying => Workspace.NowPlaying,
            Workspace.Sync when route is { PeerId: null } => Workspace.Sync,
            _ when queueVisible && primaryNavigation.ContainsKey(Workspace.NowPlaying) => Workspace.NowPlaying,
            _ => Workspace.Library
        };
        foreach (var (destination, button) in primaryNavigation)
            WorkspaceChrome.Select(button, destination == active);
        var category = library.RequestedMusicView?.Category ?? library.Page?.Category ?? CatalogCategory.Library;
        var grouping = library.RequestedMusicView?.Sort.Grouping ?? CatalogGrouping.None;
        foreach (var (destination, button) in catalogNavigation)
            WorkspaceChrome.Select(button, active == Workspace.Library && !queueVisible && destination == category && grouping == CatalogGrouping.None);
        foreach (var (group, button) in groupNavigation)
            WorkspaceChrome.Select(button, active == Workspace.Library && !queueVisible && group == grouping);
        if (queueNavigation is not null)
            WorkspaceChrome.Select(queueNavigation, queueVisible);
    }

    /// <summary>Shows actions for the current Details selection.</summary>
    /// <remarks>2026-11-26: Add the SCR39 action for FR-BEETS-001#ac-edit.</remarks>
    /// <remarks>2026-11-27: Show the existing artist and album commands on their respective pages for FR-LIBRARY-001#ac-browse.</remarks>
    /// <remarks>2026-11-27: Keep Group by accessible next to search for FR-LIBRARY-003#ac-music-grouping.</remarks>
    /// <remarks>2026-11-27: Expose the approved maintenance actions on selected tracks for FR-BEETS-001#ac-edit.</remarks>
    private Control Toolbar()
    {
        AutomationProperties.SetAutomationId(search, "Library.SearchText");
        AutomationProperties.SetName(search, "Search the library");
        var searchButton = IconButton("Search", "Library.SubmitSearch", "F0 M 10,5 A 5,5 0 1 1 0,5 A 5,5 0 1 1 10,5 Z M 8,5 A 3,3 0 1 1 2,5 A 3,3 0 1 1 8,5 Z M 8,9 L 9,8 L 13,12 L 12,13 Z", library.SearchMusicCommand);
        search.TextChanged += (_, _) => searchButton.CommandParameter = search.Text;
        search.KeyDown += (_, args) =>
        {
            if (args.Key == Key.Enter)
            {
                library.SearchMusicCommand.Execute(search.Text);
                args.Handled = true;
            }
        };
        var toolbar = new WrapPanel
        {
            Orientation = Orientation.Horizontal, Children = { search, searchButton, openArtist, openAlbum, play, enqueue }
        }.WithSpacing(itemGap: 8, lineGap: 8);
        if (trackDetailsButton is not null)
            toolbar.Children.Add(trackDetailsButton);
        if (loadSavedIntoQueue is not null)
            toolbar.Children.Add(loadSavedIntoQueue);
        if (requestAudio is not null)
            toolbar.Children.Add(requestAudio);
        if (tags is not null)
            legacyLibraryActions.Children.Add(tags.OpenButton);
        if (media is not null)
        {
            var addMusic = IconButton("Add music", "Library.MediaJobs", "M 7,1 H 9 V 7 H 15 V 9 H 9 V 15 H 7 V 9 H 1 V 7 H 7 Z", null);
            addMusic.Click += (_, _) => media.Open();
            toolbar.Children.Add(addMusic);
        }
        if (maintenance is not null)
        {
            legacyLibraryActions.Children.Add(maintenance.Organize);
            legacyLibraryActions.Children.Add(maintenance.Remove);
        }
        if (legacyLibraryActions.Children.Count > 0)
            toolbar.Children.Add(legacyLibraryActions);
        if (nativeQuery is not null)
            toolbar.Children.Add(nativeQuery.Toolbar);
        if (nativeMaintenance is not null)
            toolbar.Children.Add(nativeMaintenance.Toolbar);
        return batchControls is null ? toolbar : new StackPanel { Children = { toolbar, batchControls.Toolbar } }.WithSpacing(gap: 8);
    }

    /// <summary>Routes only local file drops and the current native-owner actions through the existing Library surface.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag keeps external files scoped to the selected catalog without treating music-row drags as file input.</remarks>
    private void BindNativeLibraryOwner(NativeLibraryViewModel model, Control fileTarget)
    {
        AttachedToVisualTree += (_, _) =>
        {
            model.PropertyChanged += Refresh;
            Refresh(null, new(nameof(NativeLibraryViewModel.Catalog)));
        };
        DetachedFromVisualTree += (_, _) => model.PropertyChanged -= Refresh;
        if (nativeIntake is null)
            return;
        DragDrop.SetAllowDrop(fileTarget, true);
        fileTarget.AddHandler(DragDrop.DragOverEvent, (_, args) =>
        {
            if (!args.DataTransfer.Formats.Contains(DataFormat.File))
                return;
            args.DragEffects = model.Catalog is not null ? DragDropEffects.Copy : DragDropEffects.None;
            args.Handled = true;
        });
        fileTarget.AddHandler(DragDrop.DropEvent, async (_, args) =>
        {
            if (model.Catalog is null || !args.DataTransfer.Formats.Contains(DataFormat.File))
                return;
            var paths = args.DataTransfer.TryGetFiles()?.Select(file => file.TryGetLocalPath()).OfType<string>().ToImmutableArray() ?? [];
            if (paths.IsEmpty)
                return;
            args.Handled = true;
            args.DragEffects = DragDropEffects.Copy;
            if (media is not null)
                await media.RunActionAsync(() => nativeIntake.DropAsync(paths));
            else
                await nativeIntake.DropAsync(paths);
        });

        void Refresh(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName != nameof(NativeLibraryViewModel.Catalog))
                return;
            var native = model.Catalog is not null;
            nativeIntake?.SetAvailable(native);
            if (guidedImport is not null)
                guidedImport.OpenSourcesButton.IsVisible = !native;
            legacyLibraryActions.IsVisible = !native;
        }
    }

    /// <summary>Shows the editable playlist order and its approved save entry point.</summary>
    /// <remarks>2026-11-27: Continue to SCR04 only after an unsuccessful save for FR-DISPATCH-001#ac-update.</remarks>
    private Grid BuildPlaylistEditor()
    {
        var save = IconButton("Save playlist", "SCR11.C01", SaveGlyph, playlistSaveError is null ? draft.SaveCommand : null);
        playlistSaveError?.BindSave(save);
        var editor = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto,Auto") }.WithSpacing(rowGap: 10);
        Place(editor, playlistName, 0);
        Place(editor, Heading("Playlist order", 16), 1);
        Place(editor, draftRows, 2);
        Place(editor, draftStatus, 3);
        Place(editor, new StackPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Children = { add, save }
        }.WithSpacing(gap: 10), 4);
        return editor;
    }

    /// <summary>Projects catalog rows and preserves selection where the same tracks remain visible.</summary>
    /// <remarks>2026-11-27: Share the independent online/cache caption for FR-LIBRARY-001#ac-offline.</remarks>
    /// <remarks>2026-11-27: Render group headings from the accepted filtered page for FR-LIBRARY-003#ac-music-grouping.</remarks>
    /// <remarks>2026-12-15: FR-MUSICGRID-001#ac-library-navigation-grouping displays the requested Artists or Albums heading with the shared track columns.</remarks>
    /// <remarks>2026-12-15: FR-MUSICGRID-001#ac-shared-control restores selected occurrences when the same filtered catalog finishes regrouping.</remarks>
    private void PresentCatalog()
    {
        var page = library.Page;
        var category = library.RequestedMusicView?.Category ?? page?.Category ?? CatalogCategory.Library;
        ProjectNavigation();
        if (displayedCategory != category)
        {
            SetColumns(category);
            PresentCatalogActions(category);
            displayedCategory = category;
        }
        foreach (var (column, (title, key)) in detailColumns)
            column.Header = page?.Sort is { } sort && sort.Key == key
                ? title + (sort.Descending ? " ↓" : " ↑") : title;
        heading.Text = (library.RequestedMusicView?.Filter ?? page?.Filter)?.PlaylistId is { } playlistId
            ? visibleSaved.FirstOrDefault(item => item.Version.PlaylistId == playlistId)?.Name ?? "Playlist"
            : MusicGridBrowseInput.DestinationName(category, library.RequestedMusicView?.Sort.Grouping ?? CatalogGrouping.None);
        PresentCatalogStatus();
        var selection = visualSelection;
        ImmutableArray<MusicGridRowKey> restore = [];
        replacingRows = true;
        try
        {
            var rows = page is null ? [] : page.Rows.Select(row => new LibraryDetail(row)).ToArray();
            if (category is not (CatalogCategory.Playlists or CatalogCategory.Artists or CatalogCategory.Albums))
                foreach (var row in rows)
                    tracks[row.Catalog.Id] = row.Catalog;
            if (library.MusicResult is { } virtualResult && library.MusicRange is { } range)
            {
                if (library.HasActionableMusicResult && pendingGroupingSelection is { } pending)
                {
                    pendingGroupingSelection = null;
                    if (pending.Scope == library.Scope && pending.Category == virtualResult.Category &&
                        pending.Filter == virtualResult.Filter && virtualResult.NativeQuery is null)
                        restore = pending.Keys;
                }
                if (restore.IsDefaultOrEmpty && !selectedWholeGroup && displayedResult is { } previous && previous.ResultId != virtualResult.ResultId &&
                    previous.Category == virtualResult.Category && previous.Filter == virtualResult.Filter)
                    restore = SelectedGridRowKeys();
                if (displayedResult?.ResultId != virtualResult.ResultId)
                    selectedWholeGroup = false;
                displayedResult = virtualResult;
                details.ShowVirtual(virtualResult, range, static (index, _) => new(index), UpdateGridRow, library.ReadMusicRangeAsync, library.MusicGridLogger);
                if (!restore.IsDefaultOrEmpty)
                {
                    var matches = restore.ToHashSet();
                    var initial = range.Rows.Where(row => matches.Contains(row.Key)).ToImmutableArray();
                    if (initial.Length == restore.Length)
                    {
                        details.UpdateLayout();
                        details.SelectResolvedRows(new(virtualResult.ResultId, initial));
                        restore = [];
                    }
                }
            }
            else
            {
                displayedResult = null;
                details.ClearVirtual();
                details.ItemsSource = rows;
                var selected = rows.Where(row => selection.Contains(row.SelectionId)).ToArray();
                details.SelectedItem = selected.FirstOrDefault();
                foreach (var row in selected)
                    if (!details.SelectedItems.Contains(row))
                        details.SelectedItems.Add(row);
            }
        }
        finally { replacingRows = false; }
        UpdateSelection();
        if (!restore.IsDefaultOrEmpty && details.ResultId is { } resultId)
            _ = RestoreGridSelectionAsync(resultId, restore);
        playbackBar?.RefreshMetadata();
        presentations?.RefreshMetadata();
        nowPlaying?.RefreshMetadata();
        compactQueue?.RefreshMetadata();
        mainQueue?.RefreshMetadata();
        nowPlayingQueue?.RefreshMetadata();
        visualizerQueue?.RefreshMetadata();
        batchControls?.RefreshMetadata();
        PresentDraft();
    }

    /// <summary>Remembers occurrence selection before an uncached grouping replaces the visible rows.</summary>
    /// <remarks>2026-12-15: TEST-MUSICGRID-001 keeps occurrence identity while FR-DESKTOPNAV-001#ac-latest-navigation fences other results and actions.</remarks>
    private void RememberGroupingSelection()
    {
        var requested = library.RequestedMusicView;
        if (requested is null || pendingGroupingSelection is { } pending &&
            (pending.Scope != library.Scope || pending.Category != requested.Category || pending.Filter != requested.Filter))
            pendingGroupingSelection = null;
        if (requested is null || pendingGroupingSelection is not null || selectedWholeGroup ||
            displayedResult is not { NativeQuery: null } previous || previous.Category != requested.Category ||
            previous.Filter != requested.Filter || previous.Sort.Grouping == requested.Sort.Grouping)
            return;

        var keys = SelectedGridRowKeys();
        if (!keys.IsDefaultOrEmpty)
            pendingGroupingSelection = (library.Scope, previous.Category, previous.Filter, keys);
    }

    private ImmutableArray<MusicGridRowKey> SelectedGridRowKeys() =>
        [.. details.OrderedSelection().Where(row => row.IsLoaded)
            .Select(row => new MusicGridRowKey(row.Catalog.Id, row.Catalog.PlaylistEntryId))];

    /// <summary>Resolves the current selected recordings and their revisions for catalog-only retagging.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag sends only exact selected recording rows to the guided intake owner.</remarks>
    private async Task<ImmutableArray<NativeImportRetagTarget>> ResolveNativeRetagTracksAsync()
    {
        if (library.MusicResult is not { Category: CatalogCategory.Library or CatalogCategory.Tracks or CatalogCategory.Search } result ||
            !IsCurrentMusicResult(result.ResultId))
            return [];
        var selected = details.OrderedSelection();
        if (selected.Length == 0 ||
            await ResolveSelectedRowsAsync(result.ResultId, selected, CancellationToken.None) is not { Rows.IsDefaultOrEmpty: false } resolved ||
            !IsCurrentMusicResult(result.ResultId) ||
            resolved.Rows.Any(row => row.Record.NativeEntityRevision is null or <= 0 || row.Record.TrackIds.Length != 1 ||
                row.Record.TrackIds[0] != row.Key.CatalogId))
            return [];
        return [.. resolved.Rows.DistinctBy(row => row.Key.CatalogId)
            .Select(row => new NativeImportRetagTarget(row.Key.CatalogId, row.Record.NativeEntityRevision.GetValueOrDefault()))];
    }

    /// <remarks>2026-12-15: FR-MUSICGRID-001#ac-shared-control honors explicit selection changes and FR-DESKTOPNAV-001#ac-latest-navigation fences superseded results.</remarks>
    private async Task RestoreGridSelectionAsync(Guid resultId, ImmutableArray<MusicGridRowKey> keys)
    {
        CancelSelectionRestore();
        using var restore = new CancellationTokenSource();
        selectionRestore = restore;
        try
        {
            if (await library.ResolveMusicSelectionAsync(new(resultId, keys, []), restore.Token, preserveFailure: true)
                is not { } selection || restore.IsCancellationRequested || !IsCurrentMusicResult(resultId) || details.SelectedItems.Count > 0)
                return;
            PresentResolvedGridSelection(selection);
        }
        finally
        {
            if (selectionRestore == restore)
                selectionRestore = null;
        }
    }

    private void CancelSelectionRestore()
    {
        var restore = selectionRestore;
        selectionRestore = null;
        restore?.Cancel();
    }

    /// <summary>Sorts the current grid through its Toolkit command and starts a new column in ascending order.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query preserves stock order before the first explicit native column sort.</remarks>
    private Task SortLibraryColumnAsync(DataGridColumn clicked)
    {
        if (library.Page is not { } page || !detailColumns.TryGetValue(clicked, out var column))
            return Task.CompletedTask;
        var previous = library.MusicResult?.NativeQuery is { } native ? native.DisplaySort : page.Sort;
        var sort = page.Sort with
        {
            Key = column.Sort,
            Descending = previous is { Descending: false } && previous.Key == column.Sort,
            PreservePlaylistOccurrences = page is { Category: CatalogCategory.Tracks, Filter.PlaylistId: not null }
        };
        return library.SortMusicGridCommand.ExecuteAsync(sort);
    }

    /// <summary>Highlights the exact resolved rows on the current shared music grid.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-bulk-review presents the approved all-filtered selection on the same continuous music grid.</remarks>
    private void PresentResolvedGridSelection(MusicGridSelection selection)
    {
        if (!IsCurrentMusicResult(selection.ResultId))
            return;
        replacingRows = true;
        try { details.SelectResolvedRows(selection); }
        finally { replacingRows = false; }
        UpdateSelection();
    }

    private void UpdateGridRow(LibraryDetail item, MusicGridRow row)
    {
        item.Apply(row.Record);
        if (item.Offset >= 0 && library.MusicResult?.Category is CatalogCategory.Library or CatalogCategory.Tracks or CatalogCategory.Search)
            tracks[row.Key.CatalogId] = row.Record;
    }

    /// <summary>Displays the approved default track columns and the grouping-specific columns.</summary>
    /// <remarks>2026-11-27: Keep Album artist readable with the compact queue open for FR-LIBRARY-001#ac-browse.</remarks>
    /// <remarks>2026-11-27: Reserve room for the track number, length and contributing artist headings for FR-LIBRARY-001#ac-browse.</remarks>
    /// <remarks>2026-11-27: Measure every header's minimum from its effective typography and padding for FR-LIBRARY-001#ac-browse.</remarks>
    private void SetColumns(CatalogCategory category)
    {
        details.ClearColumns();
        detailColumns.Clear();
        if (category == CatalogCategory.Artists)
            AddColumn("Artist", nameof(LibraryDetail.Title), row => row.Title, CatalogSortKey.Title, 270, isFixed: true);
        else if (category == CatalogCategory.Albums)
        {
            AddColumn("Album", nameof(LibraryDetail.Title), row => row.Title, CatalogSortKey.Title, 260, isFixed: true);
            AddColumn("Album artist", nameof(LibraryDetail.Artist), row => row.Artist, CatalogSortKey.Artist, 1, textEms: 10.25);
        }
        else if (category == CatalogCategory.Playlists)
            AddColumn("Playlist", nameof(LibraryDetail.Title), row => row.Title, CatalogSortKey.Title, 270, isFixed: true);
        else
        {
            AddColumn("#", nameof(LibraryDetail.Number), row => row.Number, CatalogSortKey.TrackNumber, 50, isFixed: true);
            AddColumn("Title", nameof(LibraryDetail.Title), row => row.Title, CatalogSortKey.Title, 2, textEms: 9.5);
            AddColumn("Length", nameof(LibraryDetail.Length), row => row.Length, CatalogSortKey.Duration, 82, isFixed: true);
            AddRatingColumn();
            AddColumn("Contributing artist", nameof(LibraryDetail.Artist), row => row.Artist, CatalogSortKey.Artist, 1.4, textEms: 11.25);
            AddColumn("Album", nameof(LibraryDetail.Album), row => row.Album, CatalogSortKey.Album, 1.2, textEms: 5.5);
            AddColumn("Genre", nameof(LibraryDetail.Genre), row => row.Genre, CatalogSortKey.Genre, 1, textEms: 5.75);
        }
    }

    /// <summary>Sends the selected playable or editable records in their current grid order.</summary>
    /// <remarks>2026-11-26: Bind tag editing to a single track, including a saved playlist occurrence, for FR-BEETS-001#ac-edit.</remarks>
    /// <remarks>2026-11-27: Pass the ordered selected track rows to the STB18 review for FR-BEETS-001#ac-edit.</remarks>
    private void UpdateSelection()
    {
        var ordered = details.OrderedSelection();
        if (ordered.Any(row => !row.IsLoaded) || library.RequestedMusicView is not null && !library.HasActionableMusicResult)
            ordered = [];
        visualSelection = ordered.Select(row => row.SelectionId).ToHashSet();
        library.SelectedIds = [.. ordered.Select(row => row.Catalog.Id)];
        ImmutableArray<Guid> tracks = [.. ordered.SelectMany(row => row.Catalog.TrackIds)];
        play.CommandParameter = add.CommandParameter = tracks;
        var albums = library.Page?.Category == CatalogCategory.Albums;
        if (albums && ordered is [{ Catalog.NativeEntityRevision: not null } selectedAlbum])
            BindQueueAction(library.QueueNativeAlbumCommand, selectedAlbum.Catalog.Id);
        else
            BindQueueAction(albums ? library.QueueAlbumCommand : library.AddToQueueCommand, tracks);
        if (trackDetailsButton is not null)
            trackDetailsButton.IsEnabled = SelectedTrackForDetails().HasValue;
        var group = ordered.Length == 1 ? ordered[0].Catalog.Id : Guid.Empty;
        openArtist.CommandParameter = openAlbum.CommandParameter = group;
        openArtist.IsEnabled = openAlbum.IsEnabled = group != Guid.Empty;
        tags?.SetSelection(ordered.Length == 1 && tracks.Length == 1 &&
            library.Page?.Category is CatalogCategory.Library or CatalogCategory.Tracks or CatalogCategory.Search ? tracks[0] : null);
        maintenance?.SetSelection(library.Page, ordered.Select(row => row.Catalog));
        ProjectMissingAudioAction();

        void BindQueueAction(System.Windows.Input.ICommand command, object parameter)
        {
            if (enqueue.Command != command)
                enqueue.Command = null;
            enqueue.CommandParameter = parameter;
            enqueue.Command = command;
        }
    }

    /// <summary>Uses the exact selected Details track and its latest local availability for the audio review action.</summary>
    /// <remarks>2026-11-30: Exclude primary-library and available tracks for FR-PEERSYNC-001#ac-missing-audio.</remarks>
    private CatalogRow? SelectedMissingAudio()
    {
        if (directSync is null || details.SelectedItems.Count != 1 || details.SelectedItem is not LibraryDetail item ||
            library.RequestedMusicView is not null && !library.HasActionableMusicResult ||
            library.Page?.Category is not (CatalogCategory.Library or CatalogCategory.Tracks or CatalogCategory.Search) || item.Catalog.TrackIds.Length != 1)
            return null;
        var id = item.Catalog.TrackIds[0];
        var row = item.Catalog with { Id = id, Availability = library.Availability?.Tracks.GetValueOrDefault(id) ?? item.Catalog.Availability };
        return directSync.CanReviewMissingAudio(row) ? row : null;
    }

    private void ProjectMissingAudioAction()
    {
        if (requestAudio is not null)
            requestAudio.IsEnabled = requestAudio.IsVisible = SelectedMissingAudio() is not null;
    }

    /// <summary>Returns only the selected native Item, preserving the track's exact grid identity.</summary>
    private Guid? SelectedTrackForDetails() => details.SelectedItems.Count == 1 &&
        details.SelectedItem is LibraryDetail { Catalog.NativeEntityRevision: > 0 } row &&
        row.Catalog.TrackIds is { Length: 1 } ? row.Catalog.TrackIds[0] : null;

    private async void SelectionChanged(object? sender, SelectionChangedEventArgs args)
    {
        if (replacingRows)
            return;
        // The empty projection can raise SelectionChanged after its rows have been replaced.
        if (displayedResult is not null)
        {
            pendingGroupingSelection = null;
            CancelSelectionRestore();
        }
        selectedWholeGroup = false;
        var ordered = details.OrderedSelection();
        UpdateSelection();
        if (details.ResultId is { } result && ordered.Any(row => !row.IsLoaded) &&
            await ResolveSelectedRowsAsync(result, ordered, CancellationToken.None) is not null &&
            IsCurrentMusicResult(result) && ordered.SequenceEqual(details.OrderedSelection()))
            UpdateSelection();
    }

    private Task OpenSelectionAsync(LibraryDetail row)
    {
        if (!row.IsLoaded || library.RequestedMusicView is not null && !library.HasActionableMusicResult)
            return Task.CompletedTask;
        return library.Page?.Category switch
        {
            CatalogCategory.Artists => library.OpenMusicArtistCommand.ExecuteAsync(row.Catalog.Id),
            CatalogCategory.Albums => library.OpenMusicAlbumCommand.ExecuteAsync(row.Catalog.Id),
            CatalogCategory.Library or CatalogCategory.Tracks or CatalogCategory.Search =>
                library.PlayMusicOccurrenceCommand.ExecuteAsync(new(row.Catalog.Id, row.Catalog.PlaylistEntryId)),
            _ => library.PlaySelectionCommand.ExecuteAsync(row.Catalog.TrackIds)
        };
    }

    /// <summary>Keeps the saved playlist version and editable ordering visible in the Library.</summary>
    private void PresentDraft()
    {
        var current = draft.Draft;
        playlistEditor.IsVisible = current is not null;
        if (current is not null)
        {
            projectingName = true;
            try
            {
                if (playlistName.Text != draft.Name)
                    playlistName.Text = draft.Name;
            }
            finally { projectingName = false; }
            var ownedRows = current.Entries.Select(entry =>
            {
                var metadata = tracks.GetValueOrDefault(entry.TrackId);
                return new PlaylistLine(entry, metadata?.Title ?? "Track unavailable", metadata);
            }).ToArray();
            if (displayedDraftId != current.DraftId || playlistLinesView is null)
            {
                displayedDraftId = current.DraftId;
                playlistLines.Clear();
                playlistLines.AddRange(ownedRows);
                playlistLinesView = new(playlistLines);
            }
            else if (!playlistLines.SequenceEqual(ownedRows))
            {
                var selected = draftRows.SelectedItems.OfType<PlaylistLine>().Select(row => row.Entry.EntryId).ToHashSet();
                draftRows.RefreshOwnedRows(() =>
                {
                    playlistLines.Clear();
                    playlistLines.AddRange(ownedRows);
                    playlistLinesView.Refresh();
                    foreach (var row in playlistLinesView.OfType<PlaylistLine>().Where(row => selected.Contains(row.Entry.EntryId)))
                    {
                        if (!draftRows.SelectedItems.Contains(row))
                            draftRows.SelectedItems.Add(row);
                    }
                }, retainViewport: true);
            }
            draftRows.ShowOwnedRows(playlistLinesView, current.DraftId, current.Revision, CatalogGrouping.None,
                row => new(new(row.Entry.TrackId, row.Entry.EntryId), row.Metadata ?? new CatalogRow(row.Entry.TrackId, row.Title, [row.Entry.TrackId])));
            if (draft.Saved is { } saved && current.BasePlaylist?.PlaylistId == saved.PlaylistId)
                savedReceipts[saved.PlaylistId] = (new(saved.PlaylistId, saved.Revision), current.Name, saved.FeedRevision);
        }
        else
        {
            draftRows.ClearOwnedRows();
            draftRows.ItemsSource = null;
            displayedDraftId = null;
            playlistLinesView = null;
            playlistLines.Clear();
        }
        PresentSavedPlaylists();
    }

    /// <summary>Projects draggable saved identities from the catalog and recent accepted saves.</summary>
    /// <remarks>2026-11-26: Carry exact saved IDs and revisions into STB10 for FR-FILESYNC-001#ac-playlist-drop.</remarks>
    /// <remarks>2026-11-27: Keep new saves visible until the catalog contains their revision for FR-LIBRARY-001#ac-browse and FR-PLAYER-001#ac-queue-autosave.</remarks>
    private void PresentSavedPlaylists()
    {
        var rows = library.SavedPlaylists?.Rows ?? [];
        if (library.Page is { Category: CatalogCategory.Playlists } catalog)
            rows = rows.AddRange(catalog.Rows);
        var known = rows.Where(row => row.SavedPlaylist is not null)
            .Select(row => new SavedMenuItem(row.SavedPlaylist!, row.Title, IsReady: true));
        var cachedRevision = Math.Max(library.SavedPlaylists?.Revision ?? 0, library.Page?.Revision ?? 0);
        var recent = savedReceipts.Values.Select(receipt => new SavedMenuItem(receipt.Version, receipt.Name,
            receipt.FeedRevision is { } required && cachedRevision >= required));
        var menu = known.Concat(recent).GroupBy(item => item.Version.PlaylistId)
            .Select(group => group.MaxBy(item => item.Version.Revision)!)
            .OrderBy(item => item.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(item => item.Version.PlaylistId).ToArray();
        if (!visibleSaved.SequenceEqual(menu))
        {
            visibleSaved = menu;
            savedNamesPanel.Children.Clear();
            foreach (var item in menu)
            {
                var button = new SavedPlaylistButton(item.Version, item.Name)
                {
                    IsEnabled = item.IsReady,
                    Command = library.OpenMusicGridCommand,
                    CommandParameter = new MusicGridBrowseInput(CatalogCategory.Tracks, new(PlaylistId: item.Version.PlaylistId), new(CatalogSortKey.PlaylistOrder))
                };
                button.Click += (_, _) => showLibrary?.Invoke();
                if (item.IsReady)
                {
                    button.ContextMenu = new ContextMenu
                    {
                        Items =
                        {
                            new MenuItem { Header = "Edit playlist", Command = draft.EditSavedPlaylistCommand, CommandParameter = item.Version }
                        }
                    };
                }
                else
                {
                    ToolTip.SetTip(button, "Available after the catalog syncs.");
                    ToolTip.SetShowOnDisabled(button, true);
                }
                savedNamesPanel.Children.Add(button);
            }
        }
        if (loadSavedIntoQueue is not null)
        {
            var version = visibleSaved.FirstOrDefault(item => item.IsReady && item.Version.PlaylistId == library.Page?.Filter.PlaylistId)?.Version;
            loadSavedIntoQueue.CommandParameter = version;
            loadSavedIntoQueue.IsVisible = version is not null;
        }
        savedControls.Children.Clear();
        PresentDraftStatus();
    }

    /// <summary>Shows the current catalog status without touching grid items or selection.</summary>
    /// <remarks>2026-11-27: Present a host outage and reconnection in place for FR-LIBRARY-001#ac-offline.</remarks>
    private void PresentCatalogStatus()
    {
        catalogStatus.Text = library.StaleRatingTrack is not null ? TrackRatingRecovery.Message
            : library.Failure is { } failure ? FailureText(failure)
            : library.Page is null ? "Loading the library…" : library.IsCatalogOffline ? "Cached catalog" : "Music library";
        TrackRatingRecovery.ProjectReload(ratingReload, library.StaleRatingTrack);
        retryCatalog.IsVisible = library.StaleRatingTrack is null && library.Failure?.CanRetry == true;
    }

    /// <summary>Responds only in the affected part of the Library when a projection changes.</summary>
    /// <remarks>2026-11-27: Keep existing rows and selection on background connectivity changes for FR-LIBRARY-001#ac-offline.</remarks>
    private void LibraryChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(PresentationViewModel.Scope))
        {
            tracks.Clear();
            pendingGroupingSelection = null;
            CancelSelectionRestore();
        }
        if (args.PropertyName == nameof(LibraryViewModel.RequestedMusicView))
        {
            CancelSelectionRestore();
            RememberGroupingSelection();
        }
        if (args.PropertyName is nameof(LibraryViewModel.Page) or nameof(LibraryViewModel.RequestedMusicView))
            PresentCatalog();
        if (args.PropertyName is nameof(LibraryViewModel.IsCatalogOffline) or nameof(PresentationViewModel.Failure))
            PresentCatalogStatus();
        if (args.PropertyName == nameof(LibraryViewModel.SavedPlaylists))
            PresentSavedPlaylists();
        if (args.PropertyName == nameof(LibraryViewModel.Availability))
            ProjectMissingAudioAction();
        if (args.PropertyName == nameof(LibraryViewModel.HasActionableMusicResult))
            UpdateSelection();
    }

    private void DraftChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(PlaylistDraftViewModel.Name) || playlistName.Text != draft.Name)
            PresentDraft();
    }

    /// <summary>Shows the requested save is pending until its result is projected.</summary>
    /// <remarks>2026-11-27: Keep the approved STB02 submitting state visible for FR-DISPATCH-001#ac-update.</remarks>
    private void DraftSaveChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(draft.SaveCommand.IsRunning))
            PresentDraftStatus();
    }

    /// <summary>Projects the current save status without rebuilding the inline editor.</summary>
    /// <remarks>2026-11-27: Explain a blank playlist name in the retained draft for FR-DISPATCH-001#ac-update.</remarks>
    /// <remarks>2026-11-27: Explain the saved playlist's temporary unavailability for FR-PLAYER-001#ac-queue-autosave.</remarks>
    private void PresentDraftStatus() => draftStatus.Text = (draft.SaveCommand.IsRunning, draft.Failure, draft.StagedSave, draft.Saved) switch
    {
        (true, _, _, _) => "Saving playlist",
        (_, { } failed, _, _) => PlaylistSaveError.Message(failed),
        (_, _, not null, _) => "Staged for batch review",
        (_, _, _, { } saved) when visibleSaved.Any(item => item.Version.PlaylistId == saved.PlaylistId && !item.IsReady) =>
            "Playlist saved. Waiting for catalog sync.",
        (_, _, _, not null) => "Playlist saved",
        _ => string.Empty
    };

    private static string FailureText(PresentationFailure failure) => failure.Issues.Count > 0
        ? string.Join(Environment.NewLine, failure.Issues.Select(issue => issue.Code))
        : failure.Code ?? "The action could not finish.";

    private static TextBlock Heading(string text, int size) => new()
    {
        Text = text, FontSize = size, FontWeight = FontWeight.SemiBold
    };

    private static Button ButtonFor(string label, string id, ICommand? command)
    {
        var button = new Button { Content = label, Command = command };
        AutomationProperties.SetAutomationId(button, id);
        return button;
    }

    internal static Button IconButton(string name, string id, string geometry, ICommand? command)
    {
        var button = ButtonFor(name, id, command);
        button.Content = new PathIcon { Data = Geometry.Parse(geometry), Width = 14, Height = 14 };
        AutomationProperties.SetName(button, name);
        ToolTip.SetTip(button, name);
        return button;
    }

    private static void Place(Grid panel, Control control, int row, int column = 0)
    {
        Grid.SetRow(control, row);
        Grid.SetColumn(control, column);
        panel.Children.Add(control);
    }

    /// <summary>Formats song metadata for the common track grid.</summary>
    internal sealed class LibraryDetail : ObservableObject
    {
        public LibraryDetail(CatalogRow catalog) => Catalog = catalog;
        internal LibraryDetail(int offset) : this(new CatalogRow(Guid.Empty, string.Empty, [])) => Offset = offset;
        public CatalogRow Catalog { get; private set; }
        internal int Offset { get; } = -1;
        internal bool IsLoaded => Catalog.Id != Guid.Empty;
        public string Number => Catalog.TrackNumber?.ToString(CultureInfo.CurrentCulture) ?? string.Empty;
        public string Title => Catalog.Title;
        public string Length => Catalog.Duration is { } length ? $"{(int)length.TotalMinutes}:{length.Seconds:00}" : string.Empty;
        public string Artist => Catalog.Artist ?? string.Empty;
        public string Album => Catalog.Album ?? string.Empty;
        public string Genre => Catalog.Genre ?? string.Empty;
        internal Guid SelectionId => Catalog.PlaylistEntryId ?? Catalog.Id;

        internal void Apply(CatalogRow row)
        {
            Catalog = row;
            OnPropertyChanged(string.Empty);
        }
    }

    /// <summary>Keeps the distinct playlist occurrence attached to its displayed track title.</summary>
    internal sealed record PlaylistLine(PlaylistEntry Entry, string Title, CatalogRow? Metadata = null)
    {
        public override string ToString() => Title;
    }

    internal static bool IsRatingInput(Visual source) => source.FindAncestorOfType<MusicRatingCell>(includeSelf: true) is not null;

    /// <summary>Identifies a visible playlist and whether its revision is available to use.</summary>
    /// <remarks>2026-11-27: Track the cached readiness of FR-LIBRARY-001#ac-browse actions.</remarks>
    private sealed record SavedMenuItem(PlaylistVersion Version, string Name, bool IsReady);
}
