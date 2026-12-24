using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Desktop.Presentation;

namespace BeetsMan.Desktop.Views;

/// <summary>Hosts first-run setup until the current desktop owns a ready workspace.</summary>
/// <remarks>2026-11-26: Bind the STB01 handoff and existing configuration retry to FR-CONFIG-001#ac-defaults, ac-overrides and ac-repair.</remarks>
/// <remarks>2026-11-27: Bind app-owned spacing to the accepted layout for TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout.</remarks>
internal sealed class DesktopWindow : Window
{
    private readonly DesktopStartup startup;
    private readonly Func<DesktopPresentation, Control> createWorkspace;
    private readonly BootstrapViewModel configuration;
    private readonly Action<Exception> reportFailure;
    private readonly WaitCursorConverter startupCursor = new();
    private readonly CancellationTokenSource lifetime = new();
    private Task workspaceHandoff = Task.CompletedTask;
    private bool closed;
    private bool workspaceShown;
    private bool recoveryShown;
    private bool wasRepairing;

    /// <summary>Gets the handoff task for the window's asynchronous startup.</summary>
    /// <remarks>2026-11-26: Allow FR-STARTUP-001#ac-branding to render before setup loads.</remarks>
    internal Task StartupReady { get; private set; } = Task.CompletedTask;

    /// <summary>Gets the native window's startup owner and its activated workspace.</summary>
    /// <remarks>2026-11-28: Give the native Settings fixture access to the existing activation for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    internal DesktopStartup Startup => startup;

    /// <summary>Provides an optional terminal picker for native setup in this desktop window.</summary>
    /// <remarks>2026-12-05: TEST-NATIVELIBRARY-001 exercises the actual Configure and Browse actions without OS dialog input.</remarks>
    internal Func<string, Task<string?>>? NativeSetupFilePicker { get; }

    /// <summary>Constructs the window with the current bootstrap owner and the active-workspace view factory.</summary>
    internal DesktopWindow(DesktopStartup startup, Func<DesktopPresentation, Control> createWorkspace, Action<Exception>? reportFailure = null,
        Func<Uri, Task<bool>>? repositoryLauncher = null, Func<string, Task<string?>>? nativeSetupFilePicker = null)
    {
        this.startup = startup;
        this.createWorkspace = createWorkspace;
        this.reportFailure = reportFailure ?? (error => DesktopFaults.Report(startup.FaultLogger, DesktopFaults.Startup, error));
        configuration = startup.Setup?.Configuration ?? throw new ArgumentException("Desktop startup requires a UI scheduler.", nameof(startup));
        Title = "Beets Man";
        Width = 1280;
        Height = 800;
        MinWidth = 700;
        MinHeight = 480;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Icon = StartupSplash.CreateWindowIcon();
        NativeSetupFilePicker = nativeSetupFilePicker;
        Content = new StartupSplash(repositoryLauncher, this.reportFailure);
        configuration.PropertyChanged += ConfigurationChanged;
    }

    /// <summary>Reads the local setup state and activates already-configured desktops on open.</summary>
    /// <remarks>2026-11-26: Keep FR-STARTUP-001#ac-branding visible until setup, recovery or the workspace is ready.</remarks>
    protected override async void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        Cursor = (Cursor?)startupCursor.Convert(true, typeof(Cursor), null, System.Globalization.CultureInfo.InvariantCulture);
        StartupReady = OpenAsync();
        await StartupReady;
    }

    /// <summary>Loads setup and prepares its destination after the splash can render.</summary>
    /// <remarks>2026-11-26: Open the activated catalog even when its settings match the original probe for FR-CONFIG-001#ac-repair.</remarks>
    private async Task OpenAsync()
    {
        try
        {
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.Background);
            if (closed)
                return;
            await configuration.LoadCommand.ExecuteAsync(null);
            if (!closed && configuration.State?.Status == BootstrapStatus.Ready && startup.ActiveWorkspace is null)
                await configuration.RetryCommand.ExecuteAsync(null);
            TryOpenWorkspace();
            await workspaceHandoff;
            if (!closed && !workspaceShown && !recoveryShown)
                Content = new StartupView(configuration);
        }
        catch (Exception error) when (DesktopFaults.IsRecoverable(error))
        {
            ShowRecovery(error);
        }
        finally
        {
            ClearValue(CursorProperty);
            startupCursor.Dispose();
        }
    }

    /// <summary>Cancels view-owned commands and detaches the window from the bootstrap projection.</summary>
    protected override void OnClosed(EventArgs e)
    {
        closed = true;
        lifetime.Cancel();
        lifetime.Dispose();
        configuration.PropertyChanged -= ConfigurationChanged;
        configuration.LoadCommand.Cancel();
        configuration.RetryCommand.Cancel();
        configuration.UseDefaultsCommand.Cancel();
        configuration.ApplyLocationsCommand.Cancel();
        configuration.OpenConfigurationCommand.Cancel();
        base.OnClosed(e);
    }

    /// <summary>Replaces setup once, after activation has supplied the same window's workspace.</summary>
    /// <remarks>2026-11-26: A successful setup command can activate the workspace without changing the configuration snapshot for FR-CONFIG-001#ac-repair.</remarks>
    private void ConfigurationChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (closed || workspaceShown)
            return;
        if (args.PropertyName == nameof(BootstrapViewModel.State))
            wasRepairing |= configuration.State?.Status == BootstrapStatus.RepairRequired;
        else if (args.PropertyName != nameof(BootstrapViewModel.IsWriting) || configuration.IsWriting)
            return;
        TryOpenWorkspace();
    }

    /// <summary>Uses the completed desktop activation as the source of truth for leaving setup.</summary>
    /// <remarks>2026-11-26: Preserve the explicit retry for a failed view handoff for FR-CONFIG-001#ac-repair.</remarks>
    private void TryOpenWorkspace()
    {
        if (!closed && !workspaceShown && !recoveryShown && startup.ActiveWorkspace?.Presentation is { } active)
            OpenWorkspace(active);
    }

    private void OpenWorkspace(DesktopPresentation active)
    {
        try
        {
            workspaceShown = true;
            workspaceHandoff = DisplayWorkspaceAsync(active, lifetime.Token);
        }
        catch (Exception error) when (DesktopFaults.IsRecoverable(error))
        {
            ShowRecovery(error);
        }
    }

    /// <summary>Completes the startup destination while the splash remains visible, then reveals the real workspace.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-startup-experience avoids a transient Library view when startup requires repair.</remarks>
    private async Task DisplayWorkspaceAsync(DesktopPresentation active, CancellationToken token)
    {
        try
        {
            if (!wasRepairing && startup.ActiveWorkspace is { } state)
                await OpenNativeStartupDestinationAsync(active, state, token);
            if (closed || token.IsCancellationRequested)
                return;
            Content = createWorkspace(active);
            if (wasRepairing)
                active.Shell.NavigateCommand.Execute(new WorkspaceRoute(Workspace.Diagnostics));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error) when (DesktopFaults.IsRecoverable(error))
        {
            workspaceShown = false;
            ShowRecovery(error);
        }
    }

    /// <summary>Opens the existing Library Settings destination when this window's local native profile still needs setup or recovery.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-startup-experience and ac-legacy-selection preserve explicit native selection and both recoverable startup paths.</remarks>
    private async Task OpenNativeStartupDestinationAsync(DesktopPresentation active, DesktopStartupState state, CancellationToken token)
    {
        var native = (state.NativeLibrary as Outcome<NativeLibraryActivation>.Success)?.Value;
        var failure = (state.NativeLibrary as Outcome<NativeLibraryActivation>.DependencyFailure)?.Code;
        var recovery = native?.RequiresMigration == true || failure == "native-catalog-unavailable" ||
            NativeConfigurationRepairErrors.IsRepairable(failure);
        if (!recovery && !state.NeedsNativeSelection)
            return;
        if ((recovery && !await active.Settings.BeginNativeStartupRecoveryAsync(native, failure, token)) || token.IsCancellationRequested)
            return;
        if (active.Shell.State?.Route.Workspace == Workspace.Library)
            await active.Shell.NavigateCommand.ExecuteAsync(new WorkspaceRoute(Workspace.LibrarySettings));
    }

    /// <summary>Lets the user reopen the active workspace or return to local setup after a recoverable startup exception.</summary>
    /// <remarks>2026-11-26: Keep a visible recovery path for FR-CONFIG-001#ac-repair.</remarks>
    private void ShowRecovery(Exception error)
    {
        reportFailure(error);
        if (closed)
            return;
        recoveryShown = true;
        var retry = new Button { Content = "Retry opening Beets Man" };
        AutomationProperties.SetAutomationId(retry, "Startup.RetryWorkspace");
        retry.Click += (_, _) =>
        {
            if (startup.ActiveWorkspace?.Presentation is { } active)
                OpenWorkspace(active);
            else
                Content = new StartupView(configuration);
        };
        Content = new StackPanel { Children =
            { new TextBlock { Text = "Beets Man could not open the workspace." }, retry } }.WithSpacing(margin: new Thickness(24), gap: 12);
    }
}
