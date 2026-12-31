using System.Collections.Immutable;
using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.MetadataProviders;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Presentation;

namespace BeetsMan.Desktop.Views;

/// <summary>Shows the approved local metadata source, review, and saved Settings states.</summary>
internal sealed class MetadataSourcesSettingsPanel
{
    internal const string AutomationPrefix = "Settings.Library.MetadataSources";

    private readonly SettingsViewModel model;
    private readonly TextBlock heading = Named(new TextBlock
    {
        Text = "Metadata sources", FontSize = 22, FontWeight = FontWeight.SemiBold, Focusable = true, TextWrapping = TextWrapping.Wrap
    }, "Heading");
    private readonly TextBlock subtitle = Value("State");
    private readonly TextBlock current = Value("Default");
    private readonly TextBlock reviewCurrent = Value("Review.Current");
    private readonly TextBlock proposed = Value("Review.Proposed");
    private readonly TextBlock reviewCapability = Value("Review.Capabilities");
    private readonly TextBlock reviewDisc = Value("Review.Disc");
    private readonly TextBlock savedSource = Value("Saved.Source");
    private readonly TextBlock savedCapability = Value("Saved.Capabilities");
    private readonly TextBlock savedDisc = Value("Saved.Disc");
    private readonly TextBlock feedback = Value("Feedback");
    private readonly TextBlock success = Value("Saved.Status");
    private readonly StackPanel options = DesktopTheme.StyleDataList(new StackPanel()).WithSpacing(gap: 8);
    private readonly StackPanel currentSection;
    private readonly StackPanel reviewingSection;
    private readonly StackPanel savedSection;
    private readonly WrapPanel defaultActions;
    private readonly WrapPanel reviewActions;
    private readonly WrapPanel savedActions;
    private readonly Button choose = Action("Choose configured provider", "Choose", primary: true);
    private readonly Button embedded;
    private readonly Button apply;
    private readonly Button disc;
    private readonly Button import;
    private readonly Button track;
    private readonly bool hasDiscRoute;
    private readonly bool hasImportRoute;
    private readonly bool hasTrackRoute;
    private readonly Grid reviewingDiscRow;
    private readonly Grid savedDiscRow;
    private readonly Grid savedEmbeddedRow;
    private readonly Grid savedEffectiveRow;
    private ImmutableArray<MetadataProviderDescriptor> renderedOptions;
    private Cursor? wait;
    private bool active;
    private bool wasReviewing;
    private bool showingChoices;

    internal MetadataSourcesSettingsPanel(SettingsViewModel model, ShellViewModel shell, Action? openDiscLookup,
        Action? openGuidedImport, Action? openTrackLookup, Action? backToMediaSources)
    {
        this.model = model;
        hasDiscRoute = openDiscLookup is not null;
        hasImportRoute = openGuidedImport is not null;
        hasTrackRoute = openTrackLookup is not null;
        embedded = Action("Use embedded tags only", "Embedded", model.StageMetadataSourceCommand, MetadataProviderPreferences.EmbeddedTags);
        apply = Action("Apply preference", "Apply", model.ApplyMetadataSourceCommand, primary: true);
        var cancel = Action("Cancel", "Cancel", model.CancelMetadataSourceCommand);
        var back = Navigation("Back", "Back", backToMediaSources ?? (() =>
        {
            var library = new WorkspaceRoute(Workspace.Library);
            if (shell.NavigateCommand.CanExecute(library))
                shell.NavigateCommand.Execute(library);
        }));
        choose.Click += (_, _) => ChooseProvider();
        disc = Navigation("Look up CD", "Disc", openDiscLookup);
        import = Navigation("Open guided import", "Import", openGuidedImport);
        track = Navigation("Look up track", "Track", openTrackLookup);
        defaultActions = Actions(choose, embedded, back);
        reviewActions = Actions(apply, cancel);
        savedActions = Actions(disc, import, track);

        var changeSource = Named(new Button { Content = savedSource, HorizontalAlignment = HorizontalAlignment.Stretch }, "Saved.ChangeSource");
        AutomationProperties.SetName(changeSource, "Change the current metadata source");
        changeSource.Click += (_, _) => { showingChoices = true; Project(); FocusWhenCurrent(heading); };
        currentSection = Rows(Row("Default source", current, "DefaultRow"), options);
        reviewingDiscRow = Row("Disc identification", reviewDisc, "Review.DiscRow");
        reviewingSection = Rows(Row("Current default", reviewCurrent, "Review.CurrentRow"), Row("Selected default", proposed, "Review.ProposedRow"),
            Row("Supported lookups", reviewCapability, "Review.CapabilitiesRow"), reviewingDiscRow);
        savedDiscRow = Row("Disc identification", savedDisc, "Saved.DiscRow");
        savedEmbeddedRow = Row("Embedded tags only", new TextBlock { Text = "No network lookups", TextWrapping = TextWrapping.Wrap }, "Saved.EmbeddedRow");
        savedEffectiveRow = Row("Effective source", new TextBlock { Text = "Tags already in selected files", TextWrapping = TextWrapping.Wrap }, "Saved.EffectiveRow");
        savedSection = Rows(Row("Current default", changeSource, "Saved.CurrentRow"), Row("Supported lookups", savedCapability, "Saved.CapabilitiesRow"),
            savedDiscRow, savedEmbeddedRow, savedEffectiveRow);
        Card = Named(WorkspaceChrome.Card(Rows(heading, subtitle, currentSection, reviewingSection, savedSection,
            feedback, defaultActions, reviewActions, savedActions, success)).WithSpacing(padding: new Thickness(16, 12)));
        Card.AttachedToVisualTree += (_, _) => SetMounted(true);
        Card.DetachedFromVisualTree += (_, _) => SetMounted(false);
        Project();
    }

    internal Border Card { get; }

    internal void SetActive(bool value)
    {
        if (active == value)
            return;
        active = value;
        if (active && model.LoadMetadataSourcesCommand.CanExecute(null))
            model.LoadMetadataSourcesCommand.Execute(null);
        Project();
    }

    private void SetMounted(bool mounted)
    {
        if (mounted)
        {
            model.PropertyChanged += ModelChanged;
            apply.PropertyChanged += ApplyEnabledChanged;
            Project();
        }
        else
        {
            model.PropertyChanged -= ModelChanged;
            apply.PropertyChanged -= ApplyEnabledChanged;
            ProjectWait(false);
        }
    }

    private void ApplyEnabledChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
    {
        if (args.Property == InputElement.IsEffectivelyEnabledProperty && apply.IsEffectivelyEnabled &&
            active && model.MetadataSourceFailure is not null && IsReviewing)
            FocusWhenCurrent(apply);
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(model.MetadataProviderOptions) or nameof(model.EffectiveMetadataSource) or
            nameof(model.MetadataSourceDraft) or nameof(model.IsInteractionBlocked) or nameof(model.IsWriting) or nameof(model.MetadataSourceFailure))
            Project();
        if (active && string.Equals(args.PropertyName, nameof(model.IsInteractionBlocked), StringComparison.Ordinal) &&
            model.IsInteractionBlocked && IsReviewing)
            FocusWhenCurrent(heading);
        if (active && string.Equals(args.PropertyName, nameof(model.MetadataSourceFailure), StringComparison.Ordinal) &&
            model.MetadataSourceFailure is not null && IsReviewing)
            FocusWhenCurrent(apply);
    }

    private bool IsReviewing => model.MetadataSourceDraft is not null;

    private void Project()
    {
        Card.IsVisible = active;
        var reviewing = IsReviewing;
        if (reviewing)
            showingChoices = false;
        var accepted = model.EffectiveMetadataSource;
        var saved = !reviewing && !showingChoices && accepted is { Source: PreferenceSource.LocalOverride };
        var blocked = model.IsInteractionBlocked;
        var selected = model.ProposedMetadataProvider;
        var effective = model.SavedMetadataProvider;
        var label = effective?.Label ?? (accepted?.Value as PreferenceValue.Text)?.Value ?? "Loading…";
        var embeddedSaved = IsEmbedded(effective);
        subtitle.Text = reviewing ? "Default source change" : saved ? "Saved default" : null;
        subtitle.IsVisible = subtitle.Text is not null;
        currentSection.IsVisible = defaultActions.IsVisible = !reviewing && !saved;
        reviewingSection.IsVisible = reviewActions.IsVisible = reviewing;
        savedSection.IsVisible = savedActions.IsVisible = success.IsVisible = saved;
        current.Text = reviewCurrent.Text = savedSource.Text = label;
        ProjectOptions();
        ProjectDetailRows(selected, effective, embeddedSaved);
        ProjectActions(embeddedSaved, blocked);
        feedback.Text = model.MetadataSourceFailure?.Kind switch
        {
            PresentationFailureKind.Conflict => "The default source changed. Review the current source and apply again.",
            PresentationFailureKind.Dependency or PresentationFailureKind.Invalid => "The metadata source could not be saved. Apply again or cancel.",
            _ => null
        };
        feedback.IsVisible = reviewing && feedback.Text is not null;
        success.Text = embeddedSaved ? "Embedded tags only is the saved default on this desktop."
            : $"{label} is the active metadata source on this desktop.";
        ProjectWait(active && reviewing && blocked);
        if (active && reviewing != wasReviewing)
            FocusWhenCurrent(reviewing ? apply : heading);
        wasReviewing = reviewing;
    }

    private void ProjectOptions()
    {
        if (renderedOptions.Equals(model.MetadataProviderOptions))
            return;
        renderedOptions = model.MetadataProviderOptions;
        options.Children.Clear();
        if (renderedOptions.IsDefault)
            return;
        foreach (var provider in renderedOptions)
            options.Children.Add(Row(provider.Label, new TextBlock
            {
                Text = IsEmbedded(provider) ? "No network lookups" : Capabilities(provider) + " lookup",
                TextWrapping = TextWrapping.Wrap
            }, $"Option.{provider.Id}"));
    }

    private void ProjectDetailRows(MetadataProviderDescriptor? selected, MetadataProviderDescriptor? effective, bool embeddedSaved)
    {
        var embeddedDraft = IsEmbedded(selected);
        SetRowLabel(reviewCapability, embeddedDraft ? "Network lookups" : "Supported lookups");
        reviewCapability.Text = embeddedDraft ? "Off for metadata workflows" : Capabilities(selected);
        proposed.Text = selected?.Label;
        reviewingDiscRow.IsVisible = !embeddedDraft;
        reviewDisc.Text = HasDisc(selected) ? "Available" : "Unavailable";
        SetRowLabel(savedCapability, embeddedSaved ? "Network lookups" : "Supported lookups");
        savedCapability.Text = embeddedSaved ? "Disabled for metadata workflows" : Capabilities(effective);
        savedDiscRow.IsVisible = savedEmbeddedRow.IsVisible = !embeddedSaved;
        savedEffectiveRow.IsVisible = embeddedSaved;
        savedDisc.Text = HasDisc(effective) ? "Available" : "Unavailable";
    }

    private void ProjectActions(bool embeddedSaved, bool blocked)
    {
        choose.IsEnabled = ConfiguredChoices().Any();
        disc.IsVisible = track.IsVisible = !embeddedSaved;
        disc.IsEnabled = hasDiscRoute && !blocked;
        import.IsEnabled = hasImportRoute && !blocked;
        track.IsEnabled = hasTrackRoute && !blocked;
        disc.Classes.Set("accent", !embeddedSaved);
        import.Classes.Set("accent", embeddedSaved);
    }

    private IEnumerable<MetadataProviderDescriptor> ConfiguredChoices() =>
        model.MetadataProviderOptions.Where(provider => !IsEmbedded(provider) &&
            !string.Equals(provider.Id, model.SavedMetadataProvider?.Id, StringComparison.Ordinal) &&
            model.StageMetadataSourceCommand.CanExecute(provider.Id));

    private void ChooseProvider()
    {
        var choices = ConfiguredChoices().ToArray();
        if (choices is [var single])
        {
            model.StageMetadataSourceCommand.Execute(single.Id);
            return;
        }
        if (choices.Length == 0)
            return;
        new MenuFlyout
        {
            ItemsSource = choices.Select(provider => new MenuItem
                { Header = provider.Label, Command = model.StageMetadataSourceCommand, CommandParameter = provider.Id }).ToArray()
        }.ShowAt(choose);
    }

    private void FocusWhenCurrent(Control control)
    {
        var choice = model.MetadataSourceDraft?.Value;
        var blocked = model.IsInteractionBlocked;
        Dispatcher.UIThread.Post(() =>
        {
            if (active && model.MetadataSourceDraft?.Value == choice && model.IsInteractionBlocked == blocked &&
                control.IsEffectivelyVisible && control.IsEffectivelyEnabled)
            {
                control.BringIntoView();
                control.Focus();
            }
        }, DispatcherPriority.Loaded);
    }

    private void ProjectWait(bool blocked)
    {
        if (blocked)
            Card.Cursor = wait ??= new Cursor(StandardCursorType.Wait);
        else if (wait is { } cursor)
        {
            Card.ClearValue(InputElement.CursorProperty);
            cursor.Dispose();
            wait = null;
        }
    }

    private static string Capabilities(MetadataProviderDescriptor? provider) => provider?.Capabilities switch
    {
        MetadataCapability.DiscId | MetadataCapability.Album | MetadataCapability.Track => "Disc ID, album and track",
        MetadataCapability.DiscId | MetadataCapability.Album => "Disc ID and album",
        MetadataCapability.DiscId | MetadataCapability.Track => "Disc ID and track",
        MetadataCapability.Album | MetadataCapability.Track => "Album and track",
        MetadataCapability.DiscId => "Disc ID",
        MetadataCapability.Album => "Album",
        MetadataCapability.Track => "Track",
        _ => "Unavailable"
    };

    private static bool IsEmbedded(MetadataProviderDescriptor? provider) =>
        string.Equals(provider?.Id, MetadataProviderPreferences.EmbeddedTags, StringComparison.Ordinal);

    private static bool HasDisc(MetadataProviderDescriptor? provider) =>
        provider is not null && (provider.Capabilities & MetadataCapability.DiscId) != MetadataCapability.None;

    private static Button Navigation(string caption, string id, Action? open)
    {
        var button = Action(caption, id);
        button.Click += (_, _) => open?.Invoke();
        return button;
    }

    private static Button Action(string caption, string id, System.Windows.Input.ICommand? command = null, object? parameter = null,
        bool primary = false)
    {
        var button = WorkspaceChrome.WithDarkPressedContrast(Named(new Button
        {
            Content = new TextBlock { Text = caption, TextWrapping = TextWrapping.Wrap },
            Command = command, CommandParameter = parameter, MinHeight = 32
        }.WithSpacing(padding: new Thickness(12, 7)), id));
        AutomationProperties.SetName(button, caption);
        button.Classes.Set("accent", primary);
        return button;
    }

    private static TextBlock Value(string id) => Named(new TextBlock { TextWrapping = TextWrapping.Wrap }, id);

    private static StackPanel Rows(params Control[] children)
    {
        var stack = new StackPanel().WithSpacing(gap: 8);
        stack.Children.AddRange(children);
        return stack;
    }

    /// <summary>Aligns metadata workflow actions at the right edge of each wrapped line.</summary>
    /// <remarks>2026-12-29: Align the Settings action rows for TR-SETTINGS-ARCH-001#ac-settings-right-control-layout.</remarks>
    private static WrapPanel Actions(params Button[] buttons)
    {
        var wrap = new WrapPanel { ItemsAlignment = WrapPanelItemsAlignment.End }.WithSpacing(itemGap: 8, lineGap: 6);
        wrap.Children.AddRange(buttons);
        return wrap;
    }

    private static Grid Row(string caption, Control value, string id)
    {
        var label = new TextBlock { Text = caption, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeight.SemiBold };
        var row = Named(new Grid { ColumnDefinitions = new ColumnDefinitions("2*,3*"), Children = { label, value } }.WithSpacing(columnGap: 12), id);
        Grid.SetColumn(value, 1);
        return row;
    }

    private static void SetRowLabel(Control value, string label)
    {
        if (value.Parent is Grid { Children: [TextBlock heading, _] })
            heading.Text = label;
    }

    private static T Named<T>(T control, string? suffix = null) where T : Control
    {
        AutomationProperties.SetAutomationId(control, suffix is null ? AutomationPrefix : $"{AutomationPrefix}.{suffix}");
        return control;
    }
}
