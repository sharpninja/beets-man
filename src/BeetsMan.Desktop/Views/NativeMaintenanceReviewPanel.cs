using System.Collections.Immutable;
using System.ComponentModel;
using System.Globalization;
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
using Microsoft.Extensions.Logging.Abstractions;

namespace BeetsMan.Desktop.Views;

/// <summary>Hosts exact native library review and file-tag direction through the existing shared music selection.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-bulk-review, ac-organize-remove and ac-native-update-write, use case 20029.</remarks>
internal sealed partial class NativeMaintenanceReviewPanel
{
    private readonly NativeLibraryViewModel model;
    private readonly LibraryViewModel library;
    private readonly ILogger logger;
    private readonly StackPanel body = new StackPanel().WithSpacing(gap: 12);
    private readonly ScrollViewer scroll;
    private readonly Button bulk;
    private readonly Button organize;
    private readonly Button operations;
    private readonly Button fileTags;
    private readonly ComboBox field = Named(new ComboBox { ItemsSource = new[] { "Genre", "Year" }, SelectedIndex = 0 }, "Field");
    private readonly ComboBox targetKind = Named(new ComboBox { ItemsSource = new[] { "Albums", "Tracks" }, SelectedIndex = 0 }, "FieldTarget");
    private readonly ComboBox direction = Named(new ComboBox { ItemsSource = new[] { "Catalog tags to files", "Catalog only" }, SelectedIndex = 0 }, "Direction");
    private readonly TextBox fieldValue = Named(new TextBox { MaxLength = 1024, PlaceholderText = "New value" }, "FieldValue");
    private readonly List<(Button Button, bool Available)> dialogActions = [];
    private readonly TextBox repointPath = Named(new TextBox { MaxLength = 4096, PlaceholderText = "Path relative to the Music folder" }, "RepointPath");
    private Page page;
    private SelectionPin? pinned;
    private OpenNativeMaintenanceReview? draft;
    private NativeCatalogScope? owner;
    private Guid? visibleTagReview;
    private string? localIssue;
    private Cursor? wait;
    private bool busy;
    private bool refreshed;
    private bool rendering;

    /// <summary>Creates the shared toolbar and overlay mounted in the Library workspace.</summary>
    internal NativeMaintenanceReviewPanel(NativeLibraryViewModel model, LibraryViewModel library, ILogger? logger = null)
    {
        this.model = model;
        this.library = library;
        this.logger = logger ?? NullLogger.Instance;
        bulk = Action("Edit native tags", "Toolbar.Edit", () => BeginBulkReviewAsync(entire: false));
        organize = Action("Organize files", "Toolbar.Organize", () => OpenChoiceAsync(Page.Organization));
        operations = Action("Library operations", "Toolbar.Operations", () => OpenChoiceAsync(Page.Operations));
        fileTags = Action("File tags", "Toolbar.FileTags", () => OpenChoiceAsync(Page.TagDirection));
        AutomationProperties.SetName(field, "Field");
        AutomationProperties.SetName(targetKind, "Update targets");
        AutomationProperties.SetName(direction, "Write direction");
        AutomationProperties.SetName(fieldValue, "New value");
        AutomationProperties.SetName(repointPath, "Existing destination");
        Toolbar = Named(Actions(bulk, organize, operations, fileTags), "Toolbar");
        scroll = new ScrollViewer { Content = body };
        Dialog = Named(WorkspaceDialog.Frame(scroll, maxWidth: 980, centered: true), "Dialog");
        Dialog.IsVisible = false;
        Dialog.KeyDown += async (_, args) =>
        {
            if (args.Key == Key.Escape && Dialog.IsVisible && !Blocked)
            {
                args.Handled = true;
                await RunAsync(CancelAsync);
            }
        };
        Toolbar.AttachedToVisualTree += (_, _) =>
        {
            model.PropertyChanged += ModelChanged;
            library.PropertyChanged += SelectionChanged;
            UpdateInteraction();
        };
        Toolbar.DetachedFromVisualTree += (_, _) =>
        {
            model.PropertyChanged -= ModelChanged;
            library.PropertyChanged -= SelectionChanged;
            ClearWait();
        };
        UpdateInteraction();
    }

    /// <summary>Exposes the native actions for the active Library result.</summary>
    internal Control Toolbar { get; }

    /// <summary>Exposes the shared Library review overlay.</summary>
    internal Border Dialog { get; }

    /// <summary>Opens bulk edits for the ordered selection or the explicitly selected full filtered result.</summary>
    internal Task OpenBulkReviewAsync(bool entire) => RunAsync(() => BeginBulkReviewAsync(entire));

    private async Task BeginBulkReviewAsync(bool entire)
    {
        if (await PinCurrentSelectionAsync(entire) is not { } accepted)
            return;
        pinned = accepted;
        targetKind.SelectedIndex = library.MusicResult?.Category == CatalogCategory.Albums || entire ? 0 : 1;
        direction.SelectedIndex = 0;
        Reset(Page.Edit);
        fieldValue.Text = null;
    }

    /// <summary>Opens a typed, separately reviewed read from the selected audio file to the catalog.</summary>
    internal Task OpenReadTagsAsync(PreviewReadNativeFileTags request) => RunAsync(async () =>
    {
        Reset(Page.Tags);
        var prior = model.TagReview?.ReviewId;
        await model.ReviewReadFileTagsCommand.ExecuteAsync(request);
        if (model.TagReview?.ReviewId != prior)
            visibleTagReview = model.TagReview?.ReviewId;
    });

    private bool Blocked => busy || model.IsInteractionBlocked || model.IsWriting;

    private async Task OpenChoiceAsync(Page choice)
    {
        if (await PinCurrentSelectionAsync(entire: false) is not { } accepted)
            return;
        pinned = accepted;
        repointPath.Text = null;
        Reset(choice);
    }

    private async Task<SelectionPin?> PinCurrentSelectionAsync(bool entire)
    {
        if (model.Catalog is not { } selected || library.CurrentNativeSelection(entire) is not { } request)
            return null;
        var resolution = await library.ResolveMusicSelectionAsync(new(request.ResultId, request.RowKeys, request.GroupIds)
        {
            EntireResult = request.EntireResult
        }, CancellationToken.None, preserveFailure: true);
        if (model.Catalog != selected || resolution is null || resolution.Rows.IsDefaultOrEmpty)
            return null;
        var rows = resolution.Rows;
        var roots = rows.Select(row => row.Key).ToImmutableArray();
        var recordings = rows.SelectMany(row => row.Record.TrackIds).Distinct().ToImmutableArray();
        return recordings.IsEmpty ? null : new(selected, request with { RowKeys = roots, GroupIds = [], EntireResult = false }, recordings,
            rows);
    }

    private async Task EditAsync()
    {
        if (pinned is not { } selection || string.IsNullOrWhiteSpace(fieldValue.Text))
        {
            localIssue = "Enter a value for the selected field.";
            return;
        }
        var value = fieldValue.Text.Trim();
        var kind = targetKind.SelectedIndex == 0 ? NativeEntityKind.Album : NativeEntityKind.Item;
        var genre = field.SelectedIndex == 0;
        if (!genre)
        {
            if (!uint.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var year) || year > 9999)
            {
                localIssue = "Enter a year from 0 to 9999.";
                return;
            }
            value = year.ToString(CultureInfo.InvariantCulture);
        }

        var proposed = new NativeField(genre ? "genre" : "year", genre ? NativeFieldKind.Text : NativeFieldKind.Integer, value);
        if (direction.SelectedIndex == 1)
            await ReviewCatalogFieldsAsync(selection, kind, proposed);
        else
            await PreviewAsync(new(selection.Request, NativeMaintenanceAction.WriteCatalogTags, [new(kind, proposed)]));
    }

    private async Task ReviewCatalogFieldsAsync(SelectionPin selection, NativeEntityKind kind, NativeField value)
    {
        var albums = library.MusicResult?.Category == CatalogCategory.Albums;
        if (albums != (kind == NativeEntityKind.Album) || selection.Roots.Any(row => (row.Record.NativeEntityRevision ?? 0) <= 0))
        {
            localIssue = kind == NativeEntityKind.Album ? "Select the exact rows in Albums to review catalog fields." :
                "Select the exact rows in Tracks to review catalog fields.";
            return;
        }

        var expected = selection.Roots.Select(row => new NativeCatalogTagEdit(
            new(selection.Owner, kind, row.Key.CatalogId, (row.Record.NativeEntityRevision ?? 0)), [value])).ToImmutableArray();
        var prior = model.TagReview?.ReviewId;
        await model.ReviewCatalogFieldsCommand.ExecuteAsync(new(expected));
        if (model.TagReview is { } review && review.ReviewId != prior)
        {
            visibleTagReview = review.ReviewId;
            page = Page.Tags;
            scroll.Offset = default;
        }
    }

    private async Task ChooseAsync(NativeMaintenanceAction action)
    {
        if (pinned is not { } selection)
            return;
        if (action == NativeMaintenanceAction.Repoint)
        {
            page = Page.Repoint;
            return;
        }
        await PreviewAsync(new(selection.Request, action, []));
    }

    private async Task RepointAsync()
    {
        if (pinned is not { Recordings.Length: 1 } selection || !NativeReplicaMedia.IsSafeRelativePath(repointPath.Text))
        {
            localIssue = "Choose one recording and enter an existing path relative to the Music folder.";
            return;
        }
        await PreviewAsync(new(selection.Request, NativeMaintenanceAction.Repoint, [], [new(selection.Recordings[0], repointPath.Text!)]));
    }

    private async Task PreviewAsync(OpenNativeMaintenanceReview request, bool nextEdition = false)
    {
        var previous = model.MaintenanceReview?.Version;
        await model.ReviewMaintenanceCommand.ExecuteAsync(request);
        if (model.MaintenanceReview is not { } reviewed || reviewed.Version == previous)
            return;
        draft = request;
        refreshed = nextEdition;
        page = Page.Review;
        scroll.Offset = default;
    }

    private async Task RefreshAsync()
    {
        if (draft is null || pinned is not { } original || model.Catalog != original.Owner)
            return;
        await model.RefreshCatalogCommand.ExecuteAsync(null);
        if (model.Catalog != original.Owner || !library.HasActionableMusicResult || library.MusicResult is not { } result)
        {
            localIssue = "The reviewed selection is unavailable. Make a new selection to continue.";
            return;
        }

        var resolved = await library.ResolveMusicSelectionAsync(new(result.ResultId, original.Request.RowKeys, []),
            CancellationToken.None, preserveFailure: true);
        if (resolved is null || !resolved.Rows.Select(row => row.Key).SequenceEqual(original.Request.RowKeys) ||
            !resolved.Rows.SelectMany(row => row.Record.TrackIds).Distinct().SequenceEqual(original.Recordings))
        {
            localIssue = "The reviewed selection changed. Cancel and select the exact recordings again.";
            return;
        }

        var selection = original.Request with { SurfaceId = result.SurfaceId, ResultId = result.ResultId };
        var prior = model.MaintenanceReview?.Version;
        await PreviewAsync(draft with { Selection = selection }, nextEdition: true);
        if (refreshed && model.MaintenanceReview?.Version != prior)
            pinned = original with { Request = selection };
    }

    private async Task NarrowOrganizationAsync(NativeMaintenanceItem target)
    {
        if (pinned is not { } current || library.MusicResult?.Category is not (CatalogCategory.Tracks or CatalogCategory.Search))
            return;
        var key = current.Request.RowKeys.FirstOrDefault(row => row.CatalogId == target.Entity.StableId);
        if (key is null)
            return;
        pinned = current with { Request = current.Request with { RowKeys = [key] }, Recordings = [target.Entity.StableId],
            Roots = [.. current.Roots.Where(row => row.Key == key)] };
        await ChooseAsync(NativeMaintenanceAction.Move);
    }

    private async Task OpenSelectedTagsAsync(bool writeFile)
    {
        if (pinned is not { SingleRoot: { } row, Recordings.Length: 1 } selection ||
            row.Record.NativeEntityRevision is not > 0 || library.MusicResult?.Category is not (CatalogCategory.Tracks or CatalogCategory.Search))
            return;
        var prior = model.TagReview?.ReviewId;
        var exact = new NativeCatalogTagTarget(selection.Owner, NativeEntityKind.Item, selection.Recordings[0], row.Record.NativeEntityRevision.Value);
        if (writeFile)
            await model.ReviewWriteFileTagsCommand.ExecuteAsync(new(exact, ["genre", "year"]));
        else
            await model.ReviewReadFileTagsCommand.ExecuteAsync(new(exact, ["genre", "year"]));
        if (model.TagReview is { } review && review.ReviewId != prior)
        {
            visibleTagReview = review.ReviewId;
            page = Page.Tags;
        }
    }

    private async Task CancelAsync()
    {
        if (page == Page.Paths)
        {
            page = Page.Review;
            scroll.Offset = default;
            return;
        }
        if (page == Page.Review && model.MaintenanceReview is { } current && model.MaintenanceResult?.Status is not
                (NativeMaintenanceStatus.Applied or NativeMaintenanceStatus.Staged))
        {
            await model.CancelMaintenanceCommand.ExecuteAsync(null);
            if (model.MaintenanceReview?.Version == current.Version && model.Failure?.CanRetry == true)
                return;
        }
        if (page == Page.Tags && model.TagReview?.ReviewId == visibleTagReview && model.TagReceipt is null)
            await model.CancelTagsCommand.ExecuteAsync(null);
        Close();
    }

    private void Reset(Page next)
    {
        owner = model.Catalog;
        page = next;
        draft = null;
        visibleTagReview = null;
        localIssue = null;
        refreshed = false;
        Dialog.IsVisible = true;
        scroll.Offset = default;
    }

    private void Close()
    {
        page = Page.Closed;
        pinned = null;
        draft = null;
        visibleTagReview = null;
        localIssue = null;
        Dialog.IsVisible = false;
        ClearWait();
    }

    private async Task RunAsync(Func<Task> action)
    {
        if (Blocked)
            return;
        busy = true;
        localIssue = null;
        UpdateInteraction();
        try
        {
            await action();
        }
        catch (OperationCanceledException)
        {
            localIssue = "The current review was interrupted.";
        }
        catch (Exception error)
        {
            logger.LogError(error, "A native maintenance review action failed.");
            localIssue = "The current review could not be completed. Retry the action.";
        }
        finally
        {
            busy = false;
            Render();
            UpdateInteraction();
        }
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => ModelChanged(sender, args));
            return;
        }
        if (Dialog.IsVisible && owner != model.Catalog)
            Close();
        else if (Dialog.IsVisible && !busy)
            Render();
        UpdateInteraction();
    }

    private void SelectionChanged(object? sender, PropertyChangedEventArgs args) => UpdateInteraction();

    private void UpdateInteraction()
    {
        Toolbar.IsVisible = model.Catalog is not null;
        var selected = model.Catalog is not null && library.HasActionableMusicResult && library.CurrentNativeSelection(entire: false) is not null;
        bulk.IsEnabled = organize.IsEnabled = operations.IsEnabled = selected && !Blocked;
        fileTags.IsEnabled = selected && !Blocked && library.MusicResult?.Category is CatalogCategory.Tracks or CatalogCategory.Search;
        body.IsEnabled = !Blocked;
        foreach (var (button, available) in dialogActions)
            button.IsEnabled = available && !Blocked;
        if (Dialog.IsVisible && Blocked && TopLevel.GetTopLevel(Dialog) is not null)
            Dialog.Cursor = wait ??= new Cursor(StandardCursorType.Wait);
        else
            ClearWait();
    }

    private void ClearWait()
    {
        if (wait is not { } cursor)
            return;
        Dialog.ClearValue(InputElement.CursorProperty);
        wait = null;
        cursor.Dispose();
    }

    private Button Action(string caption, string id, Func<Task> command, bool primary = false, bool enabled = true)
    {
        var button = Named(new Button { Content = caption, IsEnabled = enabled }, id);
        if (primary)
            button.Classes.Add("accent");
        if (rendering)
            dialogActions.Add((button, enabled));
        button.Click += async (_, _) => await RunAsync(command);
        return button;
    }

    private static T Named<T>(T control, string id) where T : Control
    {
        AutomationProperties.SetAutomationId(control, "NativeMaintenance." + id);
        return control;
    }

    private sealed record SelectionPin(NativeCatalogScope Owner, ResolveMusicGridSelection Request, ImmutableArray<Guid> Recordings,
        ImmutableArray<MusicGridRow> Roots)
    {
        internal MusicGridRow? SingleRoot => Roots.Length == 1 ? Roots[0] : null;
    }

    private enum Page { Closed, Edit, Organization, Operations, Repoint, Review, Paths, TagDirection, Tags }
}
