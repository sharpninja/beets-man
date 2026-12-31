using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Presentation;

namespace BeetsMan.Desktop.Views;

/// <summary>Shows the active playback engine and confirms the operator's requested handoff.</summary>
/// <remarks>2026-11-26: Bind SCR19 and SCR21 to FR-CLI-001#ac-profiles, ac-switch and FR-DISPATCH-001#ac-wait-pointer.</remarks>
/// <remarks>2026-11-27: Bind app-owned spacing to the accepted layout for TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout.</remarks>
internal sealed class CliPlaybackPanel : UserControl
{
    internal const string CloseGlyph = "M 1,2 L 2,1 L 7,6 L 12,1 L 13,2 L 8,7 L 13,12 L 12,13 L 7,8 L 2,13 L 1,12 L 6,7 Z";
    private const string SlidersGlyph = "M 1,2 H 13 V 4 H 1 Z M 1,6 H 13 V 8 H 1 Z M 1,10 H 13 V 12 H 1 Z M 3,1 H 5 V 5 H 3 Z M 9,5 H 11 V 9 H 9 Z M 5,9 H 7 V 13 H 5 Z";
    private const string EditGlyph = "M 2,9 L 9,2 L 12,5 L 5,12 L 1,13 Z M 10,1 L 11,0 L 14,3 L 13,4 Z";
    private const string AddGlyph = "M 6,1 H 8 V 6 H 13 V 8 H 8 V 13 H 6 V 8 H 1 V 6 H 6 Z";
    private const string SwitchGlyph = "M 1,3 H 10 V 0 L 14,4 L 10,8 V 5 H 1 Z M 13,11 H 4 V 14 L 0,10 L 4,6 V 9 H 13 Z";
    private static readonly (PlaybackCapabilities Flag, string Label)[] Capabilities =
    [
        (PlaybackCapabilities.Transport, "Transport"), (PlaybackCapabilities.Seek, "Seek"),
        (PlaybackCapabilities.Volume, "Volume"), (PlaybackCapabilities.Mixer, "Dual-deck mixing"),
        (PlaybackCapabilities.Equalizer, "Master equalizer"), (PlaybackCapabilities.Visualization, "Visualization telemetry")
    ];
    private static readonly EngineChoice BuiltIn = new(new(PlaybackStrategyIds.SoundFlow, null), "SoundFlow", "Built-in audio");
    private readonly CliPlaybackViewModel model;
    private readonly PlaybackViewModel player;
    private readonly Func<Guid, CatalogRow?> findTrack;
    private readonly ComboBox engines = Named(new ComboBox { MinWidth = 210 }, "Cli.EngineChoice");
    private readonly TextBlock active = Named(Text(), "Cli.ActiveEngine");
    private readonly TextBlock available = Text();
    private readonly TextBlock outputDevice = Text();
    private readonly TextBlock crossfade = Text();
    private readonly TextBlock status = Text();
    private readonly TextBlock reviewSource = Text();
    private readonly TextBlock reviewDestination = Text();
    private readonly TextBlock losses = Named(Text(), "Cli.Losses");
    private readonly TextBlock retained = Named(Text(), "Cli.Retained");
    private readonly TextBlock reviewStatus = Named(Text(), "Cli.ReviewStatus");
    private readonly CliProfileEditor editor;
    private readonly Button choose;
    private readonly Button edit;
    private readonly Button create;
    private readonly Button confirm;
    private readonly Button cancel;
    private CliProfileCatalog? catalog;
    private IReadOnlyList<EngineChoice> choices = [BuiltIn];
    private PreferenceCategorySnapshot? preferences;
    private Cursor? wait;
    private bool requested;

    /// <summary>Binds the approved engine panel and its two dialogs to the shared player and CLI commands.</summary>
    /// <remarks>2026-12-29: Keep the engine selector aligned with the right edge for TR-SETTINGS-ARCH-001#ac-settings-right-control-layout.</remarks>
    internal CliPlaybackPanel(CliPlaybackViewModel model, PlaybackViewModel player, Func<Guid, CatalogRow?> findTrack)
    {
        this.model = model;
        this.player = player;
        this.findTrack = findTrack;
        editor = new(model, SelectSavedAsync);
        choose = LibraryView.IconButton("Choose engine", "SCR19.C01", SlidersGlyph, null);
        edit = LibraryView.IconButton("Edit CLI profile", "SCR19.C02", EditGlyph, null);
        create = LibraryView.IconButton("New CLI profile", "Cli.NewProfile", AddGlyph, null);
        confirm = LibraryView.IconButton("Switch playback engine", "SCR21.C01", SwitchGlyph, model.SwitchCommand);
        cancel = LibraryView.IconButton("Cancel switch", "SCR21.C02", CloseGlyph, model.DismissSwitchCommand);
        choose.Click += async (_, _) => await ChooseAsync();
        edit.Click += async (_, _) => await EditAsync((engines.SelectedItem as EngineChoice)?.Selection.ProfileId);
        create.Click += async (_, _) => await EditAsync(null);
        engines.SelectionChanged += (_, _) => ProjectButtons();
        AutomationProperties.SetName(engines, "Playback engine or saved CLI profile");

        var selection = new WrapPanel { Children = { engines, choose } }.WithSpacing(itemGap: 8, lineGap: 6);
        var engine = WorkspaceChrome.SettingsPageCard("Playback engine", "Settings.Playback.EngineCard", selection, active);
        var details = Named(new Expander
        {
            Header = "Engine details and CLI profiles",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Content = new StackPanel { Children =
                {
                    Actions(edit, create),
                    Heading("Output device", 14), outputDevice,
                    Heading("Automatic crossfade", 14), crossfade,
                    Heading("Active engine capabilities", 14), available
                } }.WithSpacing(gap: 6)
        }, "Cli.EngineDetails");
        Content = new StackPanel { Children = { engine, details, status } }.WithSpacing(gap: 8);
        Review = Named(new Grid { IsVisible = false, Children = { WorkspaceDialog.Frame(new StackPanel
        {
            Children = { Heading("Backend Switch", 24),
                Text("The selected track and queue carry over to the new engine."),
                Heading("Current engine", 15), reviewSource, Heading("Switch to", 15), reviewDestination,
                Heading("Playback will stop", 15), retained, losses, reviewStatus, Actions(cancel, confirm) }
        }.WithSpacing(gap: 12)) } }, "Cli.Review");
        Review.KeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape && cancel.IsEffectivelyEnabled)
            {
                model.DismissSwitchCommand.Execute(null);
                args.Handled = true;
            }
        };
        AttachedToVisualTree += (_, _) =>
        {
            model.PropertyChanged += ModelChanged;
            player.PropertyChanged += ModelChanged;
            Project();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            model.PropertyChanged -= ModelChanged;
            player.PropertyChanged -= ModelChanged;
            SetWait(false);
        };
        SetChoices();
        Project();
    }

    /// <summary>Gets the dialogs hosted over Settings by the shared workspace modal layer.</summary>
    internal Grid Review { get; }
    internal Control Editor => editor.Dialog;

    /// <summary>Loads the catalog on entry and projects the accepted playback preferences.</summary>
    internal void SetCategory(PreferenceCategorySnapshot? category, bool visible)
    {
        preferences = category;
        if (visible && !requested)
        {
            requested = true;
            model.LoadProfilesCommand.Execute(null);
        }
        else if (!visible)
            requested = false;
        Project();
    }

    private async Task ChooseAsync()
    {
        if (engines.SelectedItem is not EngineChoice option || model.IsWriting)
            return;
        var attempt = model.ChooseEngineCommand.ExecuteAsync(option.Selection);
        ProjectButtons();
        await attempt;
        Project();
        if (Review.IsVisible)
            cancel.Focus();
    }

    private async Task EditAsync(Guid? id)
    {
        if (model.IsWriting)
            return;
        var attempt = model.EditProfileCommand.ExecuteAsync(id);
        ProjectButtons();
        await attempt;
        ProjectButtons();
        if (model.Failure is null && model.Profile is { } profile && (id is null || id == profile.ProfileId))
            editor.Open(profile);
    }

    private async Task SelectSavedAsync(CliProfileReceipt saved)
    {
        await model.LoadProfilesCommand.ExecuteAsync(null);
        if (choices.FirstOrDefault(choice => choice.Selection.ProfileId == saved.ProfileId) is { } selected)
            engines.SelectedItem = selected;
    }

    private void ModelChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args) => Project();

    /// <summary>Displays only the accepted engine and an exact pending proposal, including any lost capabilities.</summary>
    private void Project()
    {
        if (!ReferenceEquals(catalog, model.Catalog))
            SetChoices();
        var state = player.State;
        var current = Describe(state?.StrategyId, state?.StrategyProfileId);
        active.Text = state is null ? "Loading…" : current.Name;
        available.Text = state is null ? string.Empty :
            string.Join(Environment.NewLine, Capabilities.Select(item => item.Label + (state.Capabilities.HasFlag(item.Flag) ? " · Available" : " · Unavailable")));
        outputDevice.Text = state?.StrategyId == PlaybackStrategyIds.Cli ? "Managed by the CLI profile" : "System default";
        var duration = preferences?.Preferences.FirstOrDefault(value => value.Key == PlaybackPreferences.AutomaticFadeDuration)?.Value;
        crossfade.Text = state?.Capabilities.HasFlag(PlaybackCapabilities.Mixer) != true ? "Unavailable with this engine" :
            duration is PreferenceValue.Duration { Value: var span } ?
                span == TimeSpan.Zero ? "Off" : FormattableString.CurrentCulture($"{span.TotalSeconds:g} seconds") : "Not loaded";
        status.Text = model.Failure is { } failure && model.Proposal is null && !editor.Dialog.IsVisible
            ? FailureText(failure, "Could not load the selected playback engine.")
            : model.Catalog is { UnreadableCount: > 0 } unreadable
                ? FormattableString.CurrentCulture($"{unreadable.UnreadableCount} saved CLI profiles could not be read.")
                : model.Proposal is { RequiresConfirmation: false } ? "This engine is already active." : string.Empty;
        status.IsVisible = !string.IsNullOrEmpty(status.Text);
        var busy = model.IsWriting;
        Review.IsVisible = model.Proposal is { RequiresConfirmation: true };
        if (model.Proposal is { } proposal && Review.IsVisible)
        {
            var destination = Describe(proposal.StrategyId, proposal.ProfileId);
            reviewSource.Text = current.Name + " · " + current.Detail;
            reviewDestination.Text = destination.Name + " · " + destination.Detail;
            var lost = (state?.Capabilities ?? PlaybackCapabilities.None) & ~proposal.Capabilities;
            losses.Text = lost == PlaybackCapabilities.None ? string.Empty :
                "Unavailable with this engine · " + string.Join(", ", Capabilities.Where(item => lost.HasFlag(item.Flag)).Select(item => item.Label));
            var selected = state?.ActiveTrackId is { } track ? findTrack(track)?.Title : null;
            retained.Text = (selected is null ? "Your queue stays in place." : $"{selected} stays selected.") +
                $" Press Play when you are ready to use {destination.Name}.";
            reviewStatus.Text = busy ? "Switching playback engine…" :
                model.Failure is { } switchFailure ? FailureText(switchFailure, "Beets Man could not switch playback engines.") : string.Empty;
        }
        SetWait(Review.IsVisible && busy);
        editor.Project();
        ProjectButtons();
    }

    private EngineChoice Describe(string? strategy, Guid? profile) =>
        choices.FirstOrDefault(choice => choice.Selection == new PlaybackStrategySelection(strategy ?? PlaybackStrategyIds.SoundFlow, profile)) ??
        (strategy == PlaybackStrategyIds.Cli ? new(new(strategy, profile), "CLI playback", "Local profile") : BuiltIn);

    private void SetChoices()
    {
        var selected = (engines.SelectedItem as EngineChoice)?.Selection;
        catalog = model.Catalog;
        choices = [BuiltIn, .. (catalog?.Profiles ?? []).Select(profile => new EngineChoice(new(PlaybackStrategyIds.Cli, profile.ProfileId),
            profile.DisplayName, profile.Mode == CliInvocationMode.Session ? "Stdin/stdout session" : "One-shot process"))];
        engines.ItemsSource = choices;
        var current = Describe(player.State?.StrategyId, player.State?.StrategyProfileId).Selection;
        engines.SelectedItem = choices.FirstOrDefault(choice => choice.Selection == selected && selected != current) ??
            choices.FirstOrDefault(choice => choice.Selection != current) ?? BuiltIn;
    }

    private void ProjectButtons()
    {
        var selection = engines.SelectedItem as EngineChoice;
        engines.IsEnabled = !model.IsWriting;
        choose.IsEnabled = selection is not null && !model.IsWriting && !model.ChooseEngineCommand.IsRunning;
        edit.IsEnabled = selection?.Selection.ProfileId is not null && !model.IsWriting && !model.EditProfileCommand.IsRunning;
        create.IsEnabled = !model.IsWriting && !model.EditProfileCommand.IsRunning;
    }

    private void SetWait(bool blocked)
    {
        if (blocked)
            Review.Cursor = wait ??= new Cursor(StandardCursorType.Wait);
        else if (wait is { } previous)
        {
            Review.ClearValue(CursorProperty);
            previous.Dispose();
            wait = null;
        }
    }

    internal static string FailureText(PresentationFailure failure, string message)
    {
        var code = failure.Issues.FirstOrDefault()?.Code ?? failure.Code;
        return code switch
        {
            "stale-cli-profile" => message + " Reopen the saved profile and try again.",
            "stale-playback-strategy-proposal" => message + " Cancel and review the switch again.",
            "cli-profile-not-found" => message + " The saved profile is missing.",
            "audio-output-unavailable" => message + " The audio output is unavailable.",
            _ => string.IsNullOrEmpty(code) ? message : $"{message} ({code})"
        };
    }

    internal static T Named<T>(T control, string id) where T : Control
    {
        AutomationProperties.SetAutomationId(control, id);
        return control;
    }

    internal static TextBlock Text(string? text = null) => new() { Text = text, TextWrapping = TextWrapping.Wrap };
    internal static TextBlock Heading(string text, double size) => new()
        { Text = text, FontSize = size, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };
    internal static StackPanel Actions(params Button[] controls)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal }.WithSpacing(gap: 8);
        row.Children.AddRange(controls);
        return row;
    }

    private sealed record EngineChoice(PlaybackStrategySelection Selection, string Name, string Detail)
    {
        public override string ToString() => Name + " · " + Detail;
    }
}
