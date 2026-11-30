using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Extensions;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Bootstrap;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BeetsMan.Desktop.Presentation;

/// <summary>Identifies the specific installed version being operated on.</summary>
public sealed record PluginVersion(string PluginId, string Version);

/// <summary>Identifies an approved contribution and its declarative arguments.</summary>
public sealed record ContributionInvocation(PluginVersion Plugin, string ContributionId, ImmutableDictionary<string, string> Arguments);

/// <summary>Identifies the panel contributed by one installed plugin version.</summary>
public sealed record PluginPanelSelection(PluginVersion Plugin, string PanelId);

/// <summary>Binds enabled descriptors to pre-registered, typed application requests.</summary>
public interface IContributionRegistry
{
    /// <summary>Validates arguments against the descriptor and binds the registered request and projector.</summary>
    ContributionRoute? Bind(ContributionInvocation invocation);
}

/// <summary>Preserves a concrete CQRS result while exposing a single Toolkit command property.</summary>
public abstract class ContributionRoute
{
    internal abstract Task DispatchAsync(ExtensionsViewModel owner, CancellationToken token);

    /// <summary>Creates a binding for a registered command.</summary>
    public static ContributionRoute Command<TResult>(ICommand<TResult> request, Action<TResult> project) =>
        new CommandRoute<TResult>(request, project);

    /// <summary>Creates a binding for a registered query.</summary>
    public static ContributionRoute Query<TResult>(IQuery<TResult> request, Action<TResult> project) =>
        new QueryRoute<TResult>(request, project);

    private sealed class CommandRoute<TResult>(ICommand<TResult> request, Action<TResult> project) : ContributionRoute
    {
        internal override Task DispatchAsync(ExtensionsViewModel owner, CancellationToken token) =>
            owner.DispatchContributionAsync(request, project, token);
    }

    private sealed class QueryRoute<TResult>(IQuery<TResult> request, Action<TResult> project) : ContributionRoute
    {
        internal override Task DispatchAsync(ExtensionsViewModel owner, CancellationToken token) =>
            owner.ReadContributionAsync(request, project, token);
    }
}

/// <summary>Owns local package management, worker diagnostics, and approved contributions.</summary>
/// <remarks>2026-11-24: Bind FR-PLUGINS-001#ac-manage, ac-visualize and ac-recovery without invoking workers from presentation.</remarks>
/// <remarks>2026-11-25: Project the typed plugin action and optional playback result for FR-PLUGINS-001#ac-visualize.</remarks>
public sealed partial class ExtensionsViewModel(PresentationServices services, Guid ownerId, PlaybackPresentation playback,
    IContributionRegistry? contributions = null) : PresentationViewModel(services, ownerId)
{
    [ObservableProperty] private PluginState? state;
    [ObservableProperty] private PluginVersion? diagnosticsSelection;
    [ObservableProperty] private PluginActionReceipt? lastAction;
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(TrustLocallyCommand))]
    private PluginPackage? trustReview;
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SelectVisualizationCommand), nameof(StageVisualizationCommand))]
    private VisualizationState? visualization;
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(StageVisualizationCommand), nameof(CancelVisualizationPickerCommand))]
    private VisualizationChoice? pickerChoice;
    [ObservableProperty] private VisualizationState? pickerPreview;
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SubmitPanelCommand), nameof(ClosePanelCommand))]
    private PluginPanelSnapshot? panel;
    private long panelRequest;
    private long diagnosticsRequest;

    [RelayCommand]
    private Task LoadAsync(CancellationToken token) => ReadAsync(new GetPluginState(), "plugins", Apply, token, Accepts);

    /// <summary>Opens diagnostics with the latest snapshot for the requested plugin and version.</summary>
    /// <remarks>2026-11-26: Scope SCR24 reads and reject late or unrelated diagnostics for FR-PLUGINS-001#ac-recovery.</remarks>
    [RelayCommand]
    private Task InspectDiagnosticsAsync(PluginVersion plugin, CancellationToken token)
    {
        var request = ++diagnosticsRequest;
        return ReadAsync(new GetPluginState(plugin.PluginId, plugin.Version), "diagnostics", result =>
        {
            if (Accepts(result))
            {
                var others = State?.Plugins.Where(info => info.PluginId != plugin.PluginId || info.Version != plugin.Version) ?? [];
                Apply(result with { Plugins = [.. others, .. result.Plugins] });
            }
            if (Lookup(plugin) is not null)
                DiagnosticsSelection = plugin;
        }, token, result => request == diagnosticsRequest && result.Plugins is { Length: 1 } &&
            result.Plugins[0].PluginId == plugin.PluginId && result.Plugins[0].Version == plugin.Version);
    }

    /// <summary>Dismisses diagnostics while leaving the worker and shared playback running.</summary>
    /// <remarks>2026-11-26: Retire pending SCR24 reads on Close for FR-PLUGINS-001#ac-recovery.</remarks>
    [RelayCommand]
    private void CloseDiagnostics()
    {
        diagnosticsRequest++;
        InspectDiagnosticsCommand.Cancel();
        DiagnosticsSelection = null;
    }

    /// <summary>Loads eligible choices and opens the picker on the current visualization.</summary>
    /// <remarks>2026-11-26: Use the live current output on entry to SCR25 for FR-PLUGINS-001#ac-visualize.</remarks>
    [RelayCommand]
    private Task OpenVisualizationPickerAsync(CancellationToken token) => Task.WhenAll(LoadAsync(token),
        ReadAsync(new GetVisualization(playback.SessionId), "visualization", current =>
        {
            if (AcceptsVisualization(current))
                ApplyVisualization(current);
            PickerPreview = null;
            PickerChoice = Visualization?.Choice;
        }, token, current => current.SessionId == playback.SessionId && !token.IsCancellationRequested));

    /// <summary>Reads a candidate preview without changing the active visualization.</summary>
    /// <remarks>2026-11-26: Drop a late preview for a different choice or dismissed SCR25 for FR-PLUGINS-001#ac-visualize.</remarks>
    [RelayCommand(CanExecute = nameof(CanStageVisualization), AllowConcurrentExecutions = true)]
    private Task StageVisualizationAsync(VisualizationChoice choice, CancellationToken token)
    {
        if (!CanStageVisualization(choice))
            return Task.CompletedTask;
        PickerChoice = choice;
        PickerPreview = null;
        return Visualization?.Choice == choice ? Task.CompletedTask :
            ReadAsync(new GetVisualizationPreview(playback.SessionId, choice), "visualization-preview", result => PickerPreview = result,
                token, result => !token.IsCancellationRequested && result.SessionId == playback.SessionId &&
                    result.Choice == choice && PickerChoice == choice && CanSelectVisualization(choice), preserveFailure: true);
    }

    /// <summary>Discards the draft visualization, including any pending preview.</summary>
    /// <remarks>2026-11-26: Keep SCR25.C02 local for FR-PLUGINS-001#ac-visualize.</remarks>
    [RelayCommand(CanExecute = nameof(CanCancelVisualizationPicker))]
    private void CancelVisualizationPicker() => DismissVisualizationPicker();

    private bool CanCancelVisualizationPicker() => PickerChoice is not null && !IsInteractionBlocked;
    private bool CanStageVisualization(VisualizationChoice? choice) => PickerChoice is not null && CanSelectVisualization(choice);

    private void DismissVisualizationPicker()
    {
        OpenVisualizationPickerCommand.Cancel();
        StageVisualizationCommand.Cancel();
        PickerChoice = null;
        PickerPreview = null;
    }

    [RelayCommand]
    private Task InstallAsync(Guid selection, CancellationToken token) => Send(new InstallPluginPackage(selection), token);

    [RelayCommand]
    private Task UpdateAsync(Guid selection, CancellationToken token) => Send(new InstallPluginPackage(selection), token);

    [RelayCommand(CanExecute = nameof(CanEnable))]
    private Task EnableAsync(PluginVersion plugin, CancellationToken token) => Send(new SetPluginEnabled(plugin.PluginId, plugin.Version, true), token);

    [RelayCommand(CanExecute = nameof(CanDisable))]
    private Task DisableAsync(PluginVersion plugin, CancellationToken token) => Send(new SetPluginEnabled(plugin.PluginId, plugin.Version, false), token);

    /// <summary>Opens the inert package declaration for the selected installed version.</summary>
    /// <remarks>2026-11-26: Keep SCR23 explicit for FR-PLUGINS-001#ac-manage.</remarks>
    [RelayCommand(CanExecute = nameof(CanReviewTrust))]
    private void ReviewTrust(PluginVersion plugin)
    {
        if (CanReviewTrust(plugin))
        {
            ClearFailure();
            TrustReview = Lookup(plugin)?.VerifiedPackage;
        }
    }

    /// <summary>Dismisses the current review without granting trust.</summary>
    /// <remarks>2026-11-26: Keep SCR23.C02 local for FR-PLUGINS-001#ac-manage.</remarks>
    [RelayCommand]
    private void CancelTrustReview()
    {
        if (!IsWriting)
            TrustReview = null;
    }

    /// <summary>Grants trust only to the reviewed archive and version after an explicit approval.</summary>
    /// <remarks>2026-11-26: Bind SCR23.C01 for FR-PLUGINS-001#ac-manage and its wait state for FR-DISPATCH-001#ac-wait-pointer.</remarks>
    [RelayCommand(CanExecute = nameof(CanTrust))]
    private Task TrustLocallyAsync(PluginVersion plugin, CancellationToken token) =>
        CanTrust(plugin) && TrustReview is { } reviewed
            ? Send(new SetPluginTrust(plugin.PluginId, plugin.Version, PluginTrust.Local)
                { ExpectedArchiveSha256 = reviewed.ArchiveSha256 }, token)
            : Task.CompletedTask;

    /// <summary>Records recoverable failures from the platform package picker.</summary>
    /// <remarks>2026-11-26: Report package selection faults through ILogger for FR-CONFIG-001#ac-logs.</remarks>
    internal void ReportPackageSelectionFailure(Exception error) => DesktopFaults.Report(Services.Logger, DesktopFaults.Request, error);

    [RelayCommand]
    private Task RemoveAsync(PluginVersion plugin, CancellationToken token) => Send(new RemovePlugin(plugin.PluginId, plugin.Version), token);

    [RelayCommand(CanExecute = nameof(CanRestart))]
    private Task RestartWorkerAsync(PluginVersion plugin, CancellationToken token) => Send(new RestartPluginWorker(plugin.PluginId, plugin.Version), token);

    /// <summary>Applies the chosen visualization and closes the picker after its matching acknowledgment.</summary>
    /// <remarks>2026-11-26: Keep SCR25 and its wait pointer visible through apply for FR-PLUGINS-001#ac-visualize and FR-DISPATCH-001#ac-wait-pointer.</remarks>
    [RelayCommand(CanExecute = nameof(CanSelectVisualization))]
    private Task SelectVisualizationAsync(VisualizationChoice choice, CancellationToken token)
    {
        if (!CanSelectVisualization(choice))
            return Task.CompletedTask;
        var fromPicker = PickerChoice == choice;
        return WriteAsync(new SelectVisualization(playback.SessionId, choice), result =>
        {
            ApplyVisualization(result);
            if (fromPicker && PickerChoice == choice)
                DismissVisualizationPicker();
        }, token, result => result.Choice == choice && AcceptsVisualization(result), blocksInteraction: fromPicker);
    }

    [RelayCommand(CanExecute = nameof(CanRunContribution))]
    private Task RunContributionAsync(ContributionInvocation invocation, CancellationToken token)
    {
        if (!CanRunContribution(invocation))
            return Task.CompletedTask;
        if (contributions is not null)
            return contributions.Bind(invocation)?.DispatchAsync(this, token) ?? Task.CompletedTask;
        return WriteAsync(new InvokePluginAction(playback.SessionId, invocation.Plugin.PluginId, invocation.Plugin.Version,
            invocation.ContributionId, invocation.Arguments), ApplyAction, token);
    }

    /// <summary>Reads the selected approved panel for its exact worker version and playback session.</summary>
    /// <remarks>2026-11-26: Scope SCR26 form reads to their selected contribution for FR-PLUGINS-001#ac-visualize.</remarks>
    [RelayCommand(CanExecute = nameof(CanOpenPanel))]
    private Task OpenPanelAsync(PluginPanelSelection selection, CancellationToken token)
    {
        if (!CanOpenPanel(selection))
            return Task.CompletedTask;
        var request = ++panelRequest;
        return ReadAsync(new GetPluginPanel(playback.SessionId, selection.Plugin.PluginId, selection.Plugin.Version, selection.PanelId),
            "plugin-panel", opened =>
            {
                Panel = opened;
                LastAction = null;
            }, token, opened => request == panelRequest && opened.Reference is { } reference &&
                reference.PluginId == selection.Plugin.PluginId && reference.Version == selection.Plugin.Version &&
                reference.PanelId == selection.PanelId && IsCurrentPanel(reference));
    }

    /// <summary>Submits only editable values and accepts the matching action receipt on the still-open form.</summary>
    /// <remarks>2026-11-26: Preserve SCR26 acknowledgment and the wait pointer for FR-PLUGINS-001#ac-visualize and FR-DISPATCH-001#ac-wait-pointer.</remarks>
    [RelayCommand(CanExecute = nameof(CanSubmitPanel))]
    private Task SubmitPanelAsync(ImmutableDictionary<string, string> fields, CancellationToken token)
    {
        if (Panel is not { } current || !CanSubmitPanel(fields))
            return Task.CompletedTask;
        LastAction = null;
        var reference = current.Reference;
        return WriteAsync(new SubmitPluginPanel(reference, fields), ApplyAction, token,
            receipt => Panel == current && IsCurrentPanel(reference) && receipt.PluginId == reference.PluginId &&
                receipt.Version == reference.Version && receipt.ContributionId == current.Definition.ActionId, blocksInteraction: true);
    }

    [RelayCommand(CanExecute = nameof(CanClosePanel))]
    private void ClosePanel()
    {
        panelRequest++;
        Panel = null;
        LastAction = null;
    }

    /// <summary>Retires this panel if the operator leaves the owning Now Playing tab.</summary>
    /// <remarks>2026-11-26: Keep late SCR26 results out of a reopened panel for FR-DISPATCH-001#ac-update.</remarks>
    internal void LeavePanel()
    {
        OpenPanelCommand.Cancel();
        ClosePanel();
    }

    /// <summary>Projects supervisor updates and detaches contributions according to the current snapshot.</summary>
    public Task ReceiveAsync(PluginState incoming) => PostAsync(Scope, () =>
    {
        if (Accepts(incoming))
            Apply(incoming);
    });

    /// <summary>Projects current frames only for the attached desktop session.</summary>
    /// <remarks>2026-11-25: Keep telemetry revisions separate from the transport for FR-PLUGINS-001#ac-visualize.</remarks>
    public Task ReceiveAsync(VisualizationState incoming) => PostAsync(Scope, () =>
    {
        if (AcceptsVisualization(incoming))
            ApplyVisualization(incoming);
    });

    internal Task DispatchContributionAsync<TResult>(ICommand<TResult> request, Action<TResult> project, CancellationToken token) =>
        WriteAsync(request, project, token);

    internal Task ReadContributionAsync<TResult>(IQuery<TResult> request, Action<TResult> project, CancellationToken token) =>
        ReadAsync(request, "contribution", project, token);

    protected override void OnWriteAvailabilityChanged()
    {
        EnableCommand.NotifyCanExecuteChanged(); DisableCommand.NotifyCanExecuteChanged(); RestartWorkerCommand.NotifyCanExecuteChanged();
        ReviewTrustCommand.NotifyCanExecuteChanged(); TrustLocallyCommand.NotifyCanExecuteChanged();
        SelectVisualizationCommand.NotifyCanExecuteChanged(); StageVisualizationCommand.NotifyCanExecuteChanged();
        CancelVisualizationPickerCommand.NotifyCanExecuteChanged(); RunContributionCommand.NotifyCanExecuteChanged();
        OpenPanelCommand.NotifyCanExecuteChanged(); SubmitPanelCommand.NotifyCanExecuteChanged();
        ClosePanelCommand.NotifyCanExecuteChanged();
    }

    private bool CanEnable(PluginVersion? plugin) => CanWrite && Lookup(plugin) is { Trust: PluginTrust.Local, Compatible: true };
    private bool CanReviewTrust(PluginVersion? plugin) => CanWrite && Lookup(plugin) is { Trust: PluginTrust.Untrusted, VerifiedPackage: not null };
    private bool CanTrust(PluginVersion? plugin) => CanReviewTrust(plugin) && TrustReview is { Compatible: true } reviewed &&
        Lookup(plugin)?.VerifiedPackage is { } current && MatchesReview(current, reviewed);
    private bool CanDisable(PluginVersion? plugin) => CanWrite && Lookup(plugin)?.Enabled == true;
    /// <summary>Permits an explicit restart of an enabled worker outside recovery mode.</summary>
    /// <remarks>2026-11-26: Keep duplicate restart disabled while SCR24 is starting for FR-PLUGINS-001#ac-recovery.</remarks>
    private bool CanRestart(PluginVersion? plugin) => CanEnable(plugin) && State?.RecoveryMode != true &&
        Lookup(plugin) is { Enabled: true, Worker: not PluginWorkerStatus.Starting };

    private bool CanSelectVisualization(VisualizationChoice? choice)
    {
        if (choice is null || !CanWrite || Visualization?.Supported != true)
            return false;
        return choice == VisualizationChoice.Waveform || choice == VisualizationChoice.Spectrum ||
            choice is { PluginId: { } id, Version: { } version } &&
            Lookup(new(id, version)) is { Trust: PluginTrust.Local, Enabled: true, Worker: PluginWorkerStatus.Ready,
                Visualizations.IsDefaultOrEmpty: false } ready &&
            ready.Visualizations.Contains(choice.ContributionId);
    }

    private bool CanRunContribution(ContributionInvocation? invocation) => invocation is not null && CanWrite &&
        HasContribution(invocation, PluginContributionKind.Action) &&
        !Lookup(invocation.Plugin)!.Contributions.Any(item => item.Panel?.ActionId == invocation.ContributionId);

    private bool CanSubmitPanel(ImmutableDictionary<string, string>? fields) =>
        CanWrite && Panel is { } current && IsCurrentPanel(current.Reference) &&
        PluginPanelRules.BindFields(current.Definition, fields, current.Reference.TrackId) is not null;

    private bool CanOpenPanel(PluginPanelSelection? selection) => selection is not null && CanWrite &&
        Lookup(selection.Plugin) is { Trust: PluginTrust.Local, Enabled: true, Worker: PluginWorkerStatus.Ready, ActivationId: not null } current &&
        current.Contributions.Any(item => item.ContributionId == selection.PanelId && item.Panel is not null);

    private bool CanClosePanel() => Panel is not null && !IsInteractionBlocked;

    private bool IsCurrentPanel(PluginPanelReference reference) => reference.SessionId == playback.SessionId &&
        Lookup(new(reference.PluginId, reference.Version)) is { Trust: PluginTrust.Local, Enabled: true, Worker: PluginWorkerStatus.Ready } current &&
        current.ActivationId == reference.ActivationId && current.Contributions.Any(item => item.ContributionId == reference.PanelId && item.Panel is not null);

    private bool HasContribution(ContributionInvocation? invocation, PluginContributionKind kind) => invocation is not null &&
        Lookup(invocation.Plugin) is { Trust: PluginTrust.Local, Worker: PluginWorkerStatus.Ready, Enabled: true } plugin &&
        !plugin.Contributions.IsDefaultOrEmpty && plugin.Contributions.Any(entry => entry.ContributionId == invocation.ContributionId && entry.Kind == kind);

    private PluginInfo? Lookup(PluginVersion? plugin) => plugin is null ? null :
        State?.Plugins.FirstOrDefault(info => info.PluginId == plugin.PluginId && info.Version == plugin.Version);

    private bool Accepts(PluginState incoming) => incoming.Revision >= (State?.Revision ?? 0);
    private bool AcceptsVisualization(VisualizationState incoming) =>
        incoming.SessionId == playback.SessionId && incoming.Revision >= (Visualization?.Revision ?? 0);

    private void ApplyVisualization(VisualizationState incoming) => Visualization = incoming;
    /// <summary>Updates installed plugins and closes views whose exact scoped version has become invalid.</summary>
    /// <remarks>2026-11-26: Close SCR24 if its version is removed for FR-PLUGINS-001#ac-recovery.</remarks>
    private void Apply(PluginState incoming)
    {
        State = incoming;
        if (TrustReview is { } reviewed &&
            (Lookup(new(reviewed.PluginId, reviewed.Version)) is not { Trust: PluginTrust.Untrusted, VerifiedPackage: { } current } ||
                !MatchesReview(current, reviewed)))
            TrustReview = null;
        if (Panel is { } open && !IsCurrentPanel(open.Reference))
            ClosePanel();
        if (DiagnosticsSelection is { } diagnosed && Lookup(diagnosed) is null)
            CloseDiagnostics();
        OnWriteAvailabilityChanged();
    }

    private void ApplyAction(PluginActionReceipt result)
    {
        LastAction = result;
        if (result.Playback is { } update && playback.Accepts(update))
            playback.Apply(update);
    }

    private static bool MatchesReview(PluginPackage current, PluginPackage reviewed) =>
        current.PluginId == reviewed.PluginId && current.Version == reviewed.Version && current.ArchiveSha256 == reviewed.ArchiveSha256;

    private Task Send(ICommand<PluginState> request, CancellationToken token) => WriteAsync(request, Apply, token, Accepts, blocksInteraction: true);
}
