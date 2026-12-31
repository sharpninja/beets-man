using System.ComponentModel;
using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Desktop.Presentation;

namespace BeetsMan.Desktop.Views;

/// <summary>Shows committed record delivery and reviews offline changes and expired-cursor recovery.</summary>
/// <remarks>2026-11-27: Bind SCR45 through SCR47 in STB09 and STB19 for FR-RECORDS-001#ac-notify, ac-replicate and ac-offline.</remarks>
/// <remarks>2026-11-27: Bind app-owned spacing to the accepted layout for TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout.</remarks>
internal sealed partial class ReplicaRecordsPanel : StackPanel
{
    private readonly ReplicaViewModel model;
    private readonly ShellViewModel shell;
    private readonly TextBlock cursor = Named(Heading(null, 22), "Records.Cursor");
    private readonly TextBlock pending = Named(Heading(null, 22), "Records.Pending");
    private readonly TextBlock acknowledged = Named(Heading(null, 22), "Records.Acknowledged");
    private readonly Grid deliveryRows = new Grid() { ColumnDefinitions = new("1.2*,*,*,1.5*") }.WithSpacing(rowGap: 8, columnGap: 10);
    private readonly TextBlock hostCursor = Text();
    private readonly TextBlock pendingSummary = Text();
    private readonly TextBlock delivery = Text();
    private readonly TextBlock result = Named(Text(), "Records.Result");
    private readonly TextBlock feedback = Text();
    private readonly ListBox conflicts = Named(new ListBox { MaxHeight = 190 }, "Records.Conflicts");
    private readonly TextBlock conflictName = Heading(null, 16);
    private readonly TextBlock hostRevision = Named(Text(), "Records.Conflict.HostRevision");
    private readonly TextBlock baseRevision = Named(Text(), "Records.Conflict.BaseRevision");
    private readonly TextBlock conflictFeedback = Named(Text(), "Records.Conflict.Feedback");
    private readonly StackPanel hostOrder = Named(DesktopTheme.StyleDataList(Panel()), "Records.Conflict.HostOrder");
    private readonly StackPanel localOrder = Named(DesktopTheme.StyleDataList(Panel()), "Records.Conflict.LocalOrder");
    private readonly TextBlock expired = Named(Heading(null, 16), "Records.Snapshot.Expired");
    private readonly TextBlock preserved = Named(Heading(null, 16), "Records.Snapshot.Pending");
    private readonly TextBlock preservedDetails = Text();
    private readonly TextBlock snapshotDetail = Text();
    private readonly TextBlock snapshotFailure = Text();
    private readonly ProgressBar progress = Named(new ProgressBar(), "Records.Snapshot.Progress");
    private readonly Button refresh;
    private readonly Button retry;
    private readonly Button openConflict;
    private readonly Button keepHost;
    private readonly Button reapplyLocal;
    private readonly Button closeConflict;
    private readonly Button refreshSnapshot;
    private readonly Button closeSnapshot;
    private readonly DispatcherTimer progressTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private ReplicationState? displayedState;
    private ReplicaConflict? reviewedConflict;
    private ReplicationState? reviewedSnapshot;
    private ReplicaSnapshotProgress? observedProgress;
    private ReplicaResolution? attemptedChoice;
    private (Guid Conflict, Guid Operation, string Name)? pendingReplay;
    private CancellationTokenSource? lifetime;
    private Cursor? wait;
    private bool working;
    private bool checkingProgress;
    private bool snapshotAttempted;
    private bool checkingReplay;

    /// <summary>Creates the Records tab content and its separately owned review dialogs.</summary>
    internal ReplicaRecordsPanel(ReplicaViewModel model, ShellViewModel shell)
    {
        this.model = model;
        this.shell = shell;
        IsVisible = false;
        this.WithSpacing(gap: 14);
        refresh = Action("Refresh records", "SCR45.C02", SyncDirectoryView.RefreshGlyph, () => model.RefreshStatusCommand.ExecuteAsync(null));
        retry = Action("Retry sync", "SCR45.C01", SyncDirectoryView.RefreshGlyph, RetryAsync);
        openConflict = Action("Compare offline edit", "Records.OpenConflict", RegisteredSelectionGlyph, () => OpenConflictAsync(conflicts.SelectedItem as ReplicaConflict));
        keepHost = Action("Keep host", "SCR46.C01", LibraryView.SaveGlyph, () => ResolveAsync(ReplicaResolution.KeepHost));
        reapplyLocal = Action("Reapply local", "SCR46.C02", SyncDirectoryView.RefreshGlyph, () => ResolveAsync(ReplicaResolution.ReapplyLocal));
        closeConflict = Action("Close offline edit review", "Records.Conflict.Close", CliPlaybackPanel.CloseGlyph, CloseAsync);
        refreshSnapshot = Action("Refresh snapshot", "SCR47.C01", SyncDirectoryView.RefreshGlyph, DownloadAsync);
        closeSnapshot = Action("Close snapshot recovery", "SCR47.C02", CliPlaybackPanel.CloseGlyph, CloseAsync);

        conflicts.ItemTemplate = new FuncDataTemplate<ReplicaConflict>((item, _) => Text(item is null || CanCompare(item)
            ? item?.LocalSummary : $"{item.LocalSummary} · Waiting for the host version"));
        conflicts.SelectionChanged += (_, _) => UpdateActions();
        var summaries = new Grid { ColumnDefinitions = new("*,*,*") }.WithSpacing(columnGap: 14);
        AddAt(summaries, 0, Panel(Heading("Committed cursor", 14), cursor, hostCursor));
        AddAt(summaries, 1, Panel(Heading("Pending edits", 14), pending, pendingSummary));
        AddAt(summaries, 2, Panel(Heading("Delivery acknowledgment", 14), acknowledged, delivery));
        Children.AddRange([Title("Records", refresh, retry), summaries, deliveryRows, feedback, result, Heading("Offline edits", 18), conflicts, Actions(openConflict)]);
        AddRegisteredRatingReview();

        var versions = new Grid { ColumnDefinitions = new("*,*") }.WithSpacing(columnGap: 16);
        AddAt(versions, 0, Panel(Heading("Host version", 18), hostRevision, hostOrder));
        AddAt(versions, 1, Panel(Heading("Local draft", 18), baseRevision, localOrder));
        ConflictDialog = Dialog("Records.Conflict.Dialog", 860, Panel(Title("Resolve Offline Edit", closeConflict), conflictName,
            versions, Text("Your draft is preserved until you choose which version to keep."), conflictFeedback, Actions(keepHost, reapplyLocal)));
        SnapshotDialog = Dialog("Records.Snapshot.Dialog", 682, Panel(Heading("Snapshot Recovery", 24),
            Text("The host no longer has the changes after your saved cursor."), expired, progress, snapshotDetail,
            preserved, preservedDetails, snapshotFailure, Actions(closeSnapshot, refreshSnapshot)));
        AttachedToVisualTree += (_, _) =>
        {
            lifetime = new();
            model.PropertyChanged += Changed;
            shell.PropertyChanged += Changed;
            model.RefreshStatusCommand.CanExecuteChanged += RefreshAvailabilityChanged;
            progressTimer.Start();
            Project();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            progressTimer.Stop();
            model.PropertyChanged -= Changed;
            shell.PropertyChanged -= Changed;
            model.RefreshStatusCommand.CanExecuteChanged -= RefreshAvailabilityChanged;
            lifetime?.Cancel();
            lifetime?.Dispose();
            lifetime = null;
            SetWait(false);
        };
        progressTimer.Tick += async (_, _) =>
        {
            await ObserveProgressAsync();
            await ObserveReplayAsync();
        };
        Project();
    }

    private const string RegisteredSelectionGlyph = "F0 M 1,1 H 14 V 14 H 1 Z M 3,3 V 12 H 6 V 3 Z M 8,3 V 12 H 12 V 3 Z";

    /// <summary>Gets the window-owned review dialogs above the current Sync tab.</summary>
    internal Border ConflictDialog { get; }
    internal Border SnapshotDialog { get; }

    /// <summary>Reads the latest scoped replica state when opening Records.</summary>
    internal void SetActive(bool active)
    {
        IsVisible = active;
        if (active && model.RefreshStatusCommand.CanExecute(null))
            model.RefreshStatusCommand.Execute(null);
    }

    /// <summary>Runs ordinary sync or reviews the exact expired cursor before a replacement.</summary>
    private async Task RetryAsync()
    {
        if (model.State is not { } state || working || shell.State is not { Overlays.IsEmpty: true } || lifetime is not { } active)
            return;
        model.ClearReviewFeedback();
        if (!state.SnapshotRequired)
        {
            await model.RetrySyncCommand.ExecuteAsync(null);
            return;
        }
        reviewedSnapshot = state;
        observedProgress = null;
        snapshotAttempted = false;
        await shell.OpenOverlayAsync(model.Scope.OwnerId, new OverlayIntent.RecoverSnapshot(state.Cursor), active.Token);
    }

    /// <summary>Shows the two versions of the chosen conflict without rewriting either order.</summary>
    private async Task OpenConflictAsync(ReplicaConflict? conflict)
    {
        if (!CanCompare(conflict) || conflict is null || working || shell.State is not { Overlays.IsEmpty: true } || lifetime is not { } active)
            return;
        model.ClearReviewFeedback();
        reviewedConflict = conflict;
        attemptedChoice = null;
        conflictName.Text = conflict.LocalSummary;
        hostRevision.Text = $"Revision {conflict.HostRevision}";
        baseRevision.Text = conflict.PlaylistBaseRevision is { } revision ? $"Based on revision {revision}" : null;
        hostOrder.Children.Clear();
        localOrder.Children.Clear();
        if (conflict.Playlist is { } comparison)
        {
            var titles = comparison.Captions.ToDictionary(caption => caption.TrackId, caption => caption.Title);
            PresentOrder(hostOrder, comparison.HostEntries, titles);
            PresentOrder(localOrder, comparison.LocalEntries, titles);
        }
        else
        {
            hostOrder.Children.Add(Text(conflict.HostSummary));
            localOrder.Children.Add(Text(conflict.LocalSummary));
        }
        await shell.OpenOverlayAsync(model.Scope.OwnerId, new OverlayIntent.ResolveOfflineEdit(conflict.ConflictId, conflict.HostRevision), active.Token);
    }

    /// <summary>Starts or exactly retries the snapshot and opens the sole comparable edit after acknowledgment.</summary>
    private async Task DownloadAsync()
    {
        if (!refreshSnapshot.IsEnabled || Overlay<OverlayIntent.RecoverSnapshot>() is not { } overlay || reviewedSnapshot is not { } pinned)
            return;
        var retryAttempt = snapshotAttempted ? model.Failure?.Retry : null;
        snapshotAttempted = true;
        var completed = false;
        working = true;
        Project();
        try
        {
            if (retryAttempt is not null)
                await retryAttempt(CancellationToken.None);
            else
                await model.RefreshSnapshotCommand.ExecuteAsync(null);
            if (model.Failure is null && model.State is { SnapshotRequired: false } applied && applied.Cursor >= pinned.Cursor &&
                applied.RecoveryOperationId == model.SnapshotOperationId && applied.RecoveryOperationId is not null && shell.CanClose(overlay.OverlayId))
            {
                await shell.CloseDialogCommand.ExecuteAsync(overlay.OverlayId);
                completed = true;
            }
        }
        finally { working = false; Project(); }
        if (completed && model.State is { } state)
        {
            var ready = state.Conflicts.Where(CanCompare).Take(2).ToArray();
            if (ready is [var sole])
                await OpenConflictAsync(sole);
        }
    }

    /// <summary>Reads only the staging observations of the same visible operation.</summary>
    private async Task ObserveProgressAsync()
    {
        if (checkingProgress || !working || Overlay<OverlayIntent.RecoverSnapshot>() is not { } overlay ||
            model.SnapshotOperationId is not { } operation || lifetime is not { } active)
            return;
        checkingProgress = true;
        try
        {
            await model.ObserveSnapshotAsync(operation, tracked =>
            {
                if (working && Overlay<OverlayIntent.RecoverSnapshot>()?.OverlayId == overlay.OverlayId)
                {
                    observedProgress = tracked;
                    Project();
                }
            }, active.Token);
        }
        finally { checkingProgress = false; }
    }

    /// <summary>Dispatches a decision for the pinned conflict, or replays the identical uncertain attempt.</summary>
    private async Task ResolveAsync(ReplicaResolution choice)
    {
        if (working || reviewedConflict is not { } conflict || !IsCurrentConflict() || Overlay<OverlayIntent.ResolveOfflineEdit>() is not { } overlay)
            return;
        var prior = model.Resolution;
        var retryAttempt = attemptedChoice == choice ? model.Failure?.Retry : null;
        attemptedChoice = choice;
        working = true;
        Project();
        try
        {
            if (retryAttempt is not null)
                await retryAttempt(CancellationToken.None);
            else if (choice == ReplicaResolution.KeepHost)
                await model.KeepHostCommand.ExecuteAsync(conflict);
            else
                await model.ReapplyLocalCommand.ExecuteAsync(conflict);
            if (!ReferenceEquals(prior, model.Resolution) && model.Resolution is { } receipt && receipt.ConflictId == conflict.ConflictId &&
                receipt.Resolution == choice && shell.CanClose(overlay.OverlayId))
            {
                result.Text = choice == ReplicaResolution.KeepHost ? $"Host version kept · {conflict.LocalSummary}" : $"Local order queued · {conflict.LocalSummary}";
                pendingReplay = receipt.ReplayOperationId is { } operation ? (receipt.ConflictId, operation, conflict.LocalSummary) : null;
                await shell.CloseDialogCommand.ExecuteAsync(overlay.OverlayId);
            }
        }
        finally { working = false; Project(); }
    }

    /// <summary>Reports a reapplied playlist only after receiving its durable receipt and committed feed revision.</summary>
    /// <remarks>2026-11-27: Match the finished STB09 state for FR-RECORDS-001#ac-offline.</remarks>
    private async Task ObserveReplayAsync()
    {
        if (checkingReplay || !IsEffectivelyVisible || pendingReplay is not { } replay || lifetime is not { } active)
            return;
        checkingReplay = true;
        try
        {
            await model.ObservePlaylistReplayAsync(replay.Conflict, replay.Operation, observation =>
            {
                if (pendingReplay != replay)
                    return;
                if (observation is { Status: PendingPlaylistSaveStatus.Accepted, Receipt: { } receipt })
                {
                    if (receipt.FeedRevision is { } feed && (model.State is not { } state || state.Cursor < feed))
                    {
                        result.Text = $"Host accepted the local order · Waiting for r{feed}";
                        return;
                    }
                    result.Text = $"Playlist reapplied · {replay.Name} · r{receipt.Revision}";
                    pendingReplay = null;
                }
                else if (observation.Status is PendingPlaylistSaveStatus.Conflicted or PendingPlaylistSaveStatus.Rejected)
                {
                    result.Text = $"Playlist reapply requires attention · {observation.FailureCode ?? replay.Name}";
                    pendingReplay = null;
                }
            }, active.Token);
        }
        finally { checkingReplay = false; }
    }

    /// <summary>Dismisses only the visible review and leaves the existing data available.</summary>
    private async Task CloseAsync()
    {
        if (!working && (Overlay<OverlayIntent.ResolveOfflineEdit>() ?? Overlay<OverlayIntent.RecoverSnapshot>()) is { } active)
        {
            await shell.CancelDialogCommand.ExecuteAsync(active.OverlayId);
            model.ClearReviewFeedback();
        }
    }

    /// <summary>Projects the committed cursor, independent acknowledgment, exact review and valid staging progress.</summary>
    private void Project()
    {
        ProjectRegisteredRatingReview();
        var state = model.State;
        if (!ReferenceEquals(displayedState, state))
        {
            var selected = (conflicts.SelectedItem as ReplicaConflict)?.ConflictId;
            displayedState = state;
            conflicts.ItemsSource = state?.Conflicts;
            if (state is not null)
                conflicts.SelectedItem = state.Conflicts.FirstOrDefault(item => item.ConflictId == selected) ??
                    (state.Conflicts.Length == 1 ? state.Conflicts[0] : null);
            PresentDeliveryRows(state);
        }
        cursor.Text = Revision(state?.Cursor);
        pending.Text = state?.PendingCount.ToString(CultureInfo.CurrentCulture) ?? "Unknown";
        acknowledged.Text = Revision(state?.AcknowledgedCursor);
        hostCursor.Text = state?.LatestHostCursor is { } latest ? $"Host observed at r{latest}" : "Host revision has not been observed.";
        pendingSummary.Text = DescribePending(state);
        delivery.Text = state?.AcknowledgedCursor is null ? "Waiting for host acknowledgment" : "Acknowledged by the host";
        var snapshotVisible = Overlay<OverlayIntent.RecoverSnapshot>() is not null;
        var conflictVisible = Overlay<OverlayIntent.ResolveOfflineEdit>() is not null;
        SnapshotDialog.IsVisible = snapshotVisible;
        ConflictDialog.IsVisible = conflictVisible;
        var failure = model.Failure is { } error ? error.Issues.FirstOrDefault()?.Code ?? error.Code : null;
        feedback.Text = snapshotVisible || conflictVisible ? null : failure ?? (state?.SnapshotRequired == true
            ? $"Cursor r{state.Cursor} has expired. Refresh the snapshot to resume sync." : null);
        if (conflictVisible)
            conflictFeedback.Text = working ? "Saving your choice…" : failure ?? (!IsCurrentConflict() ? "The host version changed. Reopen the comparison." : null);
        if (snapshotVisible && reviewedSnapshot is { } pinned)
        {
            expired.Text = $"Cursor r{pinned.Cursor} has expired";
            preserved.Text = $"{pinned.PendingCount} pending edits will be preserved";
            preservedDetails.Text = DescribePending(pinned);
            var download = observedProgress;
            progress.IsIndeterminate = working && download is null;
            progress.Value = download is null ? 0 : 100d * download.Received / download.Total;
            snapshotDetail.Text = working ? download is null ? "Preparing snapshot…" :
                $"Receiving snapshot · {download.Received} of {download.Total} records staged" : "Waiting to start";
            snapshotFailure.Text = failure;
        }
        UpdateActions();
        SetWait((working || model.IsInteractionBlocked) && (snapshotVisible || conflictVisible || ratingConflictPanel.IsVisible) && TopLevel.GetTopLevel(this) is not null);
    }

    private void UpdateActions()
    {
        var blocked = working || model.IsWriting;
        refresh.IsEnabled = !blocked && model.RefreshStatusCommand.CanExecute(null);
        retry.IsEnabled = !blocked && model.State is not null;
        openConflict.IsEnabled = !blocked && CanCompare(conflicts.SelectedItem as ReplicaConflict);
        closeConflict.IsEnabled = closeSnapshot.IsEnabled = !blocked;
        var canDecide = !blocked && IsCurrentConflict() && model.Failure is not { Kind: PresentationFailureKind.Conflict };
        keepHost.IsEnabled = canDecide && (attemptedChoice is null or ReplicaResolution.KeepHost);
        reapplyLocal.IsEnabled = canDecide && (attemptedChoice is null or ReplicaResolution.ReapplyLocal);
        refreshSnapshot.IsEnabled = !blocked && reviewedSnapshot is { } reviewed && model.State is { } current &&
            (current.SnapshotRequired && current.Cursor == reviewed.Cursor && model.Failure is not { Kind: PresentationFailureKind.Conflict } ||
                snapshotAttempted && model.Failure?.CanRetry == true && current.RecoveryOperationId is { } id && id == model.SnapshotOperationId);
    }

    /// <summary>Shows which record types share the committed window and which still have local edits.</summary>
    /// <remarks>2026-11-27: Present the authoritative feed scope in SCR45 for FR-RECORDS-001#ac-notify and ac-offline.</remarks>
    /// <remarks>2026-12-29: Use shared data row surfaces under TR-DESKTOPSTYLE-ARCH-001#ac-theme-row-surfaces.</remarks>
    private void PresentDeliveryRows(ReplicationState? state)
    {
        deliveryRows.Children.Clear();
        deliveryRows.RowDefinitions = new("Auto,Auto,Auto,Auto,Auto");
        AddRow(0, "Records", "Applied through", "Host observed", "Delivery");
        if (state is null)
            return;
        var applied = Revision(state.Cursor);
        var latest = Revision(state.LatestHostCursor);
        AddRow(1, "Catalog", applied, latest, state.SnapshotRequired ? "Snapshot required" : state.AcknowledgedCursor >= state.Cursor ? "Acknowledged" : "Awaiting acknowledgment");
        AddRecords(2, "Playlists", "Playlist");
        AddRecords(3, "Favorites", "Favorite");
        AddRecords(4, "History", "Listening history");

        void AddRecords(int index, string label, string kind)
        {
            var count = state.PendingEdits.Count(edit => edit.Kind == kind);
            AddRow(index, label, applied, latest, count == 0 ? "No pending edits" : $"{count} pending");
        }

        void AddRow(int row, params string[] contents)
        {
            if (row > 0)
                DesktopTheme.AddGridRowSurface(deliveryRows, row, visibleIndex: row - 1);
            for (var column = 0; column < contents.Length; column++)
            {
                var cell = row == 0 ? Heading(contents[column], 14) : Text(contents[column]);
                Grid.SetRow(cell, row);
                AddAt(deliveryRows, column, cell);
            }
        }
    }

    private bool IsCurrentConflict() => reviewedConflict is { } conflict && CanCompare(conflict) && model.State?.Conflicts.Contains(conflict) == true;

    private static bool CanCompare(ReplicaConflict? conflict) => conflict is not null && (conflict.PlaylistBaseRevision is null || conflict.Playlist is not null);

    private OverlayState? Overlay<T>() where T : OverlayIntent => shell.State is { Overlays.IsEmpty: false } state && state.Overlays[^1] is
        { Intent: T } overlay && overlay.OwnerId == model.Scope.OwnerId ? overlay : null;

    private void Changed(object? sender, PropertyChangedEventArgs args) => Project();
    private void RefreshAvailabilityChanged(object? sender, EventArgs args) => Project();

    private void SetWait(bool active)
    {
        if (active)
            ConflictDialog.Cursor = SnapshotDialog.Cursor = wait ??= new(StandardCursorType.Wait);
        else if (wait is { } pointer)
        {
            ConflictDialog.ClearValue(InputElement.CursorProperty);
            SnapshotDialog.ClearValue(InputElement.CursorProperty);
            pointer.Dispose();
            wait = null;
        }
    }

    private static string Revision(long? value) => value is { } revision ? $"r{revision}" : "Unknown";

    private static string? DescribePending(ReplicationState? state) => state is { PendingEdits.IsEmpty: false }
        ? string.Join(" · ", state.PendingEdits.Select(edit => edit.Name is { } name ? $"{edit.Kind}: {name}" : edit.Kind)) : null;

    private static void PresentOrder(StackPanel panel, IEnumerable<PlaylistEntry> entries, IReadOnlyDictionary<Guid, string> titles) =>
        panel.Children.AddRange(entries.Select((entry, index) => Text($"{index + 1}. {titles.GetValueOrDefault(entry.TrackId) ?? entry.TrackId.ToString()}")));

    private static void AddAt(Grid grid, int index, Control child)
    {
        Grid.SetColumn(child, index);
        grid.Children.Add(child);
    }

    private static TextBlock Text(string? value = null) => new() { Text = value, TextWrapping = TextWrapping.Wrap };
    private static TextBlock Heading(string? value, double size) => new() { Text = value, FontWeight = FontWeight.SemiBold, FontSize = size, TextWrapping = TextWrapping.Wrap };

    private static StackPanel Panel(params Control[] children)
    {
        var panel = new StackPanel().WithSpacing(gap: 7);
        panel.Children.AddRange(children);
        return panel;
    }

    private static StackPanel Actions(params Control[] children)
    {
        var panel = Panel(children);
        panel.Orientation = Orientation.Horizontal;
        panel.HorizontalAlignment = HorizontalAlignment.Right;
        return panel;
    }

    private static Control Title(string title, params Control[] actions)
    {
        var commands = Actions(actions);
        DockPanel.SetDock(commands, Dock.Right);
        return new DockPanel { LastChildFill = true, Children = { commands, Heading(title, 28) } };
    }

    private static Border Dialog(string id, double width, Control content) =>
        Named(WorkspaceDialog.Frame(new ScrollViewer { Content = content }, maxWidth: width, centered: true), id);

    private static Button Action(string title, string id, string glyph, Func<Task> run)
    {
        var action = LibraryView.IconButton(title, id, glyph, null);
        action.Click += async (_, _) => await run();
        return action;
    }

    private static T Named<T>(T control, string id) where T : Control
    {
        AutomationProperties.SetAutomationId(control, id);
        return control;
    }
}
