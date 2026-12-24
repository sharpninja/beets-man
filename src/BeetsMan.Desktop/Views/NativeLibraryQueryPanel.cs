using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.NativeManagement;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Host.Contracts.V1;
using Microsoft.Extensions.Logging;

namespace BeetsMan.Desktop.Views;

/// <summary>Opens the approved native search and information surfaces for the current Library owner.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query and ac-inspection keep the shared grid and scoped Toolkit commands as the action owners.</remarks>
internal sealed partial class NativeLibraryQueryPanel
{
    internal const string Prefix = "Library.Native";
    private readonly NativeLibraryViewModel model;
    private readonly LibraryViewModel library;
    private readonly ILogger logger;
    private readonly Func<PreviewReadNativeFileTags, Task>? openReadTags;
    private readonly Func<bool, Task>? openReviewEdits;
    private readonly StackPanel search;
    private readonly Control editor;
    private readonly TextBox terms = Named(new TextBox
    {
        PlaceholderText = "Search terms", MinWidth = 140, HorizontalAlignment = HorizontalAlignment.Stretch
    }, "Query.Terms");
    private readonly ComboBox kind = Named(new ComboBox
    {
        ItemsSource = new[] { "Tracks", "Albums" }, SelectedIndex = 0, MinWidth = 100
    }, "Query.Kind");
    private readonly Button submit = Action("Search", "Query.Submit");
    private readonly Button selectFiltered = Action("Select filtered results", "Query.SelectFiltered", primary: true);
    private readonly Button reviewEdits = Action("Review edits", "Query.ReviewEdits");
    private readonly TextBlock queryError = Value("Query.Error");
    private readonly TextBlock queryState = Value("Query.Current");
    private readonly TextBlock selectionStatus = Value("Query.Selection");
    private Guid? entireSelection;
    private NativeCatalogScope? presentedOwner;
    private bool editing;
    private bool mounted;

    internal NativeLibraryQueryPanel(NativeLibraryViewModel model, LibraryViewModel library, ILogger logger,
        Func<PreviewReadNativeFileTags, Task>? openReadTags = null, Func<bool, Task>? openReviewEdits = null)
    {
        this.model = model;
        this.library = library;
        this.logger = logger;
        this.openReadTags = openReadTags;
        this.openReviewEdits = openReviewEdits;

        var openSearch = Action("Library search", "OpenQuery");
        var openInformation = Action("Library information", "OpenInspection");
        AutomationProperties.SetName(terms, "Native search terms");
        AutomationProperties.SetName(kind, "Search tracks or albums");
        ToolTip.SetTip(terms, "Use quotes around a value containing spaces. Beets applies field, range and sort terms.");
        editor = ArrangeQueryEditor();
        search = Named(new StackPanel
        {
            Children =
            {
                Heading("Library search"), editor, queryError, queryState,
                Actions(selectFiltered, reviewEdits), selectionStatus
            }
        }.WithSpacing(gap: 8), "Query");
        Toolbar = Named(new StackPanel { Children = { Actions(openSearch, openInformation), search } }.WithSpacing(gap: 8), "Toolbar");
        Dialog = BuildInformation();
        openSearch.Click += (_, _) =>
        {
            editing = !editing;
            Dialog.IsVisible = false;
            Project();
            if (editing)
                Dispatcher.UIThread.Post(() => terms.Focus());
        };
        Observe(openInformation, OpenInformationAsync);
        Observe(submit, SearchAsync);
        Observe(selectFiltered, SelectFilteredAsync);
        Observe(reviewEdits, () => openReviewEdits?.Invoke(library.MusicResult?.ResultId == entireSelection) ?? Task.CompletedTask);
        terms.KeyDown += async (_, args) =>
        {
            if (args.Key == Key.Enter && submit.IsEffectivelyEnabled)
            {
                args.Handled = true;
                await RunAsync(SearchAsync);
            }
        };
        Toolbar.AttachedToVisualTree += (_, _) => SetMounted(true);
        Toolbar.DetachedFromVisualTree += (_, _) => SetMounted(false);
        Project();
    }

    internal Control Toolbar { get; }
    internal Border Dialog { get; }
    internal event Action<MusicGridSelection>? FilteredSelectionResolved;

    internal void CloseInformation()
    {
        Dialog.IsVisible = false;
        Project();
    }

    private Control ArrangeQueryEditor()
    {
        var editor = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), RowDefinitions = new RowDefinitions("Auto,Auto"),
            Children = { kind, terms, submit }
        }.WithSpacing(rowGap: 6, columnGap: 8);
        Grid.SetColumn(terms, 1);
        Grid.SetColumn(submit, 2);
        editor.SizeChanged += (_, args) =>
        {
            var narrow = args.NewSize.Width < 420;
            Grid.SetRow(kind, narrow ? 1 : 0);
            Grid.SetColumn(terms, narrow ? 0 : 1);
            Grid.SetColumnSpan(terms, narrow ? 3 : 1);
            Grid.SetRow(submit, narrow ? 1 : 0);
        };
        return editor;
    }

    private async Task SearchAsync()
    {
        if (model.Catalog is not { } owner)
            return;
        if (!TryReadTerms(terms.Text ?? string.Empty, out var requested))
        {
            searchError = "Close the quoted search term to continue.";
            Project();
            return;
        }
        searchError = null;
        queryError.IsVisible = false;
        var entity = kind.SelectedIndex == 1 ? NativeEntityKind.Album : NativeEntityKind.Item;
        var request = new OpenNativeMusicGrid(Guid.Empty, owner, entity, requested);
        if (model.OpenQueryCommand.CanExecute(request))
            await model.OpenQueryCommand.ExecuteAsync(request);
        if (model.Catalog == owner && library.HasActionableMusicResult &&
            library.MusicResult?.NativeQuery is { } accepted && accepted.Kind == entity && accepted.Terms.SequenceEqual(requested))
            editing = false;
        Project();
    }

    private async Task SelectFilteredAsync()
    {
        if (library.MusicResult is not { NativeQuery: not null } result || !library.HasActionableMusicResult)
            return;
        var input = new MusicGridSelectionInput(result.ResultId, [], []) { EntireResult = true };
        if (library.SelectMusicGridCommand.CanExecute(input))
            await library.SelectMusicGridCommand.ExecuteAsync(input);
        if (library.MusicResult?.ResultId == result.ResultId &&
            library.MusicSelection is { } selection && selection.ResultId == result.ResultId && selection.Rows.Length == result.Count)
        {
            entireSelection = result.ResultId;
            FilteredSelectionResolved?.Invoke(selection);
        }
        Project();
    }

    private string? searchError;

    private void SetMounted(bool value)
    {
        if (mounted == value)
            return;
        mounted = value;
        if (mounted)
        {
            model.PropertyChanged += ModelChanged;
            library.PropertyChanged += ModelChanged;
        }
        else
        {
            model.PropertyChanged -= ModelChanged;
            library.PropertyChanged -= ModelChanged;
            Dialog.IsVisible = false;
        }
        Project();
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs args) => Project();

    private void Project()
    {
        var owner = model.Catalog;
        if (presentedOwner != owner)
        {
            presentedOwner = owner;
            entireSelection = null;
            terms.Text = string.Empty;
            editing = false;
            searchError = null;
            Dialog.IsVisible = false;
        }
        Toolbar.IsVisible = owner is not null;
        var result = library.MusicResult;
        var accepted = library.HasActionableMusicResult && result is { NativeQuery: not null };
        var selection = accepted && library.MusicSelection?.ResultId == result!.ResultId ? library.MusicSelection : null;
        search.IsVisible = !Dialog.IsVisible && (editing || accepted);
        editor.IsVisible = editing;
        submit.IsEnabled = model.Catalog is not null && !model.IsInteractionBlocked;
        queryState.Text = accepted ? string.Join(" · ", result!.NativeQuery!.Terms) : string.Empty;
        queryState.IsVisible = !editing && !string.IsNullOrEmpty(queryState.Text);
        var failure = library.Failure;
        queryError.Text = searchError ?? (editing && failure?.Issues.Any(issue =>
            issue.Code == "native-query-terms-invalid") == true ? "Review the search terms and try again." : string.Empty);
        queryError.IsVisible = !string.IsNullOrEmpty(queryError.Text);
        selectFiltered.IsVisible = accepted;
        selectFiltered.IsEnabled = accepted && result!.Count > 0 && !model.IsInteractionBlocked;
        reviewEdits.IsVisible = accepted && openReviewEdits is not null;
        reviewEdits.IsEnabled = selection?.Rows.Length > 0 && !model.IsInteractionBlocked;
        if (selection?.ResultId != entireSelection || selection?.Rows.Length != result?.Count)
            entireSelection = null;
        selectionStatus.Text = DescribeSelection(result, selection, entireSelection.HasValue);
        selectionStatus.IsVisible = !string.IsNullOrEmpty(selectionStatus.Text);
        ProjectInformation();
    }

    private static string DescribeSelection(MusicGridResult? result, MusicGridSelection? selection, bool entire)
    {
        if (result?.NativeQuery is not { } query || selection is null || selection.Rows.IsEmpty)
            return string.Empty;
        var tracks = selection.Rows.SelectMany(row => row.Record.TrackIds).Distinct().Count();
        var count = $"{tracks:N0} {(tracks == 1 ? "track" : "tracks")} selected";
        if (query.Kind == NativeEntityKind.Item)
            return count;
        var albums = selection.Rows.Length;
        return $"{albums:N0} {(albums == 1 ? "album" : "albums")} and {(entire ? "all " : string.Empty)}{count}";
    }

    private void Observe(Button button, Func<Task> action) =>
        button.Click += async (_, _) => await RunAsync(action);

    private async Task RunAsync(Func<Task> action)
    {
        try { await action(); }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            logger.LogError(error, "Native Library action failed.");
            if (Dialog.IsVisible)
                SetInformationFailure("The Library action could not finish. Try again.");
            else
            {
                searchError = "The Library action could not finish. Try again.";
                Project();
            }
        }
    }

    private static Button Action(string text, string id, bool primary = false)
    {
        var button = Named(new Button { Content = text }, id);
        if (primary)
            button.Classes.Add("accent");
        return button;
    }

    private static WrapPanel Actions(params Button[] buttons)
    {
        var row = new WrapPanel();
        foreach (var button in buttons)
        {
            button.Margin = new Thickness(0, 0, 8, 4);
            row.Children.Add(button);
        }
        return row;
    }

    private static TextBlock Heading(string text) =>
        new() { Text = text, FontSize = 23, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap };

    private static TextBlock Value(string id) => Named(new TextBlock { TextWrapping = TextWrapping.Wrap }, id);

    private static T Named<T>(T control, string id) where T : Control
    {
        AutomationProperties.SetAutomationId(control, $"{Prefix}.{id}");
        return control;
    }
}
