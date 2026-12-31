using System.Collections.Immutable;
using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Presentation;

namespace BeetsMan.Desktop.Views;

/// <summary>Shows the active queue as a Library list or an expanded Details table using one command owner.</summary>
/// <remarks>2026-11-26: Bind SCR13 and STB03–STB04 for FR-PLAYER-001#ac-queue-autosave, ac-transport and FR-DISPATCH-001#ac-wait-pointer.</remarks>
/// <remarks>2026-11-26: Sort and resize the queue and play the row's occurrence on double-click for FR-PLAYER-001#ac-transport.</remarks>
/// <remarks>2026-11-27: Bind app-owned spacing to the accepted layout for TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout.</remarks>
internal sealed class QueueView : UserControl
{
    private static readonly DataFormat<EntryDrag> ReorderFormat = DataFormat.CreateInProcessFormat<EntryDrag>("beets-man/queue-entry");
    private readonly QueueViewModel model;
    private readonly PlaylistDraftViewModel draft;
    private readonly Func<Guid, CatalogRow?> metadata;
    private readonly TextBlock caption = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly ToggleSwitch autoSave = new() { OnContent = "Auto-save playlist", OffContent = "Auto-save playlist" };
    private readonly MusicGroupingPicker grouping;
    private readonly List<QueueRow> queueRows = [];
    private readonly DataGridCollectionView sortedRows;
    private readonly MusicGridControl<QueueRow> rows = new();
    private readonly Button remove;
    private readonly Button save;
    private readonly Button manual;
    private readonly Button playChecked;
    private ImmutableArray<QueueEntry> displayed;
    private long displayedRevision;
    private CatalogGrouping displayedGrouping;
    private Cursor? wait;
    private bool replacingRows;

    /// <summary>Creates the queue presentation without taking a separate playback snapshot.</summary>
    /// <remarks>2026-11-27: Keep the Move and Length headings readable with resizable columns for FR-PLAYER-001#ac-transport.</remarks>
    /// <remarks>2026-11-27: Share the local Group by choice between both queue layouts for FR-LIBRARY-003#ac-music-grouping.</remarks>
    /// <remarks>2026-11-27: Fit and wrap columns in both Queue layouts for FR-LIBRARY-003#ac-fit-and-wrap.</remarks>
    /// <remarks>2026-12-29: Show the Manual queue action for FR-PLAYQUEUE-001#ac-checked-occurrence.</remarks>
    internal QueueView(QueueViewModel model, PlaylistDraftViewModel draft, Func<Guid, CatalogRow?> metadata, bool compact,
        Action revealDraft, LibraryViewModel? ratings = null)
    {
        this.model = model;
        this.draft = draft;
        this.metadata = metadata;
        grouping = new(compact ? "Library.Queue.GroupBy" : "Queue.GroupBy", () => model.Grouping, choice =>
        {
            model.GroupQueueCommand.Execute(choice);
            return Task.CompletedTask;
        });
        sortedRows = new(queueRows);
        rows.ItemsSource = sortedRows;
        AutomationProperties.SetAutomationId(this, compact ? "Library.Queue.Pane" : "Queue.Workspace");
        AutomationProperties.SetAutomationId(caption, "Queue.Caption");
        AutomationProperties.SetAutomationId(status, "Queue.SaveStatus");
        AutomationProperties.SetAutomationId(rows, "Queue.Order");
        AutomationProperties.SetName(rows, "Queue order");
        AutomationProperties.SetAutomationId(autoSave, compact ? "Library.Queue.AutoSave" : "SCR13.C03");
        AutomationProperties.SetName(autoSave, "Auto-save playlist");
        autoSave.Command = model.SetAutoSaveCommand;
        manual = new Button { Content = "Manual queue", Command = model.ReturnToManualCommand };
        AutomationProperties.SetAutomationId(manual, "Queue.ReturnToManual");
        playChecked = new Button { Content = "Play checked", Command = model.PlayCheckedCommand };
        AutomationProperties.SetAutomationId(playChecked, "Queue.PlayChecked");
        remove = LibraryView.IconButton("Remove from queue", compact ? "Library.Queue.Remove" : "SCR13.C02",
            "F0 M 3,1 H 9 V 3 H 12 V 4 H 0 V 3 H 3 Z M 2,5 H 10 L 9,12 H 3 Z", model.RemoveCommand);
        save = LibraryView.IconButton("Save as playlist", compact ? "Library.Queue.SaveAsPlaylist" : "Queue.SaveAsPlaylist", LibraryView.SaveGlyph, draft.CreateFromQueueCommand);
        save.Click += async (_, _) =>
        {
            var previous = draft.Draft?.DraftId;
            await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(() => { }, Avalonia.Threading.DispatcherPriority.Background);
            if (draft.CreateFromQueueCommand.ExecutionTask is { } action)
                await action;
            if (draft.Draft is { } created && created.DraftId != previous)
                revealDraft();
        };
        AddColumn("Move", nameof(QueueRow.Position), row => row.Position, 80, fixedWidth: true, sortPath: nameof(QueueRow.Index));
        const double checkWidth = 55;
        var checkColumn = new DataGridTemplateColumn
        {
            Header = "Play",
            Width = new(checkWidth),
            CanUserSort = false,
            CellTemplate = new FuncDataTemplate<QueueRow>((row, _) => row is null ? null : OccurrenceCheck(row))
        };
        rows.Columns.Add(checkColumn);
        rows.ColumnLayout.Add(checkColumn, templateWidth: checkWidth);
        AddColumn("Track", nameof(QueueRow.Title), row => row.Title, compact ? 165 : 2, fixedWidth: compact, textEms: 9.5);
        if (!compact)
        {
            AddColumn("Artist", nameof(QueueRow.Artist), row => row.Artist, 1, textEms: 8.5);
            AddColumn("Album", nameof(QueueRow.Album), row => row.Album, 1, textEms: 7);
            AddColumn("Length", nameof(QueueRow.Length), row => row.Length, 92, fixedWidth: true, sortPath: nameof(QueueRow.Duration));
        }
        if (ratings is not null)
            rows.AddRatingColumn(ratings, row => ratings.IsPersonalMusicCatalog ? row.Metadata : null, row => row.Entry.EntryId,
                compact ? "Library.Queue.Rating" : "Queue.Rating", $"{nameof(QueueRow.Metadata)}.{nameof(CatalogRow.Rating)}");
        rows.SelectionChanged += (_, _) =>
        {
            if (replacingRows)
                return;
            var selected = rows.OrderedSelection().Select(row => row.Entry.EntryId).ToHashSet();
            model.SelectedEntryIds = [.. displayed.Where(entry => selected.Contains(entry.EntryId)).Select(entry => entry.EntryId)];
        };
        rows.BindActivation(row => model.PlayEntryCommand.CanExecute(row.Entry.EntryId)
            ? model.PlayEntryCommand.ExecuteAsync(row.Entry.EntryId) : Task.CompletedTask, IsQueueInput);
        BindReorder();

        var panel = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto,Auto") }.WithSpacing(rowGap: 8);
        var title = new StackPanel
        {
            Children = { new TextBlock { Text = "Queue", FontSize = compact ? 22 : 29, FontWeight = FontWeight.SemiBold }, caption }
        }.WithSpacing(gap: 4);
        if (!compact && ratings is not null)
            title.Children.Add(CreateRatingRecovery(ratings));
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Children = { remove, save } }.WithSpacing(gap: 8);
        var options = new WrapPanel { Children = { grouping, autoSave, manual, playChecked } }.WithSpacing(itemGap: 8, lineGap: 8);
        Control[] controls = [title, options, rows, status, actions];
        for (var index = 0; index < controls.Length; index++)
        {
            Grid.SetRow(controls[index], index);
            panel.Children.Add(controls[index]);
        }
        Content = panel;
        AttachedToVisualTree += (_, _) =>
        {
            model.PropertyChanged += QueueChanged;
            draft.PropertyChanged += DraftChanged;
            Project();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            model.PropertyChanged -= QueueChanged;
            draft.PropertyChanged -= DraftChanged;
            SetWait(false);
        };
        Project();
    }

    /// <summary>Keeps exact-track recovery visible when the full Queue replaces Library Details.</summary>
    private Control CreateRatingRecovery(LibraryViewModel ratings)
    {
        var reload = TrackRatingRecovery.CreateReload(ratings, "Queue.Rating.Reload");
        var retry = new Button { Content = "Retry", Command = ratings.RetryRatingCommand, HorizontalAlignment = HorizontalAlignment.Left };
        AutomationProperties.SetAutomationId(retry, "Queue.Rating.Retry");
        var message = new TextBlock { TextWrapping = TextWrapping.Wrap };
        AutomationProperties.SetAutomationId(message, "Queue.Rating.Status");
        var feedback = new StackPanel { Children = { message, reload, retry } }.WithSpacing(gap: 4);
        void ProjectRecovery()
        {
            var staleTrack = ratings.StaleRatingTrack;
            var failure = ratings.RatingFailure;
            TrackRatingRecovery.ProjectReload(reload, staleTrack);
            retry.IsVisible = staleTrack is null && failure?.CanRetry == true;
            message.Text = staleTrack is not null ? TrackRatingRecovery.Message :
                failure?.Issues.FirstOrDefault()?.Code ?? failure?.Code ?? "The rating could not be changed.";
            feedback.IsVisible = failure is not null;
        }
        void RatingChanged(object? sender, PropertyChangedEventArgs args)
        {
            if (args.PropertyName == nameof(PresentationViewModel.Failure))
                ProjectRecovery();
        }
        feedback.AttachedToVisualTree += (_, _) =>
        {
            ratings.PropertyChanged += RatingChanged;
            ProjectRecovery();
        };
        feedback.DetachedFromVisualTree += (_, _) => ratings.PropertyChanged -= RatingChanged;
        ProjectRecovery();
        return feedback;
    }

    /// <summary>Updates metadata for the visible queue occurrences from catalog results.</summary>
    internal void RefreshMetadata() => ProjectRows(model.Queue?.Entries ?? []);

    /// <summary>Captures queue and backing revisions with the exact occurrence when a reorder begins.</summary>
    /// <remarks>2026-11-27: Grouped views cannot originate a reorder for FR-LIBRARY-003#ac-music-grouping.</remarks>
    internal Func<DataTransfer>? CaptureEntry(QueueRow row)
    {
        if (!IsInQueueOrder() || rows.ResultId is not { } result || !rows.ContainsOwnedRow(row) ||
            model.Queue is not { } queue || !queue.Entries.Contains(row.Entry))
            return null;
        var entry = new EntryDrag(result, queue.QueueRevision, queue.BackingPlaylist, row.Entry.EntryId);
        return () =>
        {
            var data = new DataTransfer();
            data.Add(DataTransferItem.Create(ReorderFormat, entry));
            return data;
        };
    }

    /// <summary>Projects the accepted queue state, including the effective auto-save value and host outcome.</summary>
    /// <remarks>2026-11-27: Reapply the local grouping after navigation or data refresh for FR-LIBRARY-003#ac-music-grouping.</remarks>
    /// <remarks>2026-12-29: Identify the current Manual mode and its explicit start for FR-PLAYQUEUE-001#ac-mode-order.</remarks>
    private void Project()
    {
        var queue = model.Queue;
        var entries = queue?.Entries ?? [];
        caption.Text = queue?.NativeAlbum is { } album ? $"Album: {album.Title} · {entries.Length} tracks" :
            queue?.OpticalAlbum is not null ? $"Album: Audio CD · {entries.Length} tracks" :
            queue?.BackingPlaylistName is { } name ? $"Playlist: {name} · {entries.Length} tracks" :
            queue?.BackingPlaylist is not null ? $"Playlist · {entries.Length} tracks" : $"Manual queue · {entries.Length} tracks";
        autoSave.IsVisible = queue?.BackingPlaylist is not null;
        manual.IsVisible = queue?.BackingPlaylist is not null || queue?.IsAlbum == true;
        playChecked.IsVisible = queue is { IsAlbum: false, BackingPlaylist: null };
        autoSave.IsChecked = queue?.AutoSave == true;
        autoSave.CommandParameter = queue?.AutoSave != true;
        status.Text = model.Failure is { } failure ? failure.Issues.FirstOrDefault()?.Code ?? failure.Code ?? "The queue could not be changed." :
            queue?.SaveStatus switch
            {
                QueueSaveStatus.Saved => "Saved to playlist",
                QueueSaveStatus.Pending => "Waiting to save to playlist",
                QueueSaveStatus.StagedInBatch => "Staged for batch review",
                QueueSaveStatus.Conflict => "Playlist changed. Queue edits are retained.",
                QueueSaveStatus.Failed => "Playlist save failed. Queue edits are retained.",
                _ => string.Empty
            };
        grouping.Show(model.Grouping);
        if (displayed != entries || displayedGrouping != model.Grouping || displayedRevision != (queue?.QueueRevision ?? 0))
            ProjectRows(entries);
        SyncSelection();
        rows.IsEnabled = !model.IsWriting;
        SetWait(model.IsWriting && TopLevel.GetTopLevel(this) is not null);
        draft.CreateFromQueueCommand.NotifyCanExecuteChanged();
    }

    private void SetWait(bool blocked)
    {
        if (blocked)
        {
            wait ??= new Cursor(StandardCursorType.Wait);
            Cursor = wait;
        }
        else if (wait is { } current)
        {
            ClearValue(CursorProperty);
            current.Dispose();
            wait = null;
        }
    }

    /// <summary>Updates the display projection while keeping actual queue order and selected occurrence identities.</summary>
    /// <remarks>2026-11-27: Apply local group headings and keep the column sort for FR-LIBRARY-003#ac-music-grouping.</remarks>
    private void ProjectRows(ImmutableArray<QueueEntry> entries)
    {
        displayed = entries;
        displayedRevision = model.Queue?.QueueRevision ?? 0;
        var group = model.Grouping;
        var groupingChanged = displayedGrouping != group;
        displayedGrouping = group;
        replacingRows = true;
        try
        {
            var optical = model.Queue?.OpticalAlbum;
            var orderedAlbum = model.Queue?.IsAlbum == true;
            var updated = entries.Select((entry, index) => new QueueRow(entry, index + 1, optical is null ? metadata(entry.TrackId) :
                new CatalogRow(entry.TrackId, $"CD track {optical.Tracks[index].Number}", [entry.TrackId]),
                CanDrag: group == CatalogGrouping.None && !orderedAlbum, QueueRevision: displayedRevision)).ToArray();
            if (groupingChanged || !queueRows.SequenceEqual(updated))
            {
                rows.RefreshOwnedRows(() =>
                {
                    queueRows.Clear();
                    queueRows.AddRange(updated);
                    if (group == CatalogGrouping.None && sortedRows.GroupDescriptions.Count == 0)
                        sortedRows.Refresh();
                    else
                    {
                        using var refresh = sortedRows.DeferRefresh();
                        sortedRows.GroupDescriptions.Clear();
                        if (group != CatalogGrouping.None)
                            sortedRows.GroupDescriptions.Add(new MusicGridGroups<QueueRow>(group, updated, row => row.Metadata));
                    }
                }, retainViewport: !groupingChanged);
            }
            if (model.Queue is { } queue)
                rows.ShowOwnedRows(sortedRows, model.Scope.OwnerId, queue.QueueRevision, group, DescribeQueueRow);
            else
                rows.ClearOwnedRows();
            ApplySelection();
        }
        finally { replacingRows = false; }
    }

    private static MusicGridRow DescribeQueueRow(QueueRow row) => new(new(row.Entry.TrackId, row.Entry.EntryId),
        row.Metadata ?? new CatalogRow(row.Entry.TrackId, row.Title, [row.Entry.TrackId]));

    /// <summary>Projects the checked state of one occurrence without activating its row.</summary>
    /// <remarks>2026-12-29: Restores the accepted check after a rejected write for FR-PLAYQUEUE-001#ac-checked-occurrence.</remarks>
    private CheckBox OccurrenceCheck(QueueRow row)
    {
        var check = new CheckBox { IsChecked = row.Entry.IsChecked, HorizontalAlignment = HorizontalAlignment.Center };
        AutomationProperties.SetAutomationId(check, $"Queue.Occurrence.{row.Entry.EntryId}.Checked");
        AutomationProperties.SetName(check, $"Include {row.Title} in playback");
        check.Click += async (_, _) =>
        {
            await model.SetOccurrenceCheckAsync(row.Entry.EntryId, row.QueueRevision, check.IsChecked == true);
            check.IsChecked = model.Queue?.Entries.FirstOrDefault(entry => entry.EntryId == row.Entry.EntryId)?.IsChecked ?? row.Entry.IsChecked;
        };
        return check;
    }

    /// <summary>Distinguishes inline playback and rating controls from a queue row gesture.</summary>
    /// <remarks>2026-12-29: A check gesture cannot start playback or move the row for FR-PLAYQUEUE-001#ac-checked-occurrence.</remarks>
    private static bool IsQueueInput(Visual visual) =>
        LibraryView.IsRatingInput(visual) || visual.FindAncestorOfType<CheckBox>(includeSelf: true) is not null;

    private void SyncSelection()
    {
        remove.CommandParameter = model.SelectedEntryIds;
        if (replacingRows || rows.ItemsSource is null)
            return;
        replacingRows = true;
        try { ApplySelection(); }
        finally { replacingRows = false; }
    }

    private void ApplySelection()
    {
        var selected = model.SelectedEntryIds.ToHashSet();
        foreach (var row in rows.ItemsSource!.Cast<QueueRow>())
        {
            if (selected.Contains(row.Entry.EntryId))
            {
                if (!rows.SelectedItems.Contains(row))
                    rows.SelectedItems.Add(row);
            }
            else if (rows.SelectedItems.Contains(row))
                rows.SelectedItems.Remove(row);
        }
    }

    /// <summary>Refreshes both group and row projections when shared Queue state changes.</summary>
    /// <remarks>2026-11-27: Keep the Group by choice shared for FR-LIBRARY-003#ac-music-grouping.</remarks>
    private void QueueChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(QueueViewModel.SelectedEntryIds))
            SyncSelection();
        else if (args.PropertyName is nameof(QueueViewModel.Queue) or nameof(QueueViewModel.Grouping) or
            nameof(PresentationViewModel.IsWriting) or nameof(PresentationViewModel.Failure))
            Project();
    }

    private void DraftChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(PresentationViewModel.IsWriting) or nameof(PlaylistDraftViewModel.Draft))
            draft.CreateFromQueueCommand.NotifyCanExecuteChanged();
    }

    /// <summary>Creates a sortable text column that also measures all loaded queue occurrences when fitted.</summary>
    /// <remarks>2026-11-27: Share the layout rules with Details for FR-LIBRARY-003#ac-fit-and-wrap.</remarks>
    private void AddColumn(string title, string property, Func<QueueRow, string> text, double width, bool fixedWidth = false,
        string? sortPath = null, double textEms = 0) => rows.AddTextColumn(title, property, text, width, fixedWidth, textEms, sortPath);

    private static DataGridRow? FindRow(object? source) => MusicGridControl<QueueRow>.FindRow(source);

    /// <summary>Moves queue occurrences only while the captured queue and playlist revisions remain current.</summary>
    private void BindReorder()
    {
        NativeDrag.Attach(rows, args => IsInQueueOrder() && (args.Source is not Visual visual || !IsQueueInput(visual)) &&
            FindRow(args.Source)?.DataContext is QueueRow row
            ? CaptureEntry(row) : null, DragDropEffects.Move);
        DragDrop.SetAllowDrop(rows, true);
        ImmutableArray<Guid> Order(DragEventArgs args)
        {
            if (!rows.IsEffectivelyEnabled || !IsInQueueOrder() || model.Queue is not { } queue ||
                args.DataTransfer.TryGetValue(ReorderFormat) is not { } drag || drag.ResultId != rows.ResultId ||
                drag.QueueRevision != queue.QueueRevision || drag.Backing != queue.BackingPlaylist)
                return [];
            var target = FindRow(args.Source);
            var line = target?.DataContext as QueueRow;
            var before = target is not null && args.GetPosition(target).Y < target.Bounds.Height / 2;
            var order = NativeDrag.MoveEntry(queue.Entries.Select(entry => entry.EntryId), drag.EntryId, line?.Entry.EntryId, before);
            return model.ReorderCommand.CanExecute(order) ? order : [];
        }
        rows.AddHandler(DragDrop.DragOverEvent, (_, args) =>
        {
            args.DragEffects = Order(args).IsEmpty ? DragDropEffects.None : DragDropEffects.Move;
            args.Handled = true;
        });
        rows.AddHandler(DragDrop.DropEvent, (_, args) =>
        {
            var order = Order(args);
            args.DragEffects = order.IsEmpty ? DragDropEffects.None : DragDropEffects.Move;
            args.Handled = true;
            if (!order.IsEmpty)
                model.ReorderCommand.Execute(order);
        });
    }

    /// <summary>Allows drag-to-reorder when the displayed rows follow the underlying playback order.</summary>
    /// <remarks>2026-11-27: Even a grouping with identical visual order disables drag for FR-LIBRARY-003#ac-music-grouping.</remarks>
    private bool IsInQueueOrder() => model.Grouping == CatalogGrouping.None && sortedRows.Cast<QueueRow>().SequenceEqual(queueRows);

    /// <summary>Preserves occurrence identity while formatting queue metadata.</summary>
    /// <remarks>2026-11-27: Retain original position and hide drag handles while grouping for FR-LIBRARY-003#ac-music-grouping.</remarks>
    internal sealed record QueueRow(QueueEntry Entry, int Index, CatalogRow? Metadata, bool CanDrag = true, long QueueRevision = 0)
    {
        public string Position => CanDrag ? $"⋮⋮ {Index}" : $"{Index}";
        public string Title => Metadata?.Title ?? "Track";
        public string Artist => Metadata?.Artist ?? string.Empty;
        public string Album => Metadata?.Album ?? string.Empty;
        public TimeSpan? Duration => Metadata?.Duration;
        public string Length => Duration is { } duration ? $"{(int)duration.TotalMinutes}:{duration.Seconds:00}" : string.Empty;
    }

    private sealed record EntryDrag(Guid ResultId, long QueueRevision, PlaylistVersion? Backing, Guid EntryId);
}
