using System.Collections.Immutable;
using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Presentation;

namespace BeetsMan.Desktop.Views;

/// <summary>Lets the listener review the local leveling target and the ordered automatic EQ mappings.</summary>
/// <remarks>2026-12-27: Bind the normal Playback settings route to FR-PLAYBACKPROFILE-001#ac-loudness and ac-genre-eq.</remarks>
internal sealed class NativePlaybackSettingsPanel
{
    private readonly SettingsViewModel model;
    private readonly ToggleSwitch leveling = Named(new ToggleSwitch(), "Settings.Playback.LevelingEnabled", "Loudness leveling");
    private readonly ToggleSwitch genreEq = Named(new ToggleSwitch(), "Settings.Playback.GenreEqEnabled", "Automatic genre EQ");
    private readonly TextBox target = Named(new TextBox { PlaceholderText = "LUFS" }, "Settings.Playback.LoudnessTarget", "Loudness target in LUFS");
    private readonly TextBox genre = Named(new TextBox { PlaceholderText = "Genre" }, "Settings.Playback.Genre", "Genre");
    private readonly ComboBox profiles = Named(new ComboBox { MinWidth = 140 }, "Settings.Playback.GenreProfile", "EQ profile");
    private readonly ListBox priorities = Named(new ListBox { MaxHeight = 170 }, "Settings.Playback.GenrePriorities", "Genre priorities");
    private readonly Button apply;
    private readonly Button reload;
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly List<PlaybackGenreMapping> mappings = [];
    private NativePlaybackSettingsSnapshot? original;
    private bool visible;

    /// <summary>Uses the existing Settings command owner and contained, keyboard-accessible cards.</summary>
    /// <remarks>2026-12-29: Stretch the loudness and genre editors for FR-SETTINGS-001#ac-settings-text-input-width.</remarks>
    /// <remarks>2026-12-29: Keep setting toggles and editing action rows on the right for FR-SETTINGS-001#ac-settings-right-control-alignment.</remarks>
    internal NativePlaybackSettingsPanel(SettingsViewModel model)
    {
        this.model = model;
        var assign = Action("Assign profile", "Settings.Playback.AssignGenre", Assign);
        var up = Action("Move up", "Settings.Playback.GenreUp", () => Move(-1));
        var down = Action("Move down", "Settings.Playback.GenreDown", () => Move(1));
        var clear = Action("Remove", "Settings.Playback.ClearGenre", Remove);
        apply = Named(new Button { Content = "Apply", IsEnabled = false }, "Settings.Playback.ApplyPolicy", "Apply playback changes");
        apply.Click += async (_, _) => await ApplyAsync();
        var cancel = Action("Cancel", "Settings.Playback.CancelPolicy", CancelDraft);
        reload = Named(new Button { Content = "Reload" }, "Settings.Playback.ReloadPolicy", "Reload playback settings");
        reload.Click += async (_, _) => await model.OpenNativePlaybackSettingsCommand.ExecuteAsync(null);

        var mappingEntry = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,Auto"),
            Children = { genre, profiles, assign }
        }.WithSpacing(columnGap: 8);
        Grid.SetColumn(profiles, 1);
        Grid.SetColumn(assign, 2);
        var ordering = new StackPanel
        {
            Children = { mappingEntry, priorities, new WrapPanel
                { ItemsAlignment = WrapPanelItemsAlignment.End, Children = { up, down, clear } }.WithSpacing(itemGap: 8, lineGap: 6) }
        }.WithSpacing(gap: 8);
        Pane = new StackPanel
        {
            Children =
            {
                WorkspaceChrome.SettingsPageCard("Loudness leveling", "Settings.Playback.LevelingCard", leveling),
                WorkspaceChrome.SettingsPageCard("Loudness target (LUFS)", "Settings.Playback.TargetCard", target),
                WorkspaceChrome.SettingsPageCard("Automatic genre EQ", "Settings.Playback.GenreEqCard", genreEq, ordering),
                new WrapPanel { ItemsAlignment = WrapPanelItemsAlignment.End, Children = { apply, cancel, reload } }
                    .WithSpacing(itemGap: 8, lineGap: 6, margin: WorkspaceChrome.SettingsFooterMargin),
                status
            }
        }.WithSpacing(gap: 8);
        model.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(SettingsViewModel.NativePlaybackSettings) && model.NativePlaybackSettings is { } snapshot)
                Project(snapshot);
        };
    }

    /// <summary>Discards unaccepted playback changes and restores the last accepted snapshot locally.</summary>
    private void CancelDraft()
    {
        if (original is not { } accepted)
            return;
        genre.Clear();
        Project(accepted);
    }

    /// <summary>Provides the controls within the existing Playback settings page.</summary>
    internal StackPanel Pane { get; }

    /// <summary>Refreshes on entry so another control's accepted policy is available before editing.</summary>
    internal void SetVisible(bool value)
    {
        if (visible == value)
            return;
        visible = value;
        if (visible && original is null)
            model.OpenNativePlaybackSettingsCommand.Execute(null);
    }

    /// <summary>Projects an accepted snapshot and resets the local draft controls.</summary>
    private void Project(NativePlaybackSettingsSnapshot value)
    {
        original = value;
        leveling.IsChecked = value.Policy.LoudnessEnabled;
        genreEq.IsChecked = value.Policy.GenreEqEnabled;
        target.Text = value.Policy.TargetLufs.ToString("G", CultureInfo.CurrentCulture);
        profiles.ItemsSource = value.Profiles.Select(profile => new ProfileChoice(profile.ProfileId, profile.Name)).ToArray();
        mappings.Clear();
        mappings.AddRange(value.Policy.OrderedGenreMappings);
        ProjectPriorities();
        apply.IsEnabled = true;
        status.Text = string.Empty;
    }

    /// <summary>Assigns one profile to the typed genre, retaining its current priority when replacing it.</summary>
    private void Assign()
    {
        if (string.IsNullOrWhiteSpace(genre.Text) || profiles.SelectedItem is not ProfileChoice selected)
            return;
        var key = NativePlaybackPolicy.NormalizeGenre(genre.Text);
        var index = mappings.FindIndex(mapping => string.Equals(mapping.Genre, key, StringComparison.Ordinal));
        var mapping = new PlaybackGenreMapping(key, selected.Id);
        if (index < 0)
        {
            index = mappings.Count;
            mappings.Add(mapping);
        }
        else
            mappings[index] = mapping;
        ProjectPriorities(index);
        genre.Clear();
    }

    /// <summary>Moves the selected loaded genre to an adjacent priority.</summary>
    private void Move(int direction)
    {
        var index = priorities.SelectedIndex;
        var next = index + direction;
        if (index < 0 || next < 0 || next >= mappings.Count)
            return;
        (mappings[index], mappings[next]) = (mappings[next], mappings[index]);
        ProjectPriorities(next);
    }

    /// <summary>Removes only the selected mapping and preserves all other priorities.</summary>
    private void Remove()
    {
        var index = priorities.SelectedIndex;
        if (index < 0)
            return;
        mappings.RemoveAt(index);
        ProjectPriorities(Math.Min(index, mappings.Count - 1));
    }

    /// <summary>Displays one profile name per normalized genre in explicit priority order.</summary>
    private void ProjectPriorities(int selected = -1)
    {
        if (original is not { } snapshot)
            return;
        priorities.ItemsSource = mappings.Select(mapping =>
            $"{mapping.Genre} · {snapshot.Profiles.FirstOrDefault(profile => profile.ProfileId == mapping.ProfileId)?.Name ?? "Unavailable profile"}").ToArray();
        priorities.SelectedIndex = selected;
    }

    /// <summary>Submits the draft without replacing the last applied policy on validation or conflict.</summary>
    private async Task ApplyAsync()
    {
        if (original is not { Policy: var baseline })
            return;
        if (!double.TryParse(target.Text, NumberStyles.Float, CultureInfo.CurrentCulture, out var lufs) || !double.IsFinite(lufs))
        {
            status.Text = "Enter a valid loudness target in LUFS.";
            target.Focus();
            return;
        }
        var draft = baseline with
        {
            LoudnessEnabled = leveling.IsChecked == true,
            TargetLufs = lufs,
            GenreEqEnabled = genreEq.IsChecked == true,
            OrderedGenreMappings = mappings.ToImmutableArray()
        };
        var edit = new SaveNativePlaybackSettings(baseline, draft);
        if (model.ApplyNativePlaybackSettingsCommand.CanExecute(edit))
            await model.ApplyNativePlaybackSettingsCommand.ExecuteAsync(edit);
    }

    /// <summary>Creates an accessible button with its specific action name.</summary>
    private static Button Action(string label, string id, Action action)
    {
        var control = Named(new Button { Content = label }, id, label);
        control.Click += (_, _) => action();
        return control;
    }

    /// <summary>Assigns a stable automation identifier and accessible name.</summary>
    private static T Named<T>(T control, string id, string name) where T : Control
    {
        AutomationProperties.SetAutomationId(control, id);
        AutomationProperties.SetName(control, name);
        return control;
    }

    /// <summary>Displays a readable profile name while keeping its exact saved identity.</summary>
    private sealed record ProfileChoice(Guid Id, string Name)
    {
        /// <inheritdoc />
        public override string ToString() => Name;
    }
}
