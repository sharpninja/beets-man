using System.ComponentModel;
using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Views;

/// <summary>Presents the host's desktop roster, this desktop's enrollment, and reviewed peer revocation.</summary>
/// <remarks>2026-11-27: Bind SCR42, SCR43 and SCR44 for FR-RECORDS-001#ac-register and FR-DISPATCH-001#ac-wait-pointer.</remarks>
/// <remarks>2026-11-27: Bind app-owned spacing to the accepted layout for TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout.</remarks>
internal sealed class RegisteredInstancesPanel : StackPanel
{
    private const string RegisterGlyph = "M 7,0 A 3.5,3.5 0 1 1 7,7 A 3.5,3.5 0 0 1 7,0 Z M 0,14 V 12 A 7,4 0 0 1 14,12 V 14 Z";
    private const string RevokeGlyph = "F0 M 7.5,0 A 7.5,7.5 0 1 0 7.5,15 A 7.5,7.5 0 0 0 7.5,0 Z M 2.5,7.5 A 5,5 0 0 1 10.2,3.3 L 3.3,10.2 Z M 4.8,11.7 L 11.7,4.8 A 5,5 0 0 1 4.8,11.7 Z";
    private readonly ReplicaViewModel model;
    private readonly ShellViewModel shell;
    private readonly RegistryConnection connection;
    private readonly RegisteredNativeReplicaPanel nativeReplicas;
    private readonly DataGrid roster = Named(new DataGrid { AutoGenerateColumns = false, IsReadOnly = true,
        SelectionMode = DataGridSelectionMode.Single, CanUserSortColumns = true, CanUserResizeColumns = true,
        MaxHeight = 380, MinHeight = 108 }, "Instances.Roster");
    private readonly MusicGridColumnLayout<RegisteredInstance> columnLayout;
    private readonly TextBlock selectedName = Heading(null, 18);
    private readonly TextBlock selectedDetails = Text(null);
    private readonly TextBlock status = Named(Text(null), "Instances.Status");
    private readonly TextBox name = Named(new TextBox { MaxLength = 100 }, "Instances.Register.Name");
    private readonly TextBlock registrationFeedback = Named(Text(null), "Instances.Register.Feedback");
    private readonly TextBlock revocationFeedback = Named(Text(null), "Instances.Revoke.Feedback");
    private readonly TextBlock revocationTarget = Named(Text(null), "Instances.Revoke.Target");
    private readonly Button openRegister;
    private readonly Button openRevoke;
    private readonly Button register;
    private readonly Button revoke;
    private readonly Button cancelRegistration;
    private readonly Button cancelRevocation;
    private RegisteredInstancesSnapshot? displayed;
    private RegisteredInstance? reviewed;
    private Guid? reviewedOverlay;
    private RegistrationDraft? attemptedDraft;
    private Cursor? wait;
    private bool busy;

    /// <summary>Builds the roster and shared shell overlays using only the configured host identity.</summary>
    internal RegisteredInstancesPanel(ReplicaViewModel model, ShellViewModel shell, RegistryConnection connection)
    {
        this.model = model;
        this.shell = shell;
        this.connection = connection;
        nativeReplicas = new RegisteredNativeReplicaPanel(model, connection);
        columnLayout = new(roster);
        IsVisible = false;
        this.WithSpacing(gap: 12);
        openRegister = Action("Register this desktop", "SCR42.C01", RegisterGlyph, OpenRegistrationAsync);
        openRevoke = Action("Revoke instance", "SCR42.C02", RevokeGlyph, OpenRevocationAsync);
        register = Action("Register instance", "SCR43.C01", SettingsView.CheckGlyph, RegisterAsync);
        revoke = Action("Confirm revocation", "SCR44.C01", RevokeGlyph, RevokeAsync);
        cancelRegistration = Action("Cancel registration", "SCR43.C02", CliPlaybackPanel.CloseGlyph, CancelAsync);
        cancelRevocation = Action("Cancel revocation", "SCR44.C02", CliPlaybackPanel.CloseGlyph, CancelAsync);
        var heading = new DockPanel { LastChildFill = true, Children = { openRegister, Heading("Registered instances", 28) } };
        DockPanel.SetDock(openRegister, Dock.Right);
        Column("Desktop", nameof(RegisteredInstance.Name), row => row.Name, 1.4, 7);
        Column("Instance ID", nameof(RegisteredInstance.InstanceId), row => row.InstanceId.ToString(), 2.4, 11);
        Column("Last seen", nameof(RegisteredInstance.LastSeenUtc), Seen, 1.2, 5.5);
        Column("Role", nameof(RegisteredInstance.Role), row => row.Role.ToString(), 0.8, 4.5);
        Column("Access", nameof(RegisteredInstance.Revoked), row => row.Revoked ? "Revoked" : "Active", 0.8, 4.5);
        var selection = new DockPanel { LastChildFill = true, Children = { openRevoke, Panel(selectedName, selectedDetails) } };
        DockPanel.SetDock(openRevoke, Dock.Right);
        Children.AddRange([nativeReplicas, heading, Text($"Desktop access to {connection.Endpoint.Host}"), roster, selection, status]);

        var host = Named(Text(connection.Endpoint.AbsoluteUri), "Instances.Register.Host");
        var credential = Named(Text(connection.CredentialSelection.HasValue ? "••••••••" : "No credential is provisioned"), "Instances.Register.Credential");
        AutomationProperties.SetName(name, "Desktop name");
        RegistrationDialog = Dialog("Instances.Register.Dialog", Panel(Heading("Register Instance", 24),
            Text("Register this desktop to sync with its configured library host."), Panel(Heading("Host address", 14), host),
            Panel(Heading("Desktop name", 14), name), Panel(Heading("Credential", 14), credential),
            Text("The credential stays in the operating system’s credential store."), registrationFeedback, Actions(cancelRegistration, register)));
        RevocationDialog = Dialog("Instances.Revoke.Dialog", Panel(Heading("Revoke Instance", 24), revocationTarget,
            Heading("Future requests will be rejected", 16), Text("This desktop will lose access to the host catalog, sync, and notifications."),
            Text("The host retains previously committed listening records."), revocationFeedback, Actions(cancelRevocation, revoke)));

        name.TextChanged += (_, _) => Project();
        roster.SelectionChanged += (_, _) => ProjectSelection();
        AttachedToVisualTree += (_, _) =>
        {
            model.PropertyChanged += StateChanged;
            shell.PropertyChanged += StateChanged;
            model.LoadInstancesCommand.CanExecuteChanged += LoadChanged;
            Project();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            model.PropertyChanged -= StateChanged;
            shell.PropertyChanged -= StateChanged;
            model.LoadInstancesCommand.CanExecuteChanged -= LoadChanged;
            SetWait(false);
        };
        Project();
    }

    /// <summary>Gets the window-owned registration and revocation overlays.</summary>
    internal Border RegistrationDialog { get; }
    internal Border RevocationDialog { get; }

    /// <summary>Loads an authenticated roster when the Instances tab is opened.</summary>
    internal void SetActive(bool active)
    {
        IsVisible = active;
        if (active && model.LoadInstancesCommand.CanExecute(null))
            model.LoadInstancesCommand.Execute(null);
        if (active && model.LoadNativeEnrollmentsCommand.CanExecute(null))
            model.LoadNativeEnrollmentsCommand.Execute(null);
    }

    /// <summary>Starts a clean registration form for the current provisioned desktop.</summary>
    private async Task OpenRegistrationAsync()
    {
        if (!CanRegister() || shell.State is not { Overlays.IsEmpty: true })
            return;
        model.ClearReviewFeedback();
        attemptedDraft = null;
        name.Text = null;
        await model.OpenRegistrationCommand.ExecuteAsync(null);
        if (Overlay<OverlayIntent.RegisterInstance>() is not null)
            name.Focus();
    }

    /// <summary>Opens review against the exact selected roster entry and approved registry revision.</summary>
    private async Task OpenRevocationAsync()
    {
        if (busy || roster.SelectedItem is not RegisteredInstance selected || !model.CanReviewRevocation(selected.InstanceId) ||
            shell.State is not { Overlays.IsEmpty: true })
            return;
        model.ClearReviewFeedback();
        reviewed = selected;
        reviewedOverlay = null;
        await model.OpenRevocationCommand.ExecuteAsync(selected.InstanceId);
    }

    /// <summary>Sends the reviewed name and opaque credential handle through the existing registration command.</summary>
    private async Task RegisterAsync()
    {
        if (Overlay<OverlayIntent.RegisterInstance>() is not { } active || !register.IsEnabled ||
            connection.CredentialSelection is not { } credential)
            return;
        var prior = model.Registration;
        var draft = new RegistrationDraft(name.Text!.Trim(), connection.Endpoint, credential);
        var retry = attemptedDraft == draft ? model.Failure?.Retry : null;
        attemptedDraft = draft;
        await RunAsync(active, retry is null ? () => model.RegisterCommand.ExecuteAsync(draft) : () => retry(CancellationToken.None),
            () => !ReferenceEquals(prior, model.Registration) && model.Registration?.Instance.InstanceId == model.InstanceId);
    }

    /// <summary>Commits only the peer in the current explicit revocation overlay.</summary>
    private async Task RevokeAsync()
    {
        if (Overlay<OverlayIntent.RevokeInstance>() is not { Intent: OverlayIntent.RevokeInstance intent } active || !revoke.IsEnabled)
            return;
        var retry = reviewedOverlay == active.OverlayId ? model.Failure?.Retry : null;
        reviewedOverlay = active.OverlayId;
        await RunAsync(active, retry is null ? () => model.RevokeCommand.ExecuteAsync(intent.InstanceId) : () => retry(CancellationToken.None),
            () => model.Instances?.Instances.Any(row => row.InstanceId == intent.InstanceId && row.Revoked) == true);
    }

    /// <summary>Closes the same overlay after its specific host acknowledgment.</summary>
    private async Task RunAsync(OverlayState active, Func<Task> execute, Func<bool> accepted)
    {
        busy = true;
        Project();
        try
        {
            await execute();
            if (accepted() && shell.CanClose(active.OverlayId))
                await shell.CloseDialogCommand.ExecuteAsync(active.OverlayId);
        }
        finally { busy = false; Project(); }
    }

    /// <summary>Dismisses the review. After a conflict, reloads the roster for any later review.</summary>
    private async Task CancelAsync()
    {
        if (busy || (Overlay<OverlayIntent.RegisterInstance>() ?? Overlay<OverlayIntent.RevokeInstance>()) is not { } active)
            return;
        var refresh = model.Failure is { Kind: PresentationFailureKind.Conflict };
        await shell.CancelDialogCommand.ExecuteAsync(active.OverlayId);
        if (shell.State?.Overlays.Any(overlay => overlay.OverlayId == active.OverlayId) == false)
        {
            model.ClearReviewFeedback();
            if (refresh && model.LoadInstancesCommand.CanExecute(null))
                await model.LoadInstancesCommand.ExecuteAsync(null);
        }
    }

    /// <summary>Updates rows by exact instance ID and updates only the current review.</summary>
    private void Project()
    {
        var incoming = model.Instances;
        if (!ReferenceEquals(displayed, incoming))
        {
            var previous = (roster.SelectedItem as RegisteredInstance)?.InstanceId;
            displayed = incoming;
            roster.ItemsSource = incoming?.Instances;
            if (incoming is not null)
                roster.SelectedItem = incoming.Instances.FirstOrDefault(row => row.InstanceId == (previous ?? model.InstanceId));
        }
        var registration = Overlay<OverlayIntent.RegisterInstance>();
        var revocation = Overlay<OverlayIntent.RevokeInstance>();
        var blocked = busy || model.IsInteractionBlocked;
        var failure = model.Failure is { } error && !RegisteredNativeReplicaPanel.IsReplicaAction(error.RequestType)
            ? error.Issues.FirstOrDefault()?.Code ?? error.Code : null;
        openRegister.IsEnabled = CanRegister();
        RegistrationDialog.IsVisible = registration is not null;
        RevocationDialog.IsVisible = revocation is not null;
        register.IsEnabled = registration is not null && CanRegister() && model.Failure is not { Kind: PresentationFailureKind.Conflict } &&
            DesktopRegistrationRoutes.IsValidName(name.Text?.Trim());
        name.IsEnabled = cancelRegistration.IsEnabled = cancelRevocation.IsEnabled = !blocked;
        registrationFeedback.Text = failure;
        revocationFeedback.Text = failure;
        revoke.IsEnabled = !blocked && model.Failure is not { Kind: PresentationFailureKind.Conflict } &&
            revocation?.Intent is OverlayIntent.RevokeInstance intent && model.CanReviewRevocation(intent.InstanceId);
        if (revocation?.Intent is OverlayIntent.RevokeInstance approved && reviewed is { } target && target.InstanceId == approved.InstanceId)
            revocationTarget.Text = $"{target.Name} · {target.InstanceId} · {target.Role} · Last seen {Seen(target)}";
        status.Text = registration is null && revocation is null ? failure ?? (incoming is null && model.LoadInstancesCommand.IsRunning
            ? "Loading registered instances…" : incoming?.Instances.IsEmpty == true ? "This desktop has not registered." : null) : null;
        ProjectSelection();
        SetWait(blocked && (registration is not null || revocation is not null) && TopLevel.GetTopLevel(this) is not null);
    }

    private void ProjectSelection()
    {
        var current = roster.SelectedItem as RegisteredInstance;
        selectedName.Text = current?.Name;
        selectedDetails.Text = current is null ? null : $"{current.Role} · {(current.InstanceId == model.InstanceId ? "Current desktop" : current.InstanceId.ToString())}";
        openRevoke.IsEnabled = !busy && !model.IsWriting && current is not null && model.CanReviewRevocation(current.InstanceId);
    }

    private bool CanRegister() => !busy && !model.IsWriting && connection.CredentialSelection is { } credential && credential != Guid.Empty &&
        model.Instances is { } current && !current.Instances.Any(row => row.InstanceId == model.InstanceId);

    private OverlayState? Overlay<T>() where T : OverlayIntent => shell.State is { Overlays.IsEmpty: false } state && state.Overlays[^1] is
        { Intent: T } overlay && overlay.OwnerId == model.Scope.OwnerId ? overlay : null;

    private void StateChanged(object? sender, PropertyChangedEventArgs args) => Project();
    private void LoadChanged(object? sender, EventArgs args) => Project();

    private void SetWait(bool active)
    {
        if (active)
            RegistrationDialog.Cursor = RevocationDialog.Cursor = wait ??= new Cursor(StandardCursorType.Wait);
        else if (wait is { } cursor)
        {
            RegistrationDialog.ClearValue(InputElement.CursorProperty);
            RevocationDialog.ClearValue(InputElement.CursorProperty);
            cursor.Dispose();
            wait = null;
        }
    }

    /// <summary>Uses the shared grid sizing rule with native sorting for each complete roster column.</summary>
    /// <remarks>2026-11-27: Apply the existing font and whitespace minimum to SCR42 for FR-LIBRARY-003#ac-fit-and-wrap.</remarks>
    private void Column(string title, string property, Func<RegisteredInstance, string> format, double weight, double textEms)
    {
        var column = new DataGridTemplateColumn
        {
            Header = title, Width = new DataGridLength(weight, DataGridLengthUnitType.Star), SortMemberPath = property,
            CellTemplate = new FuncDataTemplate<RegisteredInstance>((row, _) => Text(row is null ? null : format(row)))
        };
        columnLayout.Add(column, format, textEms);
        roster.Columns.Add(column);
    }

    private static string Seen(RegisteredInstance instance) => instance.LastSeenUtc?.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) ?? "Unknown";
    private static TextBlock Text(string? value) => new() { Text = value, TextWrapping = TextWrapping.Wrap };
    private static TextBlock Heading(string? value, double size) => new() { Text = value, FontWeight = FontWeight.SemiBold, FontSize = size };
    private static StackPanel Panel(params Control[] children)
    {
        var panel = new StackPanel().WithSpacing(gap: 8);
        panel.Children.AddRange(children);
        return panel;
    }

    private static StackPanel Actions(params Control[] children)
    {
        var panel = Panel(children);
        panel.Orientation = Orientation.Horizontal;
        panel.HorizontalAlignment = HorizontalAlignment.Right;
        return panel;
    }
    private static Border Dialog(string id, Control child) => Named(WorkspaceDialog.Frame(child, maxWidth: 620, centered: true), id);

    private static Button Action(string name, string id, string glyph, Func<Task> handler)
    {
        var action = LibraryView.IconButton(name, id, glyph, null);
        action.Click += async (_, _) => await handler();
        return action;
    }

    private static T Named<T>(T control, string id) where T : Control
    {
        AutomationProperties.SetAutomationId(control, id);
        return control;
    }
}
