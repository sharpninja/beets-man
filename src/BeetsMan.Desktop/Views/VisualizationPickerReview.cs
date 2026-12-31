using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using BeetsMan.Desktop.Application.Extensions;
using BeetsMan.Desktop.Presentation;

namespace BeetsMan.Desktop.Views;

/// <summary>Displays eligible visualization choices and stages changes over the live playback workspace.</summary>
/// <remarks>2026-11-26: Bind SCR25 for FR-PLUGINS-001#ac-visualize and FR-DISPATCH-001#ac-wait-pointer.</remarks>
/// <remarks>2026-11-27: Bind app-owned spacing to the accepted layout for TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout.</remarks>
internal sealed class VisualizationPickerReview
{
    internal const string Glyph = "M 0,10 H 2 V 15 H 0 Z M 4,5 H 6 V 15 H 4 Z M 8,1 H 10 V 15 H 8 Z M 12,7 H 14 V 15 H 12 Z";
    private readonly ExtensionsViewModel model;
    private readonly StackPanel choices = DesktopTheme.StyleDataList(new StackPanel()).WithSpacing(gap: 6);
    private readonly VisualizationSurface preview = new() { MinHeight = 160 };
    private readonly TextBlock previewStatus = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock feedback = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Dictionary<VisualizationChoice, RadioButton> radios = [];
    private readonly Button apply;
    private readonly Button cancel;
    private Cursor? wait;

    /// <summary>Creates the picker, reusing the same renderer as the active visualization.</summary>
    internal VisualizationPickerReview(ExtensionsViewModel model)
    {
        this.model = model;
        AutomationProperties.SetAutomationId(preview, "Player.Visualization.Picker.Preview");
        apply = LibraryView.IconButton("Apply visualization", "SCR25.C01", SettingsView.CheckGlyph, model.SelectVisualizationCommand);
        cancel = LibraryView.IconButton("Close visualization picker", "SCR25.C02", CliPlaybackPanel.CloseGlyph, model.CancelVisualizationPickerCommand);
        var previewPane = new StackPanel { Children = { preview, previewStatus } }.WithSpacing(gap: 7);
        var body = new Grid { ColumnDefinitions = new("2*,3*"), Children = { choices, previewPane } }.WithSpacing(columnGap: 16);
        Grid.SetColumn(previewPane, 1);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Children = { cancel, apply } }.WithSpacing(gap: 8);
        var content = new StackPanel { Children =
        {
            new TextBlock { Text = "Visualization Picker", FontSize = 24, FontWeight = FontWeight.SemiBold },
            body, feedback, actions
        } }.WithSpacing(gap: 12);
        Dialog = WorkspaceDialog.Frame(new ScrollViewer { Content = content }, maxWidth: 776, centered: true);
        Dialog.IsVisible = false;
        AutomationProperties.SetAutomationId(Dialog, "Player.Visualization.Picker");
        Dialog.AttachedToVisualTree += (_, _) => { model.PropertyChanged += ModelChanged; Project(); };
        Dialog.DetachedFromVisualTree += (_, _) => { model.PropertyChanged -= ModelChanged; SetWaiting(false); };
    }

    /// <summary>Gets the dialog hosted above the workspace and below the shared player controls.</summary>
    internal Border Dialog { get; }

    /// <summary>Projects available options and the selected preview independently of the player's active frame.</summary>
    /// <remarks>2026-11-26: Keep SCR25 current as worker and player state change for FR-PLUGINS-001#ac-visualize.</remarks>
    private void Project()
    {
        if (model.PickerChoice is not { } current)
        {
            Dialog.IsVisible = false;
            SetWaiting(false);
            return;
        }

        ProjectChoices();
        foreach (var (choice, radio) in radios)
            radio.IsChecked = choice == current;
        var state = model.Visualization;
        var available = radios.ContainsKey(current);
        var shown = available && state?.Supported == true ? state.Choice == current ? state : model.PickerPreview : null;
        preview.Project(shown);
        previewStatus.Text = state?.Supported != true ? "Visualization unavailable for this engine" : !available ? "Visualization unavailable"
            : shown?.Frame is null ? "Waiting for audio" : null;
        previewStatus.IsVisible = previewStatus.Text is not null;
        feedback.Text = model.Failure?.Code ?? model.Failure?.Issues.FirstOrDefault()?.Code;
        feedback.IsVisible = feedback.Text is not null;
        apply.CommandParameter = current;
        SetWaiting(model.IsInteractionBlocked);
        var showing = Dialog.IsVisible;
        Dialog.IsVisible = true;
        if (!showing)
        {
            var focus = radios.GetValueOrDefault(current) as Control ?? cancel;
            focus.Focus();
        }
    }

    /// <summary>Offers built-in choices and contributions from exactly the currently trusted ready versions.</summary>
    /// <remarks>2026-11-26: Exclude unavailable or untrusted workers from SCR25 for FR-PLUGINS-001#ac-visualize.</remarks>
    private void ProjectChoices()
    {
        var offered = new List<VisualizationChoice> { VisualizationChoice.Spectrum, VisualizationChoice.Waveform };
        foreach (var plugin in model.State?.Plugins ?? [])
            if (plugin is { Trust: PluginTrust.Local, Enabled: true, Worker: PluginWorkerStatus.Ready, Visualizations.IsDefaultOrEmpty: false })
                foreach (var contribution in plugin.Visualizations)
                    offered.Add(new(contribution, plugin.PluginId, plugin.Version));
        if (radios.Keys.SequenceEqual(offered))
            return;

        choices.Children.Clear();
        radios.Clear();
        foreach (var choice in offered)
        {
            var name = choice == VisualizationChoice.Spectrum ? "Spectrum" : choice == VisualizationChoice.Waveform ? "Waveform" : choice.ContributionId;
            var scope = choice.PluginId is { } pluginId ? $"{pluginId} · {choice.Version}" : "Built-in";
            var radio = new RadioButton { Command = model.StageVisualizationCommand, CommandParameter = choice, Content = new StackPanel
            {
                Children = { new TextBlock { Text = name, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeight.SemiBold },
                    new TextBlock { Text = scope, TextWrapping = TextWrapping.Wrap, FontSize = 12 } }
            }.WithSpacing(gap: 3) };
            AutomationProperties.SetName(radio, name);
            var id = choice.PluginId is null ? choice.ContributionId : $"{choice.PluginId}.{choice.Version}.{choice.ContributionId}";
            AutomationProperties.SetAutomationId(radio, $"Player.Visualization.Picker.Choice.{id}");
            choices.Children.Add(radio);
            radios.Add(choice, radio);
        }
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(ExtensionsViewModel.PickerChoice) or nameof(ExtensionsViewModel.PickerPreview) or
            nameof(ExtensionsViewModel.State) or nameof(ExtensionsViewModel.Visualization) or nameof(ExtensionsViewModel.Failure) or
            nameof(ExtensionsViewModel.IsInteractionBlocked))
            Project();
    }

    private void SetWaiting(bool waiting)
    {
        if (waiting)
        {
            wait ??= new Cursor(StandardCursorType.Wait);
            Dialog.Cursor = wait;
        }
        else if (wait is { } cursor)
        {
            Dialog.ClearValue(InputElement.CursorProperty);
            cursor.Dispose();
            wait = null;
        }
    }
}
