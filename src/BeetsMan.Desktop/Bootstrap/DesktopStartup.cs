using BeetsMan.MediaSetup;
using BeetsMan.Desktop.Adapters.Configuration;
using BeetsMan.Desktop.Adapters.Host;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Adapters.Playback;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Extensions;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.MediaSync;
using BeetsMan.Desktop.Application.MetadataProviders;
using BeetsMan.Desktop.Application.NativeIntake;
using BeetsMan.Desktop.Application.NativeManagement;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Native;
using LiteDB;
using Microsoft.Extensions.Logging;

namespace BeetsMan.Desktop.Bootstrap;

/// <summary>Contains bootstrap status and, when ready, the active workspace and its playback startup result.</summary>
/// <remarks>2026-11-25: Expose recovery and the playback lifecycle for FR-CONFIG-001#ac-repair and FR-PLAYER-001#ac-resume-playback-after-restart.</remarks>
/// <remarks>2026-11-25: Expose the acquired local plugin package boundary for FR-PLUGINS-001#ac-manage.</remarks>
public sealed record DesktopStartupState(BootstrapState Bootstrap, IRequestDispatcher? Workspace = null,
    Guid? PlaybackSessionId = null, Outcome<PlaybackState>? Playback = null, DesktopPresentation? Presentation = null,
    LocalPluginPackages? PluginPackages = null)
{
    /// <summary>Gets the typed outcome of reopening the explicitly selected native library.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-startup-experience carries the selection, review and repair state independently of playback.</remarks>
    public Outcome<NativeLibraryActivation>? NativeLibrary { get; init; }

    /// <summary>Indicates that the standalone folder-index profile still needs an explicit native selection.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-legacy-selection routes the existing local profile to its native selection without disturbing host or Direct owners.</remarks>
    internal bool NeedsNativeSelection { get; init; }
}

/// <summary>Owns the configured playback output for one desktop workspace.</summary>
/// <remarks>2026-11-25: Keep deck transport and disposal together for FR-PLAYER-001#ac-resume-playback-after-restart.</remarks>
public interface IDesktopPlaybackOutput : IPlaybackTransportTarget, IDisposable;

/// <summary>Activates validated desktop services and checkpoints playback before closing their resources.</summary>
/// <remarks>2026-11-25: Compose appsettings, LiteDB, cached catalog and playback for FR-CONFIG-001#ac-defaults, FR-CONFIG-001#ac-repair and FR-PLAYER-001#ac-resume-playback-after-restart.</remarks>
/// <remarks>2026-11-25: Serve redacted in-memory diagnostics before workspace activation for FR-CONFIG-001#ac-repair and ac-logs.</remarks>
/// <remarks>2026-11-29: Own opt-in socket and key lifetimes for FR-PEERSYNC-001#ac-discovery.</remarks>
public sealed partial class DesktopStartup : IAsyncDisposable
{
    private readonly SemaphoreSlim lane = new(1, 1);
    private readonly BootstrapHandlers bootstrap;
    private readonly DiagnosticsLoggerProvider recoveryDiagnostics;
    private readonly ILogger recoveryLog;
    private readonly Guid library;
    private readonly Guid origin;
    private readonly Func<LiteDbCatalogReader, IDesktopPlaybackOutput> openOutput;
    /// <summary>Shares the on-demand native measurement provider across private and Direct playback.</summary>
    /// <remarks>2026-12-27: Use the same validated local decoder for FR-PLAYBACKPROFILE-001#ac-loudness.</remarks>
    private readonly IPlaybackLoudnessAnalyzer? playbackLoudness;
    private readonly Func<bool>? isOffline;
    private readonly DesktopHostBinding? host;
    private readonly IUiScheduler? presentationScheduler;
    private readonly bool pluginRecoveryMode;
    private readonly Func<ISystemPlaybackShortcutPlatform>? openShortcutPlatform;
    private readonly ILogFolderBrowser? logFolderBrowser;
    private readonly bool indexStandaloneMusic;
    private readonly string settingsPath;
    private readonly DesktopBootstrapEnvironment storageEnvironment;
    private readonly Func<string, CancellationToken, Task<bool>> openConfigurationFile;
    private readonly IDirectPeerKeyVault directPeerKeyVault;
    private readonly BeetsMan.Host.Contracts.V1.INativeLibraryWorker nativeWorker;
    private readonly IReadOnlyList<IMetadataNetworkProvider> configuredMetadataProviders;
    private readonly INativeImportSourcePicker? nativeImportPicker;
    private ActiveDesktop? active;
    private bool disposed;

    /// <summary>Binds local paths and the registered identity. The default port opens the system audio output on demand.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag makes the native picker available in standalone and registered sessions.</remarks>
    public DesktopStartup(BootstrapSettings defaults, IEnumerable<string> sharedRoots, Guid libraryId, Guid originInstanceId,
        Func<LiteDbCatalogReader, IDesktopPlaybackOutput>? openOutput = null, Func<bool>? isOffline = null, DesktopHostBinding? host = null,
        IUiScheduler? presentationScheduler = null, bool pluginRecoveryMode = false,
        Func<ISystemPlaybackShortcutPlatform>? openShortcutPlatform = null, ILogFolderBrowser? logFolderBrowser = null,
        bool indexStandaloneMusic = false, Func<string, CancellationToken, Task<bool>>? openConfigurationFile = null,
        IDirectPeerKeyVault? directPeerKeyVault = null, BeetsMan.Host.Contracts.V1.INativeLibraryWorker? nativeWorker = null,
        IEnumerable<IMetadataNetworkProvider>? metadataProviders = null, INativeImportSourcePicker? nativeImportPicker = null)
    {
        if (libraryId == Guid.Empty || originInstanceId == Guid.Empty)
            throw new ArgumentException("The workspace requires a library and an originating instance.");
        library = libraryId;
        origin = originInstanceId;
        this.host = host;
        this.presentationScheduler = presentationScheduler;
        this.pluginRecoveryMode = pluginRecoveryMode;
        this.openShortcutPlatform = openShortcutPlatform;
        this.logFolderBrowser = logFolderBrowser;
        this.indexStandaloneMusic = indexStandaloneMusic && host is null;
        settingsPath = defaults.SettingsPath;
        this.openConfigurationFile = openConfigurationFile ?? OpenUsingShellAsync;
        this.directPeerKeyVault = directPeerKeyVault ?? new OperatingSystemDirectPeerKeyVault();
        this.nativeWorker = nativeWorker ?? new NativeLibraryProcessClient();
        configuredMetadataProviders = metadataProviders?.ToArray() ?? [];
        this.nativeImportPicker = nativeImportPicker ?? host?.ImportPicker as INativeImportSourcePicker;
        this.isOffline = isOffline;
        storageEnvironment = new DesktopBootstrapEnvironment(sharedRoots);
        bootstrap = new(new JsonBootstrapFile(defaults), storageEnvironment);
        recoveryDiagnostics = new(defaults with { RollingLog = null });
        recoveryLog = recoveryDiagnostics.CreateLogger("Desktop.Bootstrap");
        // 2026-12-27: Bind the validated local decoder to native leveling for FR-PLAYBACKPROFILE-001#ac-loudness.
        playbackLoudness = openOutput is null
            ? new FfmpegPlaybackLoudnessAnalyzer(new FfmpegRuntimeDiscovery(new FfmpegProcessProbe()), EnumerateFfmpegCandidates().ToArray(), recoveryLog)
            : null;
        this.openOutput = openOutput ?? (catalog => new SoundFlowPlaybackOutput(catalog, analysis: playbackLoudness));
        Bootstrap = bootstrap.Register(new RequestDispatcher.Builder())
            .RegisterQuery<GetDiagnostics, DiagnosticsPage>(recoveryDiagnostics)
            .Build(typeof(RetryDesktopBootstrap), typeof(InitializeDesktop), typeof(GetBootstrapState), typeof(SaveBootstrapSettings),
                typeof(GetDiagnostics));
        if (presentationScheduler is not null)
            Setup = ComposeSetup(presentationScheduler);
    }

    /// <summary>Gets the dispatcher available during first run and configuration repair.</summary>
    public IRequestDispatcher Bootstrap { get; }

    /// <summary>Gets the first-run and repair ViewModels when a presentation scheduler was supplied.</summary>
    /// <remarks>2026-11-25: Bind the explicit setup choice for FR-CONFIG-001#ac-defaults and ac-repair.</remarks>
    public DesktopSetupPresentation? Setup { get; }

    /// <summary>Gets the current workspace after a successful start or setup command.</summary>
    /// <remarks>2026-11-25: Expose the completed handoff for FR-CONFIG-001#ac-repair.</remarks>
    public DesktopStartupState? ActiveWorkspace => Volatile.Read(ref active)?.State;

    /// <summary>Gets the diagnostics logger owned by the current workspace or by setup.</summary>
    internal ILogger FaultLogger => Volatile.Read(ref active)?.Diagnostics.CreateLogger("Desktop.Lifetime") ?? recoveryLog;

    /// <summary>Validates and activates the local workspace, then dispatches the playback startup intent once per activation.</summary>
    public async Task<Outcome<DesktopStartupState>> StartAsync(CancellationToken token)
    {
        try
        {
            await lane.WaitAsync(token).ConfigureAwait(false);
            try
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (active is { } current)
                    return new Outcome<DesktopStartupState>.Success(current.State);
                var attempt = Attempt();
                var result = await Bootstrap.SendAsync(new RetryDesktopBootstrap(), attempt, token).ConfigureAwait(false);
                var reload = result is Outcome<BootstrapState>.Success { Value.Status: BootstrapStatus.Ready };
                if (result is Outcome<BootstrapState>.Success { Value.Status: BootstrapStatus.FirstRun, Value.Proposed: { } defaults })
                {
                    attempt = Attempt();
                    result = await Bootstrap.SendAsync(new InitializeDesktop(defaults), attempt, token).ConfigureAwait(false);
                }
                return await CompleteStartupAsync(result, attempt, reload, token).ConfigureAwait(false);
            }
            finally { lane.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new Outcome<DesktopStartupState>.Cancelled();
        }
    }

    /// <summary>Saves playback and releases the workspace. A failed save leaves the same session available for a retry.</summary>
    public async Task<Outcome<PlaybackState?>> StopAsync(CancellationToken token)
    {
        try
        {
            await lane.WaitAsync(token).ConfigureAwait(false);
            try { return await StopCoreAsync(token, releaseOnFailure: false).ConfigureAwait(false); }
            finally { lane.Release(); }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new Outcome<PlaybackState?>.Cancelled();
        }
    }

    /// <summary>Attempts a final checkpoint and releases owned resources, even if the final attempt cannot save.</summary>
    public async ValueTask DisposeAsync()
    {
        await lane.WaitAsync().ConfigureAwait(false);
        try
        {
            if (disposed)
                return;
            disposed = true;
            try { await StopCoreAsync(CancellationToken.None, releaseOnFailure: true).ConfigureAwait(false); }
            finally
            {
                recoveryDiagnostics.Dispose();
                if (Setup is { } setup && presentationScheduler is { } scheduler)
                    await scheduler.PostAsync(() =>
                    {
                        setup.Diagnostics.Dispose();
                        setup.Configuration.Dispose();
                    }, CancellationToken.None).ConfigureAwait(false);
            }
        }
        finally { lane.Release(); }
    }

    /// <summary>Interprets configuration under the startup lane and opens at most one workspace.</summary>
    /// <remarks>2026-11-25: Share ready, repair and restart handling between both entry points for FR-CONFIG-001#ac-repair.</remarks>
    /// <remarks>2026-11-26: Discard unsuccessful activation for FR-CONFIG-001#ac-repair so the next setup action can open the workspace.</remarks>
    private async Task<Outcome<DesktopStartupState>> CompleteStartupAsync(Outcome<BootstrapState> result, CommandContext context,
        bool reload, CancellationToken token)
    {
        if (result is not Outcome<BootstrapState>.Success { Value: var configured })
            return ForwardFailure<BootstrapState, DesktopStartupState>(result);
        if (configured.Status == BootstrapStatus.RepairRequired)
        {
            using var scope = recoveryLog.BeginScope(new DiagnosticScope(context.Request.CorrelationId));
            recoveryLog.LogWarning(new EventId(1001, "ConfigurationRepairRequired"), "Desktop configuration requires repair.");
        }
        if (active is not null || configured is not { Status: BootstrapStatus.Ready, Effective: { } settings })
            return new Outcome<DesktopStartupState>.Success(new(configured));
        try
        {
            return await ActivateAsync(configured, settings, context.Request.CorrelationId, reload, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new Outcome<DesktopStartupState>.Cancelled();
        }
        catch (Exception error) when (DesktopFaults.IsRecoverable(error))
        {
            DesktopFaults.Report(recoveryLog, DesktopFaults.Startup, error, context.Request.CorrelationId);
            return new Outcome<DesktopStartupState>.DependencyFailure("desktop-activation-failed", true);
        }
        finally
        {
            if (active is null)
                await bootstrap.ClearActivationAsync().ConfigureAwait(false);
        }
    }

    /// <summary>Starts one desktop workspace from the verified local configuration.</summary>
    /// <remarks>2026-11-27: Start from the cache and follow the registered feed outcome for FR-LIBRARY-001#ac-offline.</remarks>
    /// <remarks>2026-12-15: FR-LIBRARYREPLICA-001#ac-local-review and FR-LIBRARY-002#ac-batch-revert bind Direct batch staging to private storage for the selected catalog.</remarks>
    private async Task<Outcome<DesktopStartupState>> ActivateAsync(BootstrapState startup, BootstrapSettings settings,
        Guid correlationId, bool reload, CancellationToken token)
    {
        LiteDbDesktopPlaylistStore store;
        // 2026-11-30: Standalone startup owns listener commits for FR-PEERSYNC-001#ac-committed-records.
        try { store = LiteDbDesktopPlaylistStore.Open(settings.DatabasePath, allowCreate: false, standalone: host is null); }
        catch (Exception exception) when (exception is LiteException or IOException or UnauthorizedAccessException)
        {
            DesktopFaults.Report(recoveryLog, DesktopFaults.Startup, exception, correlationId);
            return new Outcome<DesktopStartupState>.DependencyFailure("desktop-database-unavailable", true);
        }

        IDesktopPlaybackOutput? audio = null;
        PlaybackSessionHandlers? session = null;
        DiagnosticsLoggerProvider? diagnostics = null;
        AndroidArrivalMonitor? arrivals = null;
        DesktopPresentation? presentation = null;
        DesktopPluginMonitor? plugins = null;
        ShortcutHandlers? shortcuts = null;
        DirectPeerWorkspaceHandlers? directPeers = null;
        NativeDesktopConfiguration? native = null;
        var catalogOnline = 0;
        try
        {
            token.ThrowIfCancellationRequested();
            var batchScope = new LibraryBatchScope(library, origin);
            var catalog = new LiteDbCatalogReader(store, library, settings.MusicRoot,
                isOffline ?? (() => Volatile.Read(ref catalogOnline) == 0), batchScope: batchScope);
            diagnostics = new DiagnosticsLoggerProvider(settings, browser: logFolderBrowser);
            native = new(new(store.StoreId, library, store.StoreId, settings.MusicRoot), store, nativeWorker, catalog, origin);
            var nativeStartup = await native.OpenAsync(token).ConfigureAwait(false);
            if (nativeStartup is Outcome<NativeLibraryActivation>.Cancelled)
                return new Outcome<DesktopStartupState>.Cancelled();
            if (nativeStartup is Outcome<NativeLibraryActivation>.DependencyFailure unavailable)
                diagnostics.CreateLogger("Desktop.NativeLibrary").LogWarning("Native library activation could not complete ({Code}).", unavailable.Code);
            if (indexStandaloneMusic && nativeStartup is Outcome<NativeLibraryActivation>.Success { Value.Binding: null })
                await StandaloneMusicIndex.RefreshAsync(store, batchScope, settings.MusicRoot,
                    diagnostics.CreateLogger("Desktop.LocalMusicIndex"), token).ConfigureAwait(false);
            audio = openOutput(catalog);
            var capabilities = PlaybackCapabilities.Transport | PlaybackCapabilities.Seek;
            if (audio is IPlaybackMixTarget)
                capabilities |= PlaybackCapabilities.Volume | PlaybackCapabilities.Mixer | PlaybackCapabilities.Equalizer;
            if (audio is IPlaybackVisualizationSource)
                capabilities |= PlaybackCapabilities.Visualization;
            var playback = new PlaybackState(store.StoreId, 0, new(0, [], false), capabilities, TransportStatus.Stopped);
            var routes = bootstrap.Register(new RequestDispatcher.Builder())
                .RegisterQuery<GetDiagnostics, DiagnosticsPage>(diagnostics)
                .RegisterCommand<OpenLogFolder, FolderOpenReceipt>(diagnostics)
                .RegisterQuery<BrowseCatalog, CatalogPage>(catalog)
                .RegisterQuery<OpenMusicGrid, MusicGridResult>(catalog)
                .RegisterQuery<ReadMusicGridRange, MusicGridRange>(catalog)
                .RegisterQuery<ResolveMusicGridSelection, MusicGridSelection>(catalog)
                .RegisterQuery<GetTrackAvailability, TrackAvailabilitySnapshot>(catalog);
            native.Register(routes);
            new NativePlaybackSettingsHandlers(store, audio as INativePlaybackLevelingTarget).Register(routes);
            routes.RegisterQuery<GetRecordingVersionDecision, RecordingVersionDecision>(catalog);
            routes.RegisterQuery<ReadNativeAlbumQueue, NativeAlbumQueueSource>(catalog);
            // 2026-12-13: FR-NATIVELIBRARY-001#ac-native-query and ac-inspection bind the active standalone or Registered owner.
            new NativeLibraryReadHandlers(nativeWorker, catalog, catalog, media: catalog).Register(routes);
            routes.RegisterQuery<GetActiveNativeManagementOwner, NativeCatalogScope?>(new NativeManagementOwnerQuery(catalog));
            // 2026-11-25: Bind local YAML profile commands for FR-CLI-001#ac-profiles.
            var cliProfiles = new YamlCliProfileStore(settings.SettingsPath);
            new CliProfileHandlers(cliProfiles).Register(routes);
            // 2026-11-25: Register local-only versioned plugin management for FR-PLUGINS-001#ac-manage.
            var pluginPackages = new LocalPluginPackages(settings.SettingsPath);
            plugins = new(pluginPackages, pluginRecoveryMode, diagnostics.CreateLogger("Desktop.Plugins"));
            new PluginRegistryHandlers(store, pluginPackages, plugins.Supervisor).Register(routes);
            var (queue, preferences, playlists, batches, metadata) = RegisterLibrary(routes, store, catalog, batchScope, settings, nativeWorker,
                progress => presentation?.HostLibrary.ReceiveImportProgressAsync(progress) ?? Task.CompletedTask, native.OpenAsync,
                diagnostics.CreateLogger("Desktop.MetadataProviders"));
            // 2026-12-27: Bind saved control and startup intent to the Windows renderer for FR-PLAYBACKPROFILE-001#ac-system-processing.
            if (OperatingSystem.IsWindows() && audio is SoundFlowPlaybackOutput nativeOutput)
            {
                preferences.OutputProcessingSaved += nativeOutput.ApplyOutputPreference;
                if (await preferences.ReadOutputProcessingPreferenceAsync(token).ConfigureAwait(false) is
                    Outcome<PlaybackOutputProcessingPreference>.Success { Value: var initialOutput })
                    nativeOutput.ApplyOutputPreference(initialOutput);
            }
            var opticalReader = CreateAudioDiscReader();
            var mediaJobs = RegisterMediaJobs(routes, store, metadata, settings.DatabasePath, opticalReader);
            // 2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag uses the verified local owner with the accepted media provider.
            var nativeIntake = new NativeIntakeComposition(metadata, mediaJobs, nativeImportPicker,
                diagnostics.CreateLogger("Desktop.NativeIntake"), origin);
            nativeIntake.Register(routes, store, nativeWorker, catalog, batches);
            native.UseLibraryBatch(batches);
            // 2026-11-25: Bind local Settings commands and opt-in platform lifetime for FR-SETTINGS-001#ac-shortcuts.
            var shortcutPlatform = openShortcutPlatform?.Invoke() ?? CreateShortcutPlatform();
            shortcuts = new(store, shortcutPlatform);
            shortcuts.Register(routes);
            var media = RegisterMediaSync(routes);
            var detailsMedia = new NativeTrackDetailsMediaReader(diagnostics.CreateLogger("Desktop.TrackDetails"));
            var nativeDirectCatalogs = new DirectNativeCatalogViews(store, nativeWorker, nativeIntake,
                (target, musicRoot) => FindPrivateImportStage(settings with { MusicRoot = musicRoot }, target),
                (scopedRoutes, reader, commands) =>
                {
                    scopedRoutes.RegisterQuery<GetPreference, EffectivePreference>(preferences);
                    RegisterTrackDetails(scopedRoutes, reader, commands);
                });
            var directPlayback = new DirectCatalogPlayback(store, catalog, settings.MusicRoot, nativeDirectCatalogs, playbackLoudness);
            directPeers = await RegisterDirectPeersAsync(routes, store, directPlayback, nativeDirectCatalogs, settings, diagnostics.CreateLogger("Desktop.DirectPeers"), token)
                .ConfigureAwait(false);
            var shell = new ShellState(Guid.NewGuid(), 0, new(Workspace.Library), PresentationMode.Normal, PresentationMode.Normal,
                playback.SessionId, []);
            if (presentationScheduler is not null && media is not null)
                arrivals = new AndroidArrivalMonitor(media, origin);
            new ShellHandlers(shell, arrivals).Register(routes);
            // 2026-11-25: Select a validated local runtime for FR-CLI-001#ac-switch.
            DirectPeerCatalogDispatcher directCatalogs = null!;
            session = new PlaybackSessionHandlers(playback, DeckId.A, audio, queuePlaylists: queue,
                historyScope: new LibraryRecordScope(library, origin), restartPreference: preferences, fadePreference: preferences,
                cli: new(cliProfiles, profile => new CliPlaybackOutput(profile, catalog.ResolveTrackAsync)),
                sharedQueuePlaylists: target => directCatalogs.QueueFor(target), sharedPlayback: directPlayback,
                recordingSources: catalog, outputProcessingPreference: preferences, opticalReader: opticalReader);
            IRequestDispatcher dispatcher = null!;
            RegisterTrackDetails(routes, catalog, () => dispatcher);

            // 2026-12-27: Use the same Details behavior for the private and admitted Direct catalog routes under FR-PLAYBACKPROFILE-001#ac-track-details.
            void RegisterTrackDetails(RequestDispatcher.Builder destination, LiteDbCatalogReader reader, Func<IRequestDispatcher> commands)
            {
                new NativeTrackDetailsHandlers(reader, detailsMedia, store, store, metadata, commands, metadataListener: origin).Register(destination);
                new TrackDetailsVersionHandlers(reader, store).Register(destination);
            }
            // 2026-11-25: Route approved plugin actions through the same dispatcher for FR-PLUGINS-001#ac-visualize.
            new PluginActionHandlers(plugins.Supervisor, playback.SessionId, () => dispatcher).Register(routes);
            var visualization = new VisualizationSession(playback.SessionId, audio as IPlaybackVisualizationSource,
                session.ReadVisualizationContext, plugins.Supervisor);
            visualization.Register(routes);
            var primary = session.Register(routes).Build(typeof(GetPlaybackState), typeof(GetPlaybackOutputProcessing), typeof(InitializePlayback),
                typeof(GetDiagnostics), typeof(OpenLogFolder), typeof(GetMediaSyncState),
                typeof(GetDirectPeerState), typeof(SetPeerDiscoveryEnabled), typeof(CreateDirectPeerProposal),
                typeof(DecideDirectPeerProposal), typeof(RevokeDirectPeerAgreement), typeof(StartDirectPeerSync), typeof(GetDirectPeerCatalogPage),
                typeof(GetDirectPeerConflicts), typeof(ResolveDirectPeerConflict),
                typeof(ApproveDirectPeerReceivingRoot), typeof(GetDirectPeerReceivingRoots), typeof(GetDirectPeerAudioTrack), typeof(RequestDirectPeerAudio),
                typeof(SavePlaybackForRestart), typeof(BrowseCatalog), typeof(OpenMusicGrid), typeof(ReadMusicGridRange),
                typeof(GetActiveNativeManagementOwner), typeof(OpenNativeMusicGrid), typeof(InspectNativeLibrary), typeof(RetryNativeLibraryInspection),
                typeof(SelectNativeImportSources), typeof(BeginNativeImport), typeof(ReviseNativeImport),
                typeof(ApplyNativeImport), typeof(GetNativeImport), typeof(ReviewFailedNativeImport),
                typeof(OpenNativeMaintenanceReview), typeof(GetNativeMaintenanceReview), typeof(ResolveNativeMaintenanceCollision),
                typeof(CancelNativeMaintenanceReview), typeof(ApproveNativeAudioDeletion), typeof(ConfirmNativeMaintenance), typeof(ResumeNativeMaintenance),
                typeof(PreviewEditNativeCatalogFields), typeof(PreviewReadNativeFileTags), typeof(PreviewWriteNativeFileTags),
                typeof(ApplyNativeTagTransfer), typeof(CancelNativeTagTransfer),
                typeof(ResolveMusicGridSelection), typeof(GetTrackRating), typeof(SetTrackRating),
                typeof(GetPreference), typeof(GetPreferenceCategory), typeof(SetLocalOverride), typeof(GetMetadataProviders), typeof(LookupMetadata),
                typeof(GetPreferenceResetPlan), typeof(ResetLocalPreferences), typeof(GetLibraryBatchReview),
                // 2026-11-26: Require queue row playback for FR-PLAYER-001#ac-transport in every desktop mode.
                typeof(SavePlaylist), typeof(EditQueue), typeof(PlayQueueEntry), typeof(ResumeReplication), typeof(RefreshReplication), typeof(AdvancePlayback),
                typeof(GetRegisteredInstances), typeof(RegisterInstance), typeof(RevokeInstance),
                typeof(GetHostLibraryState), typeof(GetHostLibraryConfiguration), typeof(InitializeHostLibrary), typeof(SaveHostLibraryConfiguration),
                typeof(GetNativeLibraryBinding), typeof(PreviewNativeLibrarySelection), typeof(SelectNativeLibrary),
                typeof(PreviewNativeCatalogRepair), typeof(CommitNativeCatalogRepair), typeof(CancelNativeCatalogRepair),
                typeof(PreviewNativeConfigurationRepair),
                typeof(CancelNativeLibrarySelection), typeof(GetNativeLibraryEffectiveSettings), typeof(SetNativeImportDefaultOverride), typeof(RefreshNativeLibraryCatalog),
                typeof(PreviewNativeConfiguredItemWrite), typeof(ApproveNativeConfiguredItemWrite), typeof(CancelNativeConfiguredItemWrite),
                typeof(CommitNativeConfiguredItemWrite),
                typeof(PreviewNativeReferenceMigration), typeof(ApproveNativeReferenceMigration), typeof(CancelNativeReferenceMigration),
                typeof(CompleteEmptyNativeReferenceMigration), typeof(GetNativeReferenceMigrationStatus),
                typeof(GetCliProfile), typeof(ListCliProfiles), typeof(ValidateCliProfile), typeof(SaveCliProfile), typeof(GetPlaybackStrategyProposal),
                typeof(ChangePlaybackStrategy), typeof(GetPluginState), typeof(InstallPluginPackage), typeof(SetPluginTrust),
                typeof(SetPluginEnabled), typeof(RemovePlugin), typeof(RestartPluginWorker), typeof(InvokePluginAction),
                typeof(GetPluginPanel), typeof(SubmitPluginPanel), typeof(GetVisualization), typeof(GetVisualizationPreview), typeof(SelectVisualization),
                typeof(GetShortcutBindings), typeof(ResolveContextualShortcut), typeof(AssignShortcut),
                typeof(ResetShortcuts), typeof(SetGlobalPlaybackShortcuts), typeof(GetNativePlaybackSettings), typeof(SaveNativePlaybackSettings),
                typeof(GetRecordingVersionDecision), typeof(SetRecordingMode), typeof(PlayRecordingVersion), typeof(DecideRecordingFallback),
                typeof(GetNativeTrackDetails), typeof(SaveNativeTrackDetails), typeof(SaveTrackDetailsAlbumProfile), typeof(SaveTrackDetailsProfile), typeof(LookupNativeTrackDetailsMetadata),
                typeof(ConfirmTrackDetailsVersion), typeof(SaveTrackDetailsVersionPreference));
            // 2026-11-30: Route explicit library selections for FR-PEERSYNC-001#ac-committed-records.
            directCatalogs = new DirectPeerCatalogDispatcher(primary, store, origin, settings.MusicRoot, nativeDirectCatalogs);
            dispatcher = directCatalogs;
            await directCatalogs.PrimeNativeQueueAsync(playback.SessionId, token).ConfigureAwait(false);
            var initialized = await dispatcher.SendAsync(new InitializePlayback(playback.SessionId), Attempt(), token).ConfigureAwait(false);
            if (initialized is Outcome<PlaybackState>.Cancelled)
                return new Outcome<DesktopStartupState>.Cancelled();
            // 2026-11-30: Recover interrupted shared playlist publications for FR-RECORDS-001#ac-offline.
            await directCatalogs.ReplayPendingPlaylistSavesAsync(playback.SessionId, new(correlationId, origin), async request =>
            {
                var recovered = await session.ReplayQueuePlaylistSavesAsync(playback.SessionId, request, token).ConfigureAwait(false);
                if (recovered is Outcome<PlaybackState>.Success)
                    initialized = recovered;
            }, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            // 2026-11-30: Recover local playlist intents through their normal owners for FR-RECORDS-001#ac-offline.
            if (host is null && nativeStartup is Outcome<NativeLibraryActivation>.Success { Value.Binding: null } &&
                initialized is Outcome<PlaybackState>.Success)
            {
                var request = new RequestContext(correlationId, origin);
                await playlists.ReplayPendingSavesAsync(request, token).ConfigureAwait(false);
                var recovered = await session.ReplayQueuePlaylistSavesAsync(playback.SessionId, request, token).ConfigureAwait(false);
                if (recovered is Outcome<PlaybackState>.Success)
                    initialized = recovered;
                token.ThrowIfCancellationRequested();
            }
            if (presentationScheduler is { } scheduler)
            {
                var initial = (initialized as Outcome<PlaybackState>.Success)?.Value;
                // 2026-11-27: Pass only an OS selection handle to the SCR43 registration surface for FR-RECORDS-001#ac-register.
                var registry = host is null ? null : new RegistryConnection(host.Endpoint, (host.Credentials as OperatingSystemDesktopHostCredentials)?.SelectionToken);
                presentation = await DesktopPresentation.StartAsync(new(dispatcher, scheduler, origin, diagnostics.CreateLogger("Desktop.Presentation")),
                    shell, arrivals, initial, library, origin, token,
                    session, hasMediaHost: media is not null, registry: registry,
                    nativeSourceCatalog: () => catalog.ActiveNativeLocalCatalogId,
                    registeredNativeSelected: () => catalog.HasRegisteredNativeSelection,
                    registeredRatingScope: () => catalog.SelectedRegisteredRatingScope,
                    registeredRatingTrackTitle: catalog.ReadRegisteredRatingTrackTitle, nativeSetupProfileId: store.StoreId,
                    video: new(dispatcher, origin, plugins.Supervisor, store, session,
                        Path.Combine(Path.GetDirectoryName(settings.DatabasePath)!, "video-browser"))).ConfigureAwait(false);
                arrivals = null;
                // 2026-11-27: Resolve the accepted layout before publishing the configured workspace for FR-SETTINGS-001#ac-ui-whitespace.
                Task loadWhitespace = Task.CompletedTask;
                var settingsModel = presentation.Settings;
                await scheduler.PostAsync(() => loadWhitespace = settingsModel.RefreshPreferenceCommand.ExecuteAsync(AppearancePreferences.Whitespace),
                    token).ConfigureAwait(false);
                await loadWhitespace.ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (settingsModel.EffectiveWhitespace is null)
                    return new Outcome<DesktopStartupState>.DependencyFailure("desktop-appearance-unavailable", true);
            }
            var state = new DesktopStartupState(startup, dispatcher, playback.SessionId, initialized, presentation, pluginPackages)
            {
                NativeLibrary = nativeStartup,
                NeedsNativeSelection = indexStandaloneMusic &&
                    nativeStartup is Outcome<NativeLibraryActivation>.Success { Value.Binding: null }
            };
            var pump = audio is IPlaybackMixTarget ? new DesktopPlaybackPump(dispatcher, playback.SessionId, origin, presentation?.Player,
                diagnostics.CreateLogger("Desktop.Playback"), presentation?.Settings, audio as IPlaybackOutputChangeSource) : null;
            var replica = host is null ? null : new DesktopReplicaRefresh(dispatcher, library, origin, presentation?.Replica, ReplayPlaylistsAsync,
                ObserveCatalogRefreshAsync, diagnostics.CreateLogger("Desktop.Replication"));
            var shortcutDispatch = shortcutPlatform is null ? null :
                new DesktopSystemShortcutDispatch(shortcutPlatform, shortcuts, dispatcher, playback.SessionId, origin,
                    presentation?.Player, presentation?.Shortcuts, diagnostics.CreateLogger("Desktop.Shortcuts"));
            active = new(state, dispatcher, playback.SessionId, store, diagnostics, audio, session, pump, replica, plugins, shortcuts, shortcutDispatch,
                directPeers, native);
            RecordStartupEvents(diagnostics, correlationId, reload);
            pump?.Start();
            replica?.Start();
            shortcutDispatch?.Start();
            // 2026-11-27: Connect the SCR12 waveform to live telemetry for FR-PLUGINS-001#ac-visualize.
            plugins.Start(dispatcher, origin, playback.SessionId, visualization, presentation?.Extensions, presentation?.Player);
            return new Outcome<DesktopStartupState>.Success(state);

            // 2026-11-27: Share the feed status between BrowseCatalog and the live Library for FR-LIBRARY-001#ac-offline.
            Task ObserveCatalogRefreshAsync(bool online)
            {
                var next = online ? 1 : 0;
                return isOffline is null && Interlocked.Exchange(ref catalogOnline, next) != next && presentation is { } models
                    ? models.Library.ReceiveCatalogConnectivityAsync(online)
                    : Task.CompletedTask;
            }

            // 2026-11-25: Resume named and queue outboxes through their existing owners for FR-RECORDS-001#ac-offline.
            async Task ReplayPlaylistsAsync(RequestContext request, CancellationToken ct)
            {
                await playlists.ReplayPendingSavesAsync(request, ct).ConfigureAwait(false);
                var recovered = await session.ReplayQueuePlaylistSavesAsync(playback.SessionId, request, ct).ConfigureAwait(false);
                if (state.Presentation is { } models && recovered is Outcome<PlaybackState>.Success { Value: var next })
                    await models.Player.ReceiveAsync(next).ConfigureAwait(false);
            }
        }
        finally
        {
            if (active is null)
            {
                try { arrivals?.Dispose(); }
                finally { await ReleaseAsync(store, diagnostics, audio, session, presentation, plugins, shortcuts, directPeers, native).ConfigureAwait(false); }
            }
        }
    }

    /// <summary>Records accepted settings and cache milestones under the startup attempt's correlation ID.</summary>
    /// <remarks>2026-11-26: Show the STB01 and STB11 readback without logging configuration values for FR-CONFIG-001#ac-logs.</remarks>
    private static void RecordStartupEvents(DiagnosticsLoggerProvider diagnostics, Guid correlationId, bool reload)
    {
        var desktop = diagnostics.CreateLogger("Desktop");
        using var scope = desktop.BeginScope(new DiagnosticScope(correlationId));
        if (reload)
            desktop.LogInformation(new EventId(DesktopDiagnosticEvents.SettingsReloaded, "SettingsReloaded"), "Desktop settings reloaded.");
        else
            desktop.LogInformation(new EventId(DesktopDiagnosticEvents.SettingsResolved, "SettingsResolved"), "Desktop settings resolved.");
        diagnostics.CreateLogger("Catalog").LogInformation(new EventId(DesktopDiagnosticEvents.CatalogOpened, "CatalogOpened"),
            "Local catalog opened.");
    }

    /// <summary>Checkpoints playback and releases the configured workspace when appropriate.</summary>
    /// <remarks>2026-11-26: Clear released activation for FR-CONFIG-001#ac-repair so a subsequent start reads the latest settings.</remarks>
    private async Task<Outcome<PlaybackState?>> StopCoreAsync(CancellationToken token, bool releaseOnFailure)
    {
        if (active is not { } current)
            return new Outcome<PlaybackState?>.Success(null);
        var release = releaseOnFailure;
        try
        {
            await Task.WhenAll(current.Pump?.StopAsync() ?? Task.CompletedTask, current.Replica?.StopAsync() ?? Task.CompletedTask,
                current.ShortcutDispatch?.StopAsync() ?? Task.CompletedTask).ConfigureAwait(false);
            var saved = await current.Dispatcher.SendAsync(new SavePlaybackForRestart(current.SessionId), Attempt(), token).ConfigureAwait(false);
            if (!releaseOnFailure && saved is not Outcome<PlaybackState>.Success)
                return ForwardFailure<PlaybackState, PlaybackState?>(saved);
            // 2026-11-25: Stop an external engine after recording restart eligibility for FR-CLI-001#ac-switch.
            var stopped = await current.Playback.StopExternalPlaybackAsync(current.SessionId, releaseOnFailure ? CancellationToken.None : token)
                .ConfigureAwait(false);
            if (saved is not Outcome<PlaybackState>.Success success)
                return ForwardFailure<PlaybackState, PlaybackState?>(saved);
            if (stopped is not Outcome<PlaybackState>.Success)
                return ForwardFailure<PlaybackState, PlaybackState?>(stopped);
            release = true;
            return new Outcome<PlaybackState?>.Success(success.Value);
        }
        finally
        {
            if (release)
            {
                active = null;
                await bootstrap.ClearActivationAsync().ConfigureAwait(false);
                await ReleaseAsync(current.Store, current.Diagnostics, current.Audio, current.Playback, current.State.Presentation, current.Plugins,
                    current.Shortcuts, current.DirectPeers, current.NativeConfiguration)
                    .ConfigureAwait(false);
            }
            else
            {
                current.Pump?.Start();
                current.Replica?.Start();
                current.ShortcutDispatch?.Start();
            }
        }
    }

    private CommandContext Attempt() => new(new(Guid.NewGuid(), origin), Guid.NewGuid());

    /// <summary>Composes only the active host's opt-in platform without starting a registration.</summary>
    /// <remarks>2026-11-25: Select user32 or the Linux XDG portal for FR-SETTINGS-001#ac-shortcuts.</remarks>
    private static ISystemPlaybackShortcutPlatform? CreateShortcutPlatform()
    {
        if (OperatingSystem.IsWindows())
            return new Win32ShortcutPlatform(new Win32ShortcutApi());
        return OperatingSystem.IsLinux() ? new XdgShortcutPlatform(Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS")) : null;
    }

    private static async ValueTask ReleaseAsync(LiteDbDesktopPlaylistStore store, DiagnosticsLoggerProvider? diagnostics,
        IDesktopPlaybackOutput? audio, PlaybackSessionHandlers? playback, DesktopPresentation? presentation, DesktopPluginMonitor? plugins,
        ShortcutHandlers? shortcuts, DirectPeerWorkspaceHandlers? directPeers, NativeDesktopConfiguration? native)
    {
        try
        {
            try
            {
                await Task.WhenAll(plugins?.DisposeAsync().AsTask() ?? Task.CompletedTask,
                    shortcuts?.DisposeAsync().AsTask() ?? Task.CompletedTask,
                    directPeers?.DisposeAsync().AsTask() ?? Task.CompletedTask).ConfigureAwait(false);
            }
            finally
            {
                if (presentation is not null)
                    await presentation.StopAsync().ConfigureAwait(false);
            }
        }
        finally
        {
            try { playback?.CloseExternalPlayback(); }
            finally
            {
                try { audio?.Dispose(); }
                finally
                {
                    try { diagnostics?.Dispose(); }
                    finally
                    {
                        native?.Dispose();
                        store.Dispose();
                    }
                }
            }
        }
    }

    private static Outcome<TTo> ForwardFailure<TFrom, TTo>(Outcome<TFrom> result) => result switch
    {
        Outcome<TFrom>.Invalid invalid => new Outcome<TTo>.Invalid(invalid.Issues),
        Outcome<TFrom>.Conflict conflict => new Outcome<TTo>.Conflict(conflict.Code, conflict.ActualRevision),
        Outcome<TFrom>.Cancelled => new Outcome<TTo>.Cancelled(),
        Outcome<TFrom>.DependencyFailure failure => new Outcome<TTo>.DependencyFailure(failure.Code, failure.Retryable),
        _ => throw new InvalidOperationException("Forward only a failed result.")
    };

    private sealed record ActiveDesktop(DesktopStartupState State, IRequestDispatcher Dispatcher, Guid SessionId,
        LiteDbDesktopPlaylistStore Store, DiagnosticsLoggerProvider Diagnostics, IDesktopPlaybackOutput Audio, PlaybackSessionHandlers Playback, DesktopPlaybackPump? Pump,
        DesktopReplicaRefresh? Replica, DesktopPluginMonitor Plugins, ShortcutHandlers Shortcuts, DesktopSystemShortcutDispatch? ShortcutDispatch,
        DirectPeerWorkspaceHandlers DirectPeers, NativeDesktopConfiguration NativeConfiguration);
}
