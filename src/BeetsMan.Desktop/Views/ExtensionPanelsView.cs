using System.Collections.Immutable;
using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using BeetsMan.Desktop.Application.Extensions;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Presentation;
using CommunityToolkit.Mvvm.Input;

namespace BeetsMan.Desktop.Views;

/// <summary>Renders negotiated worker forms without executing any extension-supplied UI.</summary>
/// <remarks>2026-11-26: Bind SCR26 for FR-PLUGINS-001#ac-visualize and FR-DISPATCH-001#ac-wait-pointer.</remarks>
/// <remarks>2026-11-27: Bind app-owned spacing to the accepted layout for TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout.</remarks>
/// <remarks>2026-12-29: Render installed extension choices as theme-aware rows for TR-DESKTOPSTYLE-ARCH-001#ac-visible-row-order.</remarks>
internal sealed class ExtensionPanelsView : StackPanel
{
    private readonly ExtensionsViewModel model;
    private readonly Func<Guid, CatalogRow?> findTrack;
    private readonly StackPanel choices = DesktopTheme.StyleDataList(new StackPanel()).WithSpacing(gap: 8);
    private readonly Dictionary<PluginPanelSelection, Button> buttons = [];
    private readonly TextBlock empty = Text("No extension panels available.");
    private readonly TextBlock failure = Text(null);
    private readonly Border form;
    private readonly TextBlock title = Text(null, 21);
    private readonly StackPanel fields = new StackPanel().WithSpacing(gap: 8);
    private readonly Dictionary<string, TextBox> editors = new(StringComparer.Ordinal);
    private readonly List<TextBlock> tracks = [];
    private readonly TextBlock result = Named(Text(null), "Player.Extensions.Result");
    private readonly Button run;
    private readonly Button close;
    private PluginPanelSnapshot? displayed;
    private Cursor? wait;

    /// <summary>Renders and submits approved fields through the shared extension owner.</summary>
    internal ExtensionPanelsView(ExtensionsViewModel model, Func<Guid, CatalogRow?> findTrack)
    {
        this.model = model;
        this.findTrack = findTrack;
        IsVisible = false;
        this.WithSpacing(gap: 15);
        AutomationProperties.SetAutomationId(this, "Player.Extensions.Workspace");
        run = LibraryView.IconButton("Run command", "SCR26.C01", PlaybackBar.PlayIcon, model.SubmitPanelCommand);
        close = LibraryView.IconButton("Close panel", "SCR26.C02", CliPlaybackPanel.CloseGlyph, model.ClosePanelCommand);
        var header = new Grid { ColumnDefinitions = new("*,Auto"), Children = { title, close } };
        Grid.SetColumn(close, 1);
        form = Named(new Border
        {
            IsVisible = false, BorderBrush = Brushes.Gray, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Child = new StackPanel { Children = { header, Text("Worker connected"), fields, run, result } }.WithSpacing(gap: 12)
        }.WithSpacing(padding: new Thickness(18)), "Player.Extensions.Form");
        var columns = new Grid { ColumnDefinitions = new("235,*"), Children = { choices, form } }.WithSpacing(columnGap: 18);
        Grid.SetColumn(form, 1);
        Children.Add(Text("Extensions", 25));
        Children.Add(empty);
        Children.Add(columns);
        Children.Add(failure);
        AttachedToVisualTree += (_, _) =>
        {
            model.PropertyChanged += ModelChanged;
            model.OpenPanelCommand.PropertyChanged += OpeningChanged;
            Project();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            model.PropertyChanged -= ModelChanged;
            model.OpenPanelCommand.PropertyChanged -= OpeningChanged;
            SetActive(false);
            choices.Cursor = form.Cursor = null;
            wait?.Dispose();
            wait = null;
        };
    }

    /// <summary>Loads the ready contributions on entry and retires this tab's pending query on exit.</summary>
    /// <remarks>2026-11-26: Scope Now Playing's SCR26 panel independently from the transport for FR-DISPATCH-001#ac-update.</remarks>
    internal void SetActive(bool active)
    {
        if (IsVisible == active)
            return;
        IsVisible = active;
        if (active && model.LoadCommand.CanExecute(null))
            model.LoadCommand.Execute(null);
        else if (!active)
            model.LeavePanel();
        Project();
    }

    /// <summary>Refreshes the read-only label for a pinned track when its catalog metadata arrives.</summary>
    internal void RefreshMetadata()
    {
        var trackId = displayed?.Reference.TrackId;
        var row = trackId is { } id ? findTrack(id) : null;
        var name = row is not null
            ? string.Join(" · ", new[] { row.Title, row.Artist }.Where(part => !string.IsNullOrWhiteSpace(part)))
            : trackId is not null ? "Track metadata unavailable" : "No current track";
        foreach (var label in tracks)
            label.Text = name;
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs args) => Project();

    private void OpeningChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(IAsyncRelayCommand.IsRunning))
            Project();
    }

    /// <summary>Projects the live form and keeps the wait pointer inside the affected extension controls.</summary>
    private void Project()
    {
        if (!ReferenceEquals(displayed, model.Panel))
            ProjectFields(model.Panel);
        var opening = IsVisible && model.OpenPanelCommand.IsRunning;
        var running = IsVisible && displayed is not null && model.IsInteractionBlocked;
        ProjectChoices(opening || running);
        choices.Cursor = opening ? wait ??= new(StandardCursorType.Wait) : null;
        form.Cursor = running ? wait ??= new(StandardCursorType.Wait) : null;
        form.IsVisible = IsVisible && displayed is not null;
        foreach (var editor in editors.Values)
            editor.IsEnabled = !running;
        close.IsEnabled = !running && model.ClosePanelCommand.CanExecute(null);
        result.Text = displayed is { } current && model.LastAction is { } receipt &&
            receipt.PluginId == current.Reference.PluginId && receipt.Version == current.Reference.Version &&
            receipt.ContributionId == current.Definition.ActionId ? receipt.Message : null;
        result.IsVisible = result.Text is not null;
        var issue = model.Failure?.Issues.FirstOrDefault()?.Code ?? model.Failure?.Code;
        failure.Text = issue switch
        {
            "plugin-panel-track-changed" => "The current track changed. Reopen the panel to use the new track.",
            "stale-plugin-panel" or "plugin-panel-unavailable" => "This extension panel is no longer available.",
            _ => issue
        };
        failure.IsVisible = failure.Text is not null;
        ProjectSubmission();
    }

    /// <summary>Offers only panels negotiated by a trusted, enabled and connected worker.</summary>
    private void ProjectChoices(bool blocked)
    {
        var available = new Dictionary<PluginPanelSelection, string>();
        foreach (var plugin in model.State?.Plugins ?? [])
        {
            if (plugin is not { Trust: PluginTrust.Local, Enabled: true, Worker: PluginWorkerStatus.Ready, Contributions.IsDefaultOrEmpty: false })
                continue;
            var version = new PluginVersion(plugin.PluginId, plugin.Version);
            foreach (var contribution in plugin.Contributions)
                if (contribution is { Kind: PluginContributionKind.Panel, Panel: { } definition })
                    available[new(version, contribution.ContributionId)] = definition.Title;
        }
        foreach (var retired in buttons.Keys.Where(key => !available.ContainsKey(key)).ToArray())
        {
            choices.Children.Remove(buttons[retired]);
            buttons.Remove(retired);
        }
        foreach (var (key, label) in available)
        {
            if (!buttons.TryGetValue(key, out var button))
            {
                button = Named(new Button { HorizontalAlignment = HorizontalAlignment.Stretch, Command = model.OpenPanelCommand, CommandParameter = key },
                    $"Player.Extensions.{key.Plugin.PluginId}.{key.Plugin.Version}.{key.PanelId}");
                buttons.Add(key, button);
                choices.Children.Add(button);
            }
            button.Content = label;
            button.IsEnabled = !blocked && model.OpenPanelCommand.CanExecute(key);
        }
        empty.IsVisible = available.Count == 0;
    }

    /// <summary>Renders the admitted field order and keeps host-owned values out of the editable input map.</summary>
    private void ProjectFields(PluginPanelSnapshot? next)
    {
        displayed = next;
        fields.Children.Clear();
        editors.Clear();
        tracks.Clear();
        title.Text = next?.Definition.Title;
        if (next is null)
            return;
        foreach (var field in next.Definition.Fields)
        {
            fields.Children.Add(Text(field.Label));
            var id = $"Player.Extensions.Field.{field.Id}";
            if (field.Kind == PluginPanelFieldKind.CurrentTrack)
            {
                var label = Named(Text(null, 17), id);
                tracks.Add(label);
                fields.Children.Add(label);
            }
            else if (field.Kind == PluginPanelFieldKind.Text)
            {
                var editor = Named(new TextBox { MaxLength = field.MaximumLength }, id);
                AutomationProperties.SetName(editor, field.Label);
                editor.TextChanged += (_, _) => ProjectSubmission();
                editors.Add(field.Id, editor);
                fields.Children.Add(editor);
            }
        }
        RefreshMetadata();
    }

    private void ProjectSubmission()
    {
        var input = editors.Where(item => !string.IsNullOrEmpty(item.Value.Text))
            .ToImmutableDictionary(item => item.Key, item => item.Value.Text!, StringComparer.Ordinal);
        run.CommandParameter = input;
        run.IsEnabled = IsVisible && model.SubmitPanelCommand.CanExecute(input);
    }

    private static TextBlock Text(string? text, int size = 14) => new() { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap };
    private static T Named<T>(T control, string id) where T : Control
    {
        AutomationProperties.SetAutomationId(control, id);
        return control;
    }
}
