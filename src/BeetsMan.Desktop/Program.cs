using System.Security.Cryptography;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using BeetsMan.Desktop.Adapters.Configuration;
using BeetsMan.Desktop.Adapters.Host;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.MetadataProviders;
using BeetsMan.Desktop.Application.NativeIntake;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using BeetsMan.Native;

namespace BeetsMan.Desktop;

/// <summary>Starts the native Beets Man desktop in its per-user profile.</summary>
/// <remarks>2026-11-26: Launch the approved first-run and Library views for FR-CONFIG-001#ac-defaults and FR-LIBRARY-001#ac-browse.</remarks>
internal static class Program
{
    /// <summary>Runs the platform lifetime until the desktop has checkpointed playback and released its resources.</summary>
    /// <remarks>2026-11-26: Preserve startup and process exception receipts for FR-CONFIG-001#ac-logs.</remarks>
    /// <remarks>2026-12-03: Probe the Wayland compositor and retain X11 as a fallback for FR-CONFIG-001#ac-defaults.</remarks>
    [STAThread]
    public static int Main(string[] args)
    {
        if (args is [NativeLibraryProcessClient.WorkerArgument])
            return NativeLibraryWorker.RunAsync(Console.OpenStandardInput(), Console.OpenStandardOutput(), CancellationToken.None)
                .GetAwaiter().GetResult();

        var faults = new DesktopLifetimeFaults();
        DiagnosticsLoggerProvider? earlyDiagnostics = null;
        try
        {
            var defaults = DesktopApp.ResolveDefaults();
            if (defaults.RollingLog is { } log)
            {
                earlyDiagnostics = new(defaults with { RollingLog = log with { Directory = Path.Combine(log.Directory, "startup") } });
                faults.SetFallback(earlyDiagnostics.CreateLogger("Desktop.Lifetime"));
            }
            var builder = AppBuilder.Configure(() => new DesktopApp(faults, defaults)).UsePlatformDetect();
            if (UsesWayland(OperatingSystem.IsLinux(), Environment.GetEnvironmentVariable("XDG_SESSION_TYPE"),
                Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
            {
                builder.UseWaylandWithFallback();
                if (UsesSoftwareWayland(Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP"), File.Exists("/proc/driver/nvidia/version")))
                    builder.With(new WaylandPlatformOptions { GlProfiles = [] });
            }
            return builder.StartWithClassicDesktopLifetime(args, ShutdownMode.OnExplicitShutdown);
        }
        catch (Exception error)
        {
            faults.Report(DesktopFaults.Process, error, fatal: true);
            return 1;
        }
        finally
        {
            faults.Dispose();
            earlyDiagnostics?.Dispose();
        }
    }

    /// <summary>Probes native Wayland in Linux Wayland sessions that declare a compositor display.</summary>
    /// <remarks>2026-11-26: Launch on Omarchy without requiring a live XWayland server for FR-CONFIG-001#ac-defaults.</remarks>
    internal static bool UsesWayland(bool linux, string? session, string? display) =>
        linux && session == "wayland" && !string.IsNullOrWhiteSpace(display);

    /// <summary>Uses Avalonia's shared-memory framebuffer for the Hyprland and NVIDIA rendering combination.</summary>
    /// <remarks>2026-11-26: Prevent a clipped initial frame on Omarchy for FR-CONFIG-001#ac-defaults.</remarks>
    internal static bool UsesSoftwareWayland(string? desktop, bool nvidiaDriver) => nvidiaDriver &&
        desktop?.Split(':').Contains("Hyprland", StringComparer.OrdinalIgnoreCase) == true;
}

/// <summary>Owns the native window and the configured desktop's asynchronous lifetime.</summary>
/// <remarks>2026-11-26: Connect setup, the active Library and orderly closing for FR-CONFIG-001#ac-repair and FR-PLAYER-001#ac-resume-playback-after-restart.</remarks>
/// <remarks>2026-11-28: Accept a caller-owned host binding in native fixtures for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
internal sealed class DesktopApp(DesktopLifetimeFaults faults, BootstrapSettings defaults,
    Func<DesktopHostProfile, IImportSourcePicker, DesktopHostBinding>? bindHost = null,
    IEnumerable<IMetadataNetworkProvider>? metadataProviders = null) : Avalonia.Application
{
    private const string DesktopId = "io.github.sharpninja.BeetsMan";
    private DesktopStartup? workspace;
    private bool closing;

    /// <inheritdoc />
    public override void Initialize()
    {
        Name = "Beets Man";
        DesktopTheme.Apply(this);
    }

    /// <inheritdoc />
    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            faults.Attach(Dispatcher.UIThread, () => workspace?.ActiveWorkspace?.Presentation?.Services.Logger,
                () => !closing && desktop.MainWindow?.IsVisible == true);
            DesktopHostProfile? registered;
            try { registered = DesktopHostProfile.Read(defaults.SettingsPath); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                faults.Report(DesktopFaults.Startup, error);
                desktop.MainWindow = ConnectionRepairWindow(desktop);
                WaylandProperties.SetAppId(desktop.MainWindow, DesktopId);
                base.OnFrameworkInitializationCompleted();
                return;
            }
            var picker = new AvaloniaImportSourcePicker(() => desktop.MainWindow);
            var host = registered is null ? null : bindHost?.Invoke(registered, picker) ??
                BindRegisteredHost(registered, new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }), picker);
            var startup = CreateBoundStartup(defaults, registered, host, metadataProviders, picker);
            workspace = startup;
            var window = new DesktopWindow(startup, active => CreateWorkspace(active, startup.ActiveWorkspace?.PluginPackages,
                startup.ActiveWorkspace?.Bootstrap.Effective, registered?.Endpoint.Host),
                error => faults.Report(DesktopFaults.Startup, error));
            WaylandProperties.SetAppId(window, DesktopId);
            window.Closing += CloseAsync;
            desktop.MainWindow = window;

            async void CloseAsync(object? sender, WindowClosingEventArgs args)
            {
                args.Cancel = true;
                if (closing)
                    return;
                closing = true;
                using var wait = new Cursor(StandardCursorType.Wait);
                window.Cursor = wait;
                if (window.Content is Control content)
                    content.IsEnabled = false;
                var exitCode = 0;
                try { await startup.DisposeAsync(); }
                catch (Exception error) when (DesktopFaults.IsRecoverable(error))
                {
                    faults.Report(DesktopFaults.Shutdown, error);
                    exitCode = 1;
                }
                finally
                {
                    window.Closing -= CloseAsync;
                    window.Cursor = null;
                    host?.Client.Dispose();
                    desktop.Shutdown(exitCode);
                }
            }
        }
        base.OnFrameworkInitializationCompleted();
    }

    /// <summary>Opens the initial catalog view from the active workspace rather than the pre-bootstrap dispatcher.</summary>
    /// <remarks>2026-11-26: Bind the workspace's existing CLI and Settings owners for FR-CLI-001#ac-profiles and ac-switch.</remarks>
    internal static Control CreateWorkspace(DesktopPresentation presentation) => CreateWorkspace(presentation, null, null, null);

    /// <summary>Builds the native workspace with the current bootstrap result's local package intake.</summary>
    /// <remarks>2026-11-26: Send local file selections to the active package store for FR-PLUGINS-001#ac-manage.</remarks>
    /// <remarks>2026-11-26: Supply the existing shortcut command owner to SCR32 for FR-SETTINGS-001#ac-shortcuts.</remarks>
    /// <remarks>2026-11-26: Supply the effective desktop paths to SCR29 for FR-CONFIG-001#ac-defaults.</remarks>
    /// <remarks>2026-11-26: Bind the registered host's guided import owner for FR-BEETS-001#ac-import.</remarks>
    /// <remarks>2026-11-27: Compose SCR04 from the window's existing Action Error owner for FR-DISPATCH-001#ac-update.</remarks>
    /// <remarks>2026-11-27: Compose the registered instances controls under Sync for FR-RECORDS-001#ac-register.</remarks>
    /// <remarks>2026-11-27: Mount the workspace at the accepted whitespace and project subsequent settings changes for FR-SETTINGS-001#ac-ui-whitespace.</remarks>
    /// <remarks>2026-11-28: Share the normal composition with the full Settings layout observations for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    /// <remarks>2026-11-30: Mount standalone Direct Sync for FR-PEERSYNC-001#ac-discovery and ac-mutual-agreement.</remarks>
    internal static Control CreateWorkspace(DesktopPresentation presentation, LocalPluginPackages? pluginPackages, BootstrapSettings? storage, string? hostName)
    {
        ApplyWhitespace();
        var sync = new SyncWorkspaceView(presentation.Sync, presentation.SyncList, presentation.DeviceExport, presentation.HasMediaHost);
        var directSync = new DirectPeerSyncView(presentation.DirectPeerSync, presentation.Shell, presentation.Services.Logger);
        var view = new LibraryView(presentation.Library, presentation.PlaylistDraft, sync, presentation.Shell, presentation.Player,
            presentation.Queue, presentation.LibraryBatch, presentation.Settings, presentation.Extensions, presentation.CliPlayback,
            presentation.Diagnostics, pluginPackages is null ? null : owner => PluginsView.ChoosePackageAsync(owner, pluginPackages),
            presentation.Shortcuts, storage, hasHost: hostName is not null, importHost: hostName is null ? null : presentation.HostLibrary,
            hostName: hostName, tagEditor: hostName is null ? null : presentation.TagEdit, actionError: presentation.ActionError,
            replica: presentation.Replica, registry: presentation.Registry, directSync: directSync,
            maintenanceHost: presentation.HostLibrary, mediaJobs: presentation.MediaJobs, mediaImportTarget: presentation.CurrentMediaImportTarget,
            mediaLogger: presentation.Services.Logger, nativeLibraryModel: presentation.NativeLibrary, nativeIntakeModel: presentation.NativeIntake,
            trackDetailsModel: presentation.TrackDetails, video: presentation.Video,
            selectBundledVideo: pluginPackages is null || !File.Exists(Path.Combine(AppContext.BaseDirectory, "BeetsMan.YouTube.zip")) ? null :
                () => pluginPackages.SelectPackage(Path.Combine(AppContext.BaseDirectory, "BeetsMan.YouTube.zip")));
        view.AttachedToVisualTree += (_, _) =>
        {
            ApplyWhitespace();
            presentation.Settings.PropertyChanged += WhitespaceChanged;
        };
        view.DetachedFromVisualTree += (_, _) => presentation.Settings.PropertyChanged -= WhitespaceChanged;
        view.Loaded += async (_, _) => await Task.WhenAll(view.OpenAsync(),
            presentation.Settings.RefreshPreferenceCommand.ExecuteAsync(AppearancePreferences.Theme));
        var lastReplicaCursor = presentation.Replica.State?.Cursor ?? 0;
        void WhitespaceChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(SettingsViewModel.EffectiveWhitespace))
                ApplyWhitespace();
        }
        void ApplyWhitespace() => DesktopSpacing.Apply((presentation.Settings.EffectiveWhitespace?.Value as PreferenceValue.Text)?.Value);
        void ReplicaChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
        {
            if (args.PropertyName != nameof(ReplicaViewModel.State) || presentation.Replica.State is not { } state ||
                state.SnapshotRequired || state.Cursor <= lastReplicaCursor)
                return;
            lastReplicaCursor = state.Cursor;
            if (presentation.Library.LoadMusicPlaylistsCommand.CanExecute(null))
                presentation.Library.LoadMusicPlaylistsCommand.Execute(null);
        }
        view.AttachedToVisualTree += (_, _) => presentation.Replica.PropertyChanged += ReplicaChanged;
        view.DetachedFromVisualTree += (_, _) => presentation.Replica.PropertyChanged -= ReplicaChanged;
        return view;
    }

    /// <summary>Resolves the existing per-user profile paths for the native entry point.</summary>
    internal static BootstrapSettings ResolveDefaults()
    {
        var data = Path.Combine(Folder(Environment.SpecialFolder.LocalApplicationData), "beets-man");
        var config = Path.Combine(Folder(Environment.SpecialFolder.ApplicationData), "beets-man");
        var music = Folder(Environment.SpecialFolder.MyMusic);
        if (!Path.IsPathFullyQualified(music))
            music = Path.Combine(Folder(Environment.SpecialFolder.UserProfile), "Music");
        return JsonBootstrapFile.ResolveDefaults(data, music) with { SettingsPath = Path.Combine(config, "appsettings.json") };
    }

    /// <summary>Uses the provisioned host scope when available and keeps standalone identities stable on restart.</summary>
    /// <remarks>2026-11-26: Share the native launch with FR-FILESYNC-001#ac-playlist-drop and FR-PLAYER-001#ac-resume-playback-after-restart.</remarks>
    /// <remarks>2026-11-26: Discover standalone audio under the configured root for FR-STARTUP-001#ac-local-index.</remarks>
    /// <remarks>2026-11-26: Use the native owning window as the SCR36 picker for FR-BEETS-001#ac-import.</remarks>
    internal static DesktopStartup CreateStartup(BootstrapSettings defaults, DesktopHostProfile? registered, HttpClient? http,
        IImportSourcePicker? importPicker = null) =>
        CreateBoundStartup(defaults, registered, registered is null ? null : BindRegisteredHost(registered, http!, importPicker));

    /// <summary>Creates the provisioned production transport using the existing OS credential reference.</summary>
    private static DesktopHostBinding BindRegisteredHost(DesktopHostProfile profile, HttpClient http, IImportSourcePicker? picker) =>
        new(profile.Endpoint, http,
            new OperatingSystemDesktopHostCredentials(profile.LibraryId, profile.InstanceId, profile.CredentialReference), picker);

    /// <summary>Creates the same desktop composition for provisioned and standalone native launches.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag supplies the same native source picker for both startup modes.</remarks>
    private static DesktopStartup CreateBoundStartup(BootstrapSettings defaults, DesktopHostProfile? registered, DesktopHostBinding? host,
        IEnumerable<IMetadataNetworkProvider>? metadataProviders = null, INativeImportSourcePicker? nativeImportPicker = null)
    {
        if (registered is not null)
            return new(defaults, registered.SharedRoots, registered.LibraryId, registered.InstanceId,
                host: host, presentationScheduler: new AvaloniaUiScheduler(), metadataProviders: metadataProviders, nativeImportPicker: nativeImportPicker);
        var profile = OperatingSystem.IsWindows() ? defaults.SettingsPath.ToUpperInvariant() : defaults.SettingsPath;
        return new(defaults, [], LocalIdentity(profile, "library"), LocalIdentity(profile, "desktop"),
            presentationScheduler: new AvaloniaUiScheduler(), indexStandaloneMusic: true, metadataProviders: metadataProviders,
            nativeImportPicker: nativeImportPicker);
    }

    /// <summary>Displays a repair action when a provisioned connection cannot be opened.</summary>
    private static Window ConnectionRepairWindow(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var window = new Window
        {
            Title = "Beets Man",
            Icon = StartupSplash.CreateWindowIcon(),
            Width = 500,
            Height = 180,
            Content = new TextBlock
            {
                Margin = new Thickness(24),
                TextWrapping = TextWrapping.Wrap,
                Text = "Check host-connection.json beside appsettings.json and restart Beets Man."
            }
        };
        window.Closed += (_, _) => desktop.Shutdown();
        return window;
    }

    private static string Folder(Environment.SpecialFolder folder) => Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify);

    private static Guid LocalIdentity(string profile, string scope)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"Beets Man local {scope}/{profile}"));
        return new Guid(bytes.AsSpan(0, 16));
    }
}
