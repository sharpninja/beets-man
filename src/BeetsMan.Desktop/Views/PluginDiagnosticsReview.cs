using System.ComponentModel;
using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using BeetsMan.Desktop.Application.Extensions;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Presentation;

namespace BeetsMan.Desktop.Views;

/// <summary>Shows exact-version worker diagnostics while the shared player remains usable.</summary>
/// <remarks>2026-11-26: Implement SCR24 and STB16 for FR-PLUGINS-001#ac-recovery and FR-DISPATCH-001#ac-wait-pointer.</remarks>
/// <remarks>2026-11-27: Bind app-owned spacing to the accepted layout for TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout.</remarks>
internal sealed class PluginDiagnosticsReview
{
    internal const string Glyph = "M 7,0 A 7,7 0 1 1 6.99,0 Z M 7,1.6 A 5.4,5.4 0 1 0 7.01,1.6 Z M 6,4 H 8 V 6 H 6 Z M 6,7 H 8 V 11 H 6 Z";
    private const string RestartGlyph = "M 11,3 L 14,0 V 6 H 8 L 10,4 A 5,5 0 1 0 12,8 H 14 A 7,7 0 1 1 11,3 Z";
    private readonly ExtensionsViewModel model;
    private readonly PlaybackViewModel? player;
    private readonly TextBlock identity = Field("Identity");
    private readonly TextBlock status = Field("Worker");
    private readonly TextBlock responseLabel = new() { Text = "Last worker response" };
    private readonly TextBlock response = Field("Response");
    private readonly TextBlock contribution = Field("Contribution");
    private readonly TextBlock playback = Field("Playback");
    private readonly TextBlock eventCode = Field("Event");
    private readonly TextBlock observedAt = Field("EventTime");
    private readonly TextBlock correlation = Field("Correlation");
    private readonly TextBlock feedback = Field("Feedback");
    private readonly StackPanel failure;
    private readonly Button restart;
    private readonly Button close;
    private PluginVersion? selection;
    private bool wasDetached;
    private Cursor? wait;

    /// <summary>Builds one diagnostics surface shared by Settings and the player.</summary>
    internal PluginDiagnosticsReview(ExtensionsViewModel model, PlaybackViewModel? player)
    {
        this.model = model;
        this.player = player;
        restart = LibraryView.IconButton("Restart worker", "SCR24.C01", RestartGlyph, model.RestartWorkerCommand);
        close = LibraryView.IconButton("Close plugin diagnostics", "SCR24.C02", CliPlaybackPanel.CloseGlyph, model.CloseDiagnosticsCommand);
        failure = new StackPanel { Children =
        {
            new TextBlock { Text = "Last worker failure", FontWeight = FontWeight.SemiBold },
            eventCode, observedAt, new TextBlock { Text = "Correlation ID" }, correlation
        } }.WithSpacing(gap: 4);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Children = { close, restart } }.WithSpacing(gap: 8);
        var content = new StackPanel { Children =
        {
            new TextBlock { Text = "Plugin Diagnostics", FontSize = 24, FontWeight = FontWeight.SemiBold },
            identity, status, responseLabel, response, contribution, playback, failure, feedback, actions
        } }.WithSpacing(gap: 10);
        Dialog = WorkspaceDialog.Frame(new ScrollViewer { Content = content }, maxWidth: 710, centered: true);
        Dialog.IsVisible = false;
        AutomationProperties.SetAutomationId(Dialog, "Plugins.Diagnostics.Dialog");
        Dialog.AttachedToVisualTree += (_, _) =>
        {
            model.PropertyChanged += ModelChanged;
            if (player is not null)
                player.PropertyChanged += PlayerChanged;
            Project();
        };
        Dialog.DetachedFromVisualTree += (_, _) =>
        {
            model.PropertyChanged -= ModelChanged;
            if (player is not null)
                player.PropertyChanged -= PlayerChanged;
            SetWaiting(false);
        };
    }

    /// <summary>Gets the modal that the player hosts above its shared transport.</summary>
    internal Border Dialog { get; }

    /// <summary>Projects only observed values for the installed version being inspected.</summary>
    /// <remarks>2026-11-26: Report actual worker and active selection states for SCR24 and FR-PLUGINS-001#ac-recovery.</remarks>
    private void Project()
    {
        var inspected = model.DiagnosticsSelection;
        var plugin = inspected is null ? null : model.State?.Plugins.FirstOrDefault(item =>
            item.PluginId == inspected.PluginId && item.Version == inspected.Version);
        if (selection != inspected)
        {
            selection = inspected;
            wasDetached = false;
        }
        if (plugin is null)
        {
            Dialog.IsVisible = false;
            SetWaiting(false);
            return;
        }

        identity.Text = $"{plugin.PluginId} {plugin.Version}";
        status.Text = plugin.Worker switch
        {
            PluginWorkerStatus.Starting => "Worker starting",
            PluginWorkerStatus.Ready => "Worker ready",
            _ => "Worker stopped"
        };
        response.Text = plugin.LastResponseAt is { } reply ? LocalTime(reply) : "Last worker response unavailable";
        responseLabel.IsVisible = plugin.LastResponseAt is not null;
        AutomationProperties.SetName(response, plugin.LastResponseAt is null ? response.Text : $"Last worker response {response.Text}");
        var current = model.Visualization;
        var selected = current?.Choice is { } choice && choice.PluginId == plugin.PluginId && choice.Version == plugin.Version;
        var detached = selected && current?.DetachedReason is not null;
        wasDetached |= detached;
        contribution.Text = detached ? "Visualization detached" : plugin.Worker == PluginWorkerStatus.Ready && !plugin.Visualizations.IsDefaultOrEmpty
            ? selected && current?.Supported == true && wasDetached ? "Visualization restored" : "Visualization available" : null;
        contribution.IsVisible = contribution.Text is not null;
        playback.Text = player?.State?.Status == TransportStatus.Playing ? "Playback is still active" : null;
        playback.IsVisible = playback.Text is not null;
        failure.IsVisible = plugin.LastFailure is not null || plugin.FailureCode is not null;
        eventCode.Text = plugin.LastFailure?.Code ?? plugin.FailureCode;
        observedAt.Text = plugin.LastFailure is { } failed ? LocalTime(failed.OccurredAt) : null;
        observedAt.IsVisible = observedAt.Text is not null;
        correlation.Text = plugin.LastFailure?.CorrelationId.ToString() ?? "Unavailable";
        feedback.Text = model.Failure?.Code ?? model.Failure?.Issues.FirstOrDefault()?.Code;
        feedback.IsVisible = feedback.Text is not null;
        restart.CommandParameter = inspected;
        var showing = Dialog.IsVisible;
        Dialog.IsVisible = true;
        SetWaiting(model.IsInteractionBlocked || plugin.Worker == PluginWorkerStatus.Starting);
        if (!showing)
            close.Focus();
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(ExtensionsViewModel.DiagnosticsSelection) or nameof(ExtensionsViewModel.State) or
            nameof(ExtensionsViewModel.Visualization) or nameof(ExtensionsViewModel.IsInteractionBlocked) or nameof(ExtensionsViewModel.Failure))
            Project();
    }

    private void PlayerChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(PlaybackViewModel.State) && Dialog.IsVisible)
            Project();
    }

    private void SetWaiting(bool waiting)
    {
        if (waiting)
        {
            wait ??= new Cursor(StandardCursorType.Wait);
            Dialog.Cursor = wait;
        }
        else if (wait is { } owned)
        {
            Dialog.ClearValue(InputElement.CursorProperty);
            owned.Dispose();
            wait = null;
        }
    }

    private static string LocalTime(DateTimeOffset time) => time.ToLocalTime().ToString("T", CultureInfo.CurrentCulture);

    private static TextBlock Field(string name)
    {
        var field = new TextBlock { TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetAutomationId(field, $"Plugins.Diagnostics.{name}");
        return field;
    }
}
