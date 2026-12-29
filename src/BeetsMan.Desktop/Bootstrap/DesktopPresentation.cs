using System.ComponentModel;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Extensions;
using BeetsMan.Desktop.Application.MediaJobs;
using BeetsMan.Desktop.Application.NativeManagement;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Presentation;

namespace BeetsMan.Desktop.Bootstrap;

/// <summary>Provides the active workspace's shell and Sync ViewModels and owns their live arrival subscription.</summary>
/// <remarks>2026-11-25: Start and stop one authenticated Android feed with the projection lifetime for FR-FILESYNC-001#ac-arrival.</remarks>
/// <remarks>2026-11-25: Share the authorized playback clock and automatic fade results for FR-PLAYER-001#ac-fade.</remarks>
/// <remarks>2026-11-25: Activate the profile and strategy ViewModel for FR-CLI-001#ac-profiles and ac-switch.</remarks>
/// <remarks>2026-11-25: Compose the diagnostics ViewModel and log-folder handoff for FR-CONFIG-001#ac-logs.</remarks>
/// <remarks>2026-11-25: Compose the host library setup and maintenance ViewModel for FR-BEETS-001#ac-open.</remarks>
/// <remarks>2026-11-25: Share the host configuration owner with Settings for FR-BEETS-001#ac-open.</remarks>
/// <remarks>2026-11-25: Compose the Library, shared queue, playlist editor and local batch lifecycle for FR-LIBRARY-001#ac-browse, FR-PLAYER-001#ac-queue-autosave and FR-LIBRARY-002#ac-batch-review.</remarks>
/// <remarks>2026-11-25: Compose the selected Android plan and export review for FR-FILESYNC-001#ac-arrival, ac-layouts and ac-playlist-drop.</remarks>
/// <remarks>2026-11-25: Follow a published transfer until completion or workspace shutdown for FR-FILESYNC-001#ac-safety.</remarks>
/// <remarks>2026-11-25: Subscribe to live Sync and engine outcomes for FR-SETTINGS-001#ac-precedence and ac-availability.</remarks>
/// <remarks>2026-12-13: Compose one desktop-local media workflow owner for FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc and ac-convert-extract.</remarks>
public sealed class DesktopPresentation
{
    private readonly AndroidArrivalMonitor? arrivals;
    private readonly CancellationTokenSource stop = new();
    private readonly PlaybackSessionHandlers? playbackSession;
    private readonly PresentationViewModel[] viewModels;
    private readonly Guid library;
    private readonly Func<Guid?>? nativeSourceCatalog;
    private QueueSnapshot? projectedQueue;
    private Task? polling;
    private Task? transferPolling;
    private Task? alertDelivery;
    private Task libraryCatalogProjection = Task.CompletedTask;
    private long nativeManagementProjection;

    private DesktopPresentation(PresentationServices services, ShellState shell, AndroidArrivalMonitor? arrivals, Guid library, Guid origin,
        PlaybackSessionHandlers? playbackSession, bool hasMediaHost, RegistryConnection? registry, Func<Guid?>? nativeSourceCatalog,
        Func<bool>? registeredNativeSelected, Func<(Guid AgreementId, Guid SnapshotId, Guid LocalCatalogId)?>? registeredRatingScope,
        Func<Guid, string?>? registeredRatingTrackTitle, Guid nativeSetupProfileId)
    {
        Services = services;
        this.library = library;
        this.nativeSourceCatalog = nativeSourceCatalog;
        HasMediaHost = hasMediaHost;
        Registry = registry;
        Shell = new(services, shell.WindowId, shell);
        SyncList = new(services, Guid.NewGuid(), new(Guid.Empty, string.Empty, 0));
        DeviceExport = new(services, Guid.NewGuid(), SyncList);
        Sync = new(services, Guid.NewGuid(), Shell, DeviceExport);
        DirectPeerSync = new(services, Guid.NewGuid(), library, nativeSourceCatalog);
        Alerts = new();
        Playback = new(shell.PlaybackSessionId);
        Player = new(services, Playback);
        CliPlayback = new(services, Guid.NewGuid(), Playback);
        Extensions = new(services, Guid.NewGuid(), Playback);
        Shortcuts = new(services, Guid.NewGuid());
        HostLibrary = new(services, Guid.NewGuid(), library, registeredNativeSelected);
        Settings = new(services, Guid.NewGuid(), HostLibrary, nativeSourceCatalog, nativeSetupProfileId,
            nativeSourceCatalog is null ? null : (binding, token) => OpenNativeSetupLibraryAsync(nativeSourceCatalog, binding, token));
        Diagnostics = new(services, Guid.NewGuid());
        Replica = new(services, Guid.NewGuid(), library, origin, Shell,
            () => DirectPeerSync.SelectedCatalog is null ? registeredRatingScope?.Invoke() : null, registeredRatingTrackTitle,
            registeredNativeSelection: registeredRatingScope,
            selectRegisteredLibrary: registeredRatingScope is null ? null :
                (expected, token) => SelectRegisteredNativeLibraryAsync(registeredRatingScope, expected, token));
        Library = new(services, Guid.NewGuid(), Playback);
        Queue = new(services, Playback);
        PlaylistDraft = new(services, Guid.NewGuid(), Playback, library);
        LibraryBatch = new(services, Guid.NewGuid(), library);
        // 2026-11-26: Reject a foreign SCR39 receipt for FR-BEETS-001#ac-edit.
        TagEdit = new(services, Guid.NewGuid(), library);
        // 2026-12-27: Capture the exact selected local catalog and Direct agreement for FR-PLAYBACKPROFILE-001#ac-track-details.
        TrackDetails = new(services, Guid.NewGuid(), () => DirectPeerSync.SelectedCatalog?.LocalCatalogId ?? nativeSourceCatalog?.Invoke(),
            Playback, () => DirectPeerSync.SelectedCatalog);
        MediaJobs = new(services, Guid.NewGuid());
        NativeLibrary = new(services, Guid.NewGuid(), Library);
        NativeIntake = new(services, Guid.NewGuid());
        ActionError = new(services, Shell);
        viewModels = [Shell, SyncList, DeviceExport, Sync, DirectPeerSync, Player, CliPlayback, Extensions, Shortcuts, HostLibrary, Settings, Diagnostics, Replica,
            Library, Queue, PlaylistDraft, LibraryBatch, TagEdit, TrackDetails, MediaJobs, NativeLibrary, NativeIntake, ActionError];
        services.BatchStageAccepted += LibraryBatch.ReceiveStage;
        services.BatchModeChanged += PlaylistDraft.ReceiveBatchMode;
        services.BatchModeChanged += Library.ReceiveRatingBatchMode;
        DirectPeerSync.PropertyChanged += PresentDirectCatalog;
        LibraryBatch.PropertyChanged += PresentRatingBatchCommit;
        Playback.PropertyChanged += PresentQueueState;
        DeviceExport.PropertyChanged += TrackPublication;
        Sync.PropertyChanged += ObserveSyncAlert;
        this.playbackSession = playbackSession;
        if (playbackSession is not null)
            playbackSession.EngineFailed += ObserveEngineAlert;
        this.arrivals = arrivals;
    }

    /// <summary>Gets the shared dispatcher and scheduler for this workspace's ViewModels.</summary>
    public PresentationServices Services { get; }

    /// <summary>Gets whether this desktop is configured to use the host-backed Sync workflow.</summary>
    /// <remarks>2026-11-26: Distinguish standalone mode from a registered host that is temporarily unreachable for FR-FILESYNC-001#ac-layouts.</remarks>
    public bool HasMediaHost { get; }

    /// <summary>Gets the owner of navigation, presentation mode, and modal state.</summary>
    public ShellViewModel Shell { get; }

    /// <summary>Gets the Sync ViewModel that receives the shell's approved Android selection.</summary>
    public MediaSyncViewModel Sync { get; }

    /// <summary>Gets the standalone direct peer workflow and its typed command owner.</summary>
    /// <remarks>2026-11-30: Compose FR-PEERSYNC-001 before building its screens.</remarks>
    public DirectPeerSyncViewModel DirectPeerSync { get; }

    /// <summary>Gets the staged list for the selected Android device and player profile.</summary>
    public SyncListViewModel SyncList { get; }

    /// <summary>Gets the profile selection and export review tied to that staged list.</summary>
    public DeviceExportViewModel DeviceExport { get; }

    /// <summary>Gets the enabled live alerts delivered on this workspace's scheduler.</summary>
    public DesktopAlerts Alerts { get; }

    /// <summary>Gets the shared playback snapshot for the active session.</summary>
    public PlaybackPresentation Playback { get; }

    /// <summary>Gets the transport and mixer commands bound to the shared playback session.</summary>
    public PlaybackViewModel Player { get; }

    /// <summary>Gets the profile editor and engine switch commands for the shared session.</summary>
    public CliPlaybackViewModel CliPlayback { get; }

    /// <summary>Gets plugin management and live worker diagnostics for the desktop.</summary>
    public ExtensionsViewModel Extensions { get; }

    /// <summary>Gets the workspace's contextual and opt-in system shortcut commands.</summary>
    /// <remarks>2026-11-25: Activate the editor for FR-SETTINGS-001#ac-shortcuts.</remarks>
    public ShortcutsViewModel Shortcuts { get; }

    /// <summary>Gets the desktop's effective preferences and reviewed reset commands.</summary>
    /// <remarks>2026-11-25: Compose the STB07 settings routes for FR-SETTINGS-001.</remarks>
    public SettingsViewModel Settings { get; }

    /// <summary>Gets the shared exact-track dialog for Library and Now Playing.</summary>
    public NativeTrackDetailsViewModel TrackDetails { get; }

    /// <summary>Gets the local video chooser's worker, preference and audio services.</summary>
    /// <remarks>2026-12-29: Compose the opt-in video surface for FR-MUSICVIDEO-001#ac-video-choice.</remarks>
    internal DesktopVideoServices? Video { get; private init; }

    /// <summary>Gets the redacted diagnostics and platform log-folder actions for the active desktop.</summary>
    public DiagnosticsViewModel Diagnostics { get; }

    /// <summary>Gets the active desktop's host library setup and maintenance commands.</summary>
    public HostLibraryViewModel HostLibrary { get; }

    /// <summary>Gets the registered workspace's current catalog checkpoint and recovery actions.</summary>
    public ReplicaViewModel Replica { get; }

    /// <summary>Gets the configured registry endpoint and opaque selection for the owning desktop.</summary>
    /// <remarks>2026-11-27: Bind SCR42 and SCR43 to the active host scope for FR-RECORDS-001#ac-register.</remarks>
    internal RegistryConnection? Registry { get; }

    /// <summary>Gets the catalog and selection owner that can enqueue tracks in the active session.</summary>
    public LibraryViewModel Library { get; }

    /// <summary>Gets the editor over the active playback session's queue.</summary>
    public QueueViewModel Queue { get; }

    /// <summary>Gets the playlist editor that can copy the current queue order.</summary>
    public PlaylistDraftViewModel PlaylistDraft { get; }

    /// <summary>Gets the library's active batch toggle and review owner.</summary>
    public LibraryBatchViewModel LibraryBatch { get; }

    /// <summary>Gets the owner of the active track tag draft.</summary>
    public TagEditViewModel TagEdit { get; }

    /// <summary>Gets the owner of local media review, progress and recovery.</summary>
    /// <remarks>2026-12-13: TR-MEDIAWORKFLOW-ARCH-001#ac-contract shares one activated command owner across media entry points.</remarks>
    public MediaJobViewModel MediaJobs { get; }

    /// <summary>Gets the active native Library query and management command owner.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query, ac-bulk-review, ac-native-update-write and ac-inspection stay bound to the selected local catalog.</remarks>
    public NativeLibraryViewModel NativeLibrary { get; }

    /// <summary>Gets the native guided import and retained source decision owner.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag shares the active native scope and application provider.</remarks>
    public NativeIntakeViewModel NativeIntake { get; }

    /// <summary>Resolves the writable native library expected by the optional media import.</summary>
    /// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-convert-extract pins the selected desktop-local native catalog before review.</remarks>
    internal MediaImportTarget? CurrentMediaImportTarget()
    {
        if (DirectPeerSync.SelectedCatalog is { } selected)
        {
            var agreement = DirectPeerSync.State?.Agreements.FirstOrDefault(item => item.AgreementId == selected.AgreementId);
            return agreement is not null && DirectPeerSync.HasWritableNativeCatalog(selected)
                ? new(agreement.Terms.LibraryId, selected.LocalCatalogId) : null;
        }
        return nativeSourceCatalog?.Invoke() is { } catalog ? new(library, catalog) : null;
    }

    /// <summary>Gets the action feedback owner tied to the active shell.</summary>
    public ActionErrorViewModel ActionError { get; }

    /// <summary>Activates the ViewModels on the scheduler before starting the registered feed.</summary>
    internal static async Task<DesktopPresentation> StartAsync(PresentationServices services, ShellState shell,
        AndroidArrivalMonitor? arrivals, PlaybackState? playback, Guid library, Guid origin, CancellationToken token,
        PlaybackSessionHandlers? playbackSession = null, bool hasMediaHost = false, RegistryConnection? registry = null,
        Func<Guid?>? nativeSourceCatalog = null, Func<bool>? registeredNativeSelected = null,
        Func<(Guid AgreementId, Guid SnapshotId, Guid LocalCatalogId)?>? registeredRatingScope = null, Func<Guid, string?>? registeredRatingTrackTitle = null,
        Guid nativeSetupProfileId = default, DesktopVideoServices? video = null)
    {
        var presentation = new DesktopPresentation(services, shell, arrivals, library, origin, playbackSession, hasMediaHost, registry, nativeSourceCatalog,
            registeredNativeSelected, registeredRatingScope, registeredRatingTrackTitle, nativeSetupProfileId) { Video = video };
        try
        {
            var loadBatch = Task.CompletedTask;
            await services.Scheduler.PostAsync(() =>
            {
                foreach (var model in presentation.viewModels)
                    model.Activate(model.Scope.OwnerId);
                if (playback is not null)
                    presentation.Playback.Apply(playback);
                loadBatch = presentation.LibraryBatch.LoadAsync(token);
            }, token).ConfigureAwait(false);
            await loadBatch.ConfigureAwait(false);
            await presentation.LoadNativeManagementOwnerAsync(null, token).ConfigureAwait(false);
        }
        catch
        {
            presentation.stop.Dispose();
            await presentation.DisposeViewModelsAsync().ConfigureAwait(false);
            throw;
        }
        var lifetime = presentation.stop.Token;
        if (arrivals is not null)
        {
            presentation.polling = DesktopFaults.ObserveBackgroundAsync(() => arrivals.RunAsync(presentation.Shell, presentation.Sync, lifetime),
                services.Logger, lifetime);
            presentation.transferPolling = DesktopFaults.ObserveBackgroundAsync(() => presentation.PollTransferAsync(lifetime), services.Logger, lifetime);
        }
        presentation.alertDelivery = DesktopFaults.ObserveBackgroundAsync(() => presentation.Alerts.RunAsync(services, lifetime), services.Logger, lifetime);
        return presentation;
    }

    /// <summary>Cancels and joins a pending long poll, then disposes its ViewModels on the owning scheduler.</summary>
    internal async ValueTask StopAsync()
    {
        try
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(polling ?? Task.CompletedTask, transferPolling ?? Task.CompletedTask,
                alertDelivery ?? Task.CompletedTask).ConfigureAwait(false);
        }
        finally
        {
            stop.Dispose();
            arrivals?.Dispose();
            await DisposeViewModelsAsync().ConfigureAwait(false);
        }
    }

    private Task DisposeViewModelsAsync() => Services.Scheduler.PostAsync(() =>
    {
        if (playbackSession is not null)
            playbackSession.EngineFailed -= ObserveEngineAlert;
        Sync.PropertyChanged -= ObserveSyncAlert;
        DeviceExport.PropertyChanged -= TrackPublication;
        DirectPeerSync.PropertyChanged -= PresentDirectCatalog;
        Playback.PropertyChanged -= PresentQueueState;
        Services.BatchModeChanged -= PlaylistDraft.ReceiveBatchMode;
        Services.BatchModeChanged -= Library.ReceiveRatingBatchMode;
        LibraryBatch.PropertyChanged -= PresentRatingBatchCommit;
        Services.BatchStageAccepted -= LibraryBatch.ReceiveStage;
        foreach (var model in viewModels.Reverse())
            model.Dispose();
    }, CancellationToken.None);

    /// <summary>Routes the active direct catalog selection to the Library's ordinary command owner.</summary>
    /// <remarks>2026-11-30: Keep browsing, availability and playback gestures in the selected catalog for FR-PEERSYNC-001#ac-committed-records.</remarks>
    /// <remarks>2026-12-15: FR-LIBRARYREPLICA-001#ac-local-review pairs the selected Direct binding with the native library identity from its agreement terms.</remarks>
    private void PresentDirectCatalog(object? sender, PropertyChangedEventArgs args)
    {
        var selectionChanged = string.Equals(args.PropertyName, nameof(DirectPeerSyncViewModel.SelectedCatalog), StringComparison.Ordinal);
        if (!selectionChanged && !string.Equals(args.PropertyName, nameof(DirectPeerSyncViewModel.State), StringComparison.Ordinal))
            return;
        var catalog = DirectPeerSync.SelectedCatalog;
        HostLibrary.SelectMaintenanceCatalog(catalog, catalog is { } target && DirectPeerSync.HasWritableNativeCatalog(target));
        if (!selectionChanged)
            return;
        Replica.RecheckRegisteredRatingSelection();
        Settings.SelectNativeSettingsCatalog(catalog);
        Queue.SelectLibraryCatalog(catalog);
        PlaylistDraft.SelectCatalog(catalog);
        TagEdit.SelectCatalog(catalog);
        TrackDetails.CloseCommand.Execute(null);
        var agreement = catalog is { } selected
            ? DirectPeerSync.State?.Agreements.FirstOrDefault(item => item.AgreementId == selected.AgreementId) : null;
        LibraryBatch.SelectCatalog(catalog, agreement is { Terms.IsCompleteNativeReplica: true } ? agreement.Terms.LibraryId : null);
        NativeLibrary.SelectCatalog(null, catalog);
        NativeIntake.SelectCatalog(null, catalog);
        var token = stop.Token;
        libraryCatalogProjection = DesktopFaults.ObserveBackgroundAsync(
            () => Task.WhenAll(Library.ChangeCatalogAsync(catalog, token), LibraryBatch.LoadAsync(token), LoadNativeManagementOwnerAsync(catalog, token)),
            Services.Logger, token);
    }

    /// <summary>Projects only the latest checked native scope from the workspace dispatcher.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query and ac-import-retag prevent a late earlier selection from reopening an old catalog.</remarks>
    private async Task LoadNativeManagementOwnerAsync(DirectPeerCatalogTarget? target, CancellationToken token)
    {
        var attempt = Interlocked.Increment(ref nativeManagementProjection);
        if (target is null && nativeSourceCatalog?.Invoke() is null)
            return;
        var context = Services.NewRequest() with { DirectCatalog = target };
        var result = await Services.Dispatcher.QueryAsync(new GetActiveNativeManagementOwner(), context, token).ConfigureAwait(false);
        if (result is not Outcome<NativeCatalogScope?>.Success { Value: var owner })
            return;
        await Services.Scheduler.PostAsync(() =>
        {
            if (attempt != Volatile.Read(ref nativeManagementProjection) || DirectPeerSync.SelectedCatalog != target)
                return;
            NativeLibrary.SelectCatalog(owner, target);
            NativeIntake.SelectCatalog(owner, target);
        }, token).ConfigureAwait(false);
    }

    private async Task OpenNativeSetupLibraryAsync(Func<Guid?> activeCatalog, NativeLibraryBinding binding, CancellationToken token)
    {
        if (!IsCurrent())
            return;
        await LoadNativeManagementOwnerAsync(null, token);
        await Library.NavigateLibraryTracksCommand.ExecuteAsync(null);
        if (IsCurrent() && Library.HasActionableMusicResult)
            await Shell.NavigateCommand.ExecuteAsync(new WorkspaceRoute(Workspace.Library));

        bool IsCurrent() => !token.IsCancellationRequested && Shell.State?.Route.Workspace == Workspace.LibrarySettings &&
            DirectPeerSync.SelectedCatalog is null && activeCatalog() == binding.LocalCatalogId;
    }

    private async Task<bool> SelectRegisteredNativeLibraryAsync(Func<(Guid AgreementId, Guid SnapshotId, Guid LocalCatalogId)?> readSelection,
        (Guid AgreementId, Guid SnapshotId, Guid LocalCatalogId) expected, CancellationToken token)
    {
        if (token.IsCancellationRequested || readSelection() != expected)
            return false;
        if (DirectPeerSync.SelectedCatalog is not null)
        {
            if (!DirectPeerSync.SelectCatalogCommand.CanExecute(null))
                return false;
            DirectPeerSync.SelectCatalogCommand.Execute(null);
        }
        try { await libraryCatalogProjection.WaitAsync(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return false; }
        return DirectPeerSync.SelectedCatalog is null && readSelection() == expected;
    }

    /// <summary>Projects the approved rating values while the originating replica catches up.</summary>
    /// <remarks>2026-11-27: Hand the current review to the Library for FR-LIBRARY-003#ac-rating-batch.</remarks>
    private void PresentRatingBatchCommit(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(LibraryBatchViewModel.LastCommit) && LibraryBatch.LastCommit is { } receipt)
            Library.ReceiveRatingBatchCommit(receipt, LibraryBatch.Review);
    }

    /// <summary>Starts following the transfer acknowledged by a successful export publication.</summary>
    private void TrackPublication(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(DeviceExportViewModel.Publication) && DeviceExport.Publication?.TransferId is { } transfer)
        {
            Alerts.FollowPublishedTransfer(transfer);
            Sync.TrackTransfer(transfer);
        }
    }

    /// <summary>Passes peer and transfer state changes to the alert owner on the scheduler.</summary>
    private void ObserveSyncAlert(object? sender, PropertyChangedEventArgs args)
    {
        switch (args.PropertyName)
        {
            case nameof(MediaSyncViewModel.State): Alerts.ObserveShares(Sync.State); break;
            case nameof(MediaSyncViewModel.Transfer): Alerts.ObserveTransfer(Sync.Transfer); break;
            case nameof(MediaSyncViewModel.SelectedPeerId): Alerts.FollowPublishedTransfer(null); break;
        }
    }

    /// <summary>Queues the active session's engine failure without blocking the playback command lane.</summary>
    private void ObserveEngineAlert(PlaybackEngineFailure failure)
    {
        if (failure.SessionId == Playback.SessionId)
            Alerts.PlaybackFailed(failure.TrackId, failure.Code);
    }

    /// <summary>Reads selected transfer progress serially until the registered workspace stops.</summary>
    /// <remarks>2026-11-25: Join the progress loop at shutdown for FR-FILESYNC-001#ac-safety.</remarks>
    /// <remarks>2026-11-26: Read the visible directory and Android transfer independently for FR-FILESYNC-001#ac-mirror and ac-safety.</remarks>
    private async Task PollTransferAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
                await Task.WhenAll(Sync.RefreshTransferAsync(token), Sync.RefreshDirectoryAsync(token)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    /// <summary>Updates the playlist editor and batch review when the shared queue snapshot changes.</summary>
    /// <remarks>2026-11-25: Project queue availability and auto-save for FR-LIBRARY-001#ac-browse and FR-LIBRARY-002#ac-batch-review.</remarks>
    private void PresentQueueState(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName != nameof(PlaybackPresentation.State) || Playback.State?.Queue == projectedQueue)
            return;
        projectedQueue = Playback.State?.Queue;
        PlaylistDraft.CreateFromQueueCommand.NotifyCanExecuteChanged();
        if (projectedQueue?.BatchSave is { } stage)
            Services.PresentBatchStage(stage);
    }
}
