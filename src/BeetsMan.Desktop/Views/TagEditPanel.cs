using System.Collections.Immutable;
using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Presentation;

namespace BeetsMan.Desktop.Views;

/// <summary>Shows and edits the selected track's eight host-supported tag fields.</summary>
/// <remarks>2026-11-26: Bind SCR39 and STB08 to revision-pinned tag saves for FR-BEETS-001#ac-edit and local staging for FR-LIBRARY-002#ac-batch-local.</remarks>
/// <remarks>2026-11-27: Bind app-owned spacing to the accepted layout for TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout.</remarks>
internal sealed class TagEditPanel
{
    private const string CloseGlyph = "M 2,0 L 8,6 L 14,0 L 16,2 L 10,8 L 16,14 L 14,16 L 8,10 L 2,16 L 0,14 L 6,8 L 0,2 Z";
    private static readonly (string Key, string Label)[] Titles =
    [
        ("title", "Track title"), ("artist", "Artist"), ("albumartist", "Album artist"), ("album", "Album"),
        ("year", "Year"), ("disc", "Disc"), ("track", "Track"), ("genre", "Genre")
    ];
    private readonly TagEditViewModel model;
    private readonly ShellViewModel shell;
    private readonly Func<LibraryJobReceipt, Guid, ImmutableArray<(string Key, string Label)>, Task> followJob;
    private readonly Dictionary<string, TextBox> fields = new(StringComparer.Ordinal);
    private readonly TextBlock revision = new();
    private readonly TextBlock feedback = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button save;
    private readonly Button cancel;
    private readonly Button close;
    private Guid? selection;
    private TrackTagSnapshot? displayed;
    private bool loading;
    private bool projecting;
    private Cursor? wait;

    /// <summary>Connects the modal and its catalog entry point to the existing command owners.</summary>
    internal TagEditPanel(TagEditViewModel model, ShellViewModel shell,
        Func<LibraryJobReceipt, Guid, ImmutableArray<(string Key, string Label)>, Task> followJob)
    {
        this.model = model;
        this.shell = shell;
        this.followJob = followJob;
        OpenButton = Action("Edit tags", "Library.EditTags", "M 2,10 L 10,2 L 14,6 L 6,14 L 1,15 Z M 9,3 L 13,7", OpenAsync);
        save = Action("Save tags", "SCR39.C01", LibraryView.SaveGlyph, SaveAsync);
        cancel = Action("Cancel tag edits", "SCR39.C02", CloseGlyph, CancelAsync);
        close = Action("Close Edit Tags", "TagEdit.Close", CloseGlyph, CancelAsync);
        var heading = new TextBlock { Text = "Edit Tags", FontSize = 24, FontWeight = FontWeight.SemiBold };
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { heading, close } };
        Grid.SetColumn(close, 1);
        AutomationProperties.SetAutomationId(revision, "TagEdit.Revision");
        AutomationProperties.SetAutomationId(feedback, "TagEdit.Feedback");
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Children = { cancel, save } }.WithSpacing(gap: 8);
        var content = new StackPanel { Children = { header, revision, MakeFields([Titles[0]]), MakeFields(Titles[1..3]),
            MakeFields(Titles[3..5]), MakeFields(Titles[5..]), feedback, actions } }.WithSpacing(gap: 10);
        Dialog = WorkspaceDialog.Frame(new ScrollViewer { Content = content }, maxWidth: 680, centered: true);
        AutomationProperties.SetAutomationId(Dialog, "TagEdit.Dialog");
        AutomationProperties.SetName(Dialog, "Edit Tags");
        Dialog.AttachedToVisualTree += (_, _) =>
        {
            model.PropertyChanged += Changed;
            model.SaveCommand.CanExecuteChanged += SaveAvailabilityChanged;
            shell.PropertyChanged += Changed;
            Project();
        };
        Dialog.DetachedFromVisualTree += (_, _) =>
        {
            model.PropertyChanged -= Changed;
            model.SaveCommand.CanExecuteChanged -= SaveAvailabilityChanged;
            shell.PropertyChanged -= Changed;
            SetWait(false);
        };
        Project();
    }

    /// <summary>Gets the icon-only track toolbar action.</summary>
    internal Button OpenButton { get; }

    /// <summary>Gets the window-owned tag editor overlay.</summary>
    internal Border Dialog { get; }

    /// <summary>Enables editing only for the single track selected in the Details grid.</summary>
    internal void SetSelection(Guid? trackId)
    {
        selection = trackId;
        OpenButton.IsEnabled = trackId is { } id && id != Guid.Empty && !loading;
    }

    /// <summary>Opens a fresh revision for the selection that initiated the edit.</summary>
    private async Task OpenAsync()
    {
        if (selection is not { } selected || loading || shell.State is not { Overlays.IsEmpty: true })
            return;
        loading = true;
        model.ResetDraft();
        Project();
        try
        {
            await shell.OpenOverlayAsync(model.Scope.OwnerId, new OverlayIntent.EditTags(selected), CancellationToken.None);
            if (Overlay() is not null)
                await model.OpenCommand.ExecuteAsync(selected);
        }
        finally
        {
            loading = false;
            Project();
        }
    }

    /// <summary>Shows the accepted result only for the save initiated by the still-current dialog.</summary>
    /// <remarks>2026-12-28: Fence save completion after the tag editor retires for FR-BEETS-001#ac-edit and FR-LIBRARY-002#ac-batch-local.</remarks>
    internal async Task SaveAsync()
    {
        if (Overlay() is not { } overlay || model.Track is not { } track || !model.SaveCommand.CanExecute(null))
            return;
        var scope = model.Scope;
        var labels = Titles.Where(field => model.Changes.ContainsKey(field.Key)).ToImmutableArray();
        await model.SaveCommand.ExecuteAsync(null);
        if (!Owns(scope) || model.Failure is not null || Overlay()?.OverlayId != overlay.OverlayId ||
            model.AcceptedJob is null && model.StagedEdit is null)
            return;
        var receipt = model.AcceptedJob;
        await shell.CloseDialogCommand.ExecuteAsync(overlay.OverlayId);
        if (!Owns(scope) || Overlay() is not null)
            return;
        model.ResetDraft();
        if (receipt is not null && shell.State is { Route.Workspace: Workspace.Library, Overlays.IsEmpty: true })
            await followJob(receipt, track.TrackId, labels);
    }

    /// <summary>Discards the visible draft without submitting any tag edit.</summary>
    /// <remarks>2026-12-28: Keep cancel completion within the editor scope for FR-BEETS-001#ac-edit.</remarks>
    private async Task CancelAsync()
    {
        if (Overlay() is not { } overlay || loading || model.IsWriting)
            return;
        var scope = model.Scope;
        await shell.CancelDialogCommand.ExecuteAsync(overlay.OverlayId);
        if (Owns(scope) && Overlay() is null)
            model.ResetDraft();
    }

    /// <summary>Checks that the live shell still owns the editor epoch that initiated a command.</summary>
    /// <remarks>2026-12-28: Reject obsolete continuations for FR-BEETS-001#ac-edit.</remarks>
    private bool Owns(PresentationScope scope) => shell.IsActive && model.IsActive && model.Scope == scope;

    /// <summary>Projects only the currently owned track and leaves an unsuccessful draft editable.</summary>
    private void Project()
    {
        var overlay = Overlay();
        var track = overlay?.Intent is OverlayIntent.EditTags intent && model.Track?.TrackId == intent.TrackId ? model.Track : null;
        if (displayed != track)
        {
            displayed = track;
            projecting = true;
            foreach (var (key, field) in fields)
                field.Text = model.Changes.TryGetValue(key, out var proposed) ? proposed : track?.Tags.GetValueOrDefault(key);
            projecting = false;
        }
        var blocked = loading || model.IsWriting;
        Dialog.IsVisible = overlay is not null;
        revision.Text = track is null ? loading ? "Loading track tags…" : "Track tags unavailable." :
            $"{track.Tags.GetValueOrDefault("title") ?? "Track"} · Editing catalog revision {track.CatalogRevision}";
        feedback.Text = model.Failure is { } failure ? failure.Issues.FirstOrDefault()?.Code ?? failure.Code ?? "Could not save track tags." : string.Empty;
        feedback.IsVisible = !string.IsNullOrEmpty(feedback.Text);
        foreach (var field in fields.Values)
            field.IsEnabled = track is not null && !blocked;
        save.IsEnabled = track is not null && model.SaveCommand.CanExecute(null) && !blocked;
        cancel.IsEnabled = close.IsEnabled = !blocked;
        SetSelection(selection);
        SetWait(overlay is not null && blocked && TopLevel.GetTopLevel(Dialog) is not null);
    }

    private OverlayState? Overlay() => shell.State is { Overlays.IsEmpty: false } state && state.Overlays[^1] is
        { Intent: OverlayIntent.EditTags } overlay && overlay.OwnerId == model.Scope.OwnerId ? overlay : null;

    private void Changed(object? sender, PropertyChangedEventArgs args) => Project();
    /// <summary>Restores Save availability when the asynchronous command finishes its own cleanup.</summary>
    /// <remarks>2026-11-26: Enable a retry after an uncertain response for FR-BEETS-001#ac-recover.</remarks>
    private void SaveAvailabilityChanged(object? sender, EventArgs args) => Dispatcher.UIThread.Post(Project);

    private void SetWait(bool blocked)
    {
        if (blocked)
            Dialog.Cursor = wait ??= new Cursor(StandardCursorType.Wait);
        else if (wait is { } cursor)
        {
            Dialog.ClearValue(InputElement.CursorProperty);
            cursor.Dispose();
            wait = null;
        }
    }

    /// <summary>Builds one row of labelled tag inputs and collects only actual changes from the baseline.</summary>
    private Grid MakeFields((string Key, string Label)[] row)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(string.Join(',', row.Select(_ => "*"))) }.WithSpacing(columnGap: 12);
        for (var index = 0; index < row.Length; index++)
        {
            var (key, label) = row[index];
            var field = new TextBox { MaxLength = 4096 };
            AutomationProperties.SetName(field, label);
            AutomationProperties.SetAutomationId(field, "TagEdit." + key);
            fields.Add(key, field);
            field.TextChanged += (_, _) =>
            {
                if (projecting || displayed is not { } baseline || model.IsWriting)
                    return;
                var value = string.IsNullOrEmpty(field.Text) ? null : field.Text;
                var saved = baseline.Tags.GetValueOrDefault(key);
                model.Changes = value == (string.IsNullOrEmpty(saved) ? null : saved)
                    ? model.Changes.Remove(key) : model.Changes.SetItem(key, value);
            };
            var cell = new StackPanel { Children = { new TextBlock { Text = label }, field } }.WithSpacing(gap: 3);
            grid.Children.Add(cell);
            Grid.SetColumn(cell, index);
        }
        return grid;
    }

    private static Button Action(string label, string id, string glyph, Func<Task> run)
    {
        var button = LibraryView.IconButton(label, id, glyph, null);
        button.Click += async (_, _) => await run();
        return button;
    }
}
