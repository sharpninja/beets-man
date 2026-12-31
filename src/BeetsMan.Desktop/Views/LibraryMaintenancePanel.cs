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
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Presentation;

namespace BeetsMan.Desktop.Views;

/// <summary>Reviews the selected tracks' exact maintenance effects and follows the acknowledged job.</summary>
/// <remarks>2026-11-27: Bind SCR40 and SCR41 for FR-BEETS-001#ac-edit and ac-recover and FR-LIBRARY-002#ac-batch-local.</remarks>
/// <remarks>2026-11-27: Bind app-owned spacing to the accepted layout for TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout.</remarks>
internal sealed class LibraryMaintenancePanel
{
    private const string OrganizeGlyph = "M 1,2 H 7 L 9,4 H 15 V 14 H 1 Z M 4,8 H 10 L 8,6 L 9,5 L 13,9 L 9,13 L 8,12 L 10,10 H 4 Z";
    private const string RemoveGlyph = "M 1,3 H 15 V 5 H 1 Z M 6,0 H 10 V 2 H 6 Z M 3,6 H 13 L 12,15 H 4 Z";
    private readonly HostLibraryViewModel host;
    private readonly LibraryViewModel library;
    private readonly ShellViewModel shell;
    private readonly bool hasHost;
    private readonly TextBlock heading = new() { FontSize = 24, FontWeight = FontWeight.SemiBold };
    private readonly TextBlock selection = Named(Text(), "Library.Maintenance.Selection");
    private readonly TextBlock effect = Named(Text(), "Library.Maintenance.Effect");
    private readonly TextBlock shares = Named(Text(), "Library.Maintenance.Shares");
    private readonly TextBlock feedback = Named(Text(), "Library.Maintenance.Feedback");
    private readonly StackPanel paths = Named(DesktopTheme.StyleDataList(new StackPanel()).WithSpacing(gap: 8), "Library.Maintenance.Paths");
    private readonly Grid pathHeader = PathRow("Current path", "Proposed path", true);
    private readonly RadioButton catalogOnly = Named(new RadioButton { Content = "Catalog records only", GroupName = "MaintenanceRemovalMode" }, "Library.Maintenance.CatalogOnly");
    private readonly RadioButton catalogAndAudio = Named(new RadioButton { Content = "Delete audio and catalog records", GroupName = "MaintenanceRemovalMode" }, "Library.Maintenance.CatalogAndAudio");
    private readonly CheckBox approveAudio = Named(new CheckBox { Content = "I approve deleting the listed audio files" }, "Library.Maintenance.ApproveAudio");
    private readonly StackPanel removalChoices;
    private readonly Button confirmMoves;
    private readonly Button cancelMoves;
    private readonly Button confirmRemoval;
    private readonly Button cancelRemoval;
    private readonly DispatcherTimer poll = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private (CatalogTrackSelection Tracks, ImmutableArray<string> Titles)? selected;
    private CatalogTrackSelection? reviewed;
    private (LibraryJobReceipt Receipt, string ResultCaption)? pending;
    private LibraryJobStatus? observedJob;
    private object? displayedPaths;
    private CancellationTokenSource? attachment;
    private Cursor? wait;
    private RemovalMode mode;
    private bool busy;
    private bool attempted;
    private bool following;

    /// <summary>Creates the Library toolbar actions and their shared review dialog.</summary>
    internal LibraryMaintenancePanel(HostLibraryViewModel host, LibraryViewModel library, ShellViewModel shell, bool hasHost)
    {
        this.host = host;
        this.library = library;
        this.shell = shell;
        this.hasHost = hasHost;
        Organize = Action("Organize files", "Library.OrganizeTracks", OrganizeGlyph, () => OpenAsync(true));
        Remove = Action("Remove music", "Library.RemoveTracks", RemoveGlyph, () => OpenAsync(false));
        confirmMoves = Action("Confirm moves", "SCR40.C01", SettingsView.CheckGlyph, ConfirmAsync);
        cancelMoves = Action("Cancel organize preview", "SCR40.C02", CliPlaybackPanel.CloseGlyph, CancelAsync);
        confirmRemoval = Action("Confirm removal", "SCR41.C01", SettingsView.CheckGlyph, ConfirmAsync);
        cancelRemoval = Action("Cancel removal", "SCR41.C02", CliPlaybackPanel.CloseGlyph, CancelAsync);
        removalChoices = new StackPanel { Children = { catalogOnly, catalogAndAudio, Text("Shares containing these tracks"), shares } }.WithSpacing(gap: 5);
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Children = { cancelMoves, confirmMoves, cancelRemoval, confirmRemoval } }.WithSpacing(gap: 8);
        var content = new StackPanel { Children = { heading, selection, removalChoices, pathHeader, paths, effect, approveAudio, feedback, actions } }.WithSpacing(gap: 10);
        Dialog = Named(WorkspaceDialog.Frame(new ScrollViewer { Content = content }, maxWidth: 900, centered: true), "Library.Maintenance.Dialog");
        catalogOnly.IsCheckedChanged += async (_, _) =>
        {
            if (catalogOnly.IsChecked == true)
                await ChangeModeAsync(RemovalMode.CatalogOnly);
        };
        catalogAndAudio.IsCheckedChanged += async (_, _) =>
        {
            if (catalogAndAudio.IsChecked == true)
                await ChangeModeAsync(RemovalMode.CatalogAndAudio);
        };
        approveAudio.IsCheckedChanged += (_, _) => Project();
        Dialog.AttachedToVisualTree += (_, _) =>
        {
            attachment = new();
            host.PropertyChanged += Changed;
            library.PropertyChanged += Changed;
            shell.PropertyChanged += Changed;
            poll.Start();
            Project();
        };
        Dialog.DetachedFromVisualTree += (_, _) =>
        {
            poll.Stop();
            host.PropertyChanged -= Changed;
            library.PropertyChanged -= Changed;
            shell.PropertyChanged -= Changed;
            attachment?.Cancel();
            attachment?.Dispose();
            attachment = null;
            SetWait(false);
        };
        poll.Tick += async (_, _) => await FollowAsync();
        Project();
    }

    /// <summary>Gets the two Library toolbar actions, shared modal, and nonmodal job feedback.</summary>
    internal Button Organize { get; }
    internal Button Remove { get; }
    internal Border Dialog { get; }
    internal TextBlock Status { get; } = Named(Text(), "Library.Maintenance.Status");

    /// <summary>Updates the candidates from the tracks selected in display order.</summary>
    internal void SetSelection(CatalogPage? catalog, IEnumerable<CatalogRow> rows)
    {
        var tracks = rows.Where(row => row.TrackIds.Length == 1).DistinctBy(row => row.TrackIds[0]).ToArray();
        selected = catalog is { Revision: > 0, Category: CatalogCategory.Library or CatalogCategory.Tracks or CatalogCategory.Search } && tracks.Length > 0
            ? (new([.. tracks.Select(row => row.TrackIds[0])], catalog.Revision), [.. tracks.Select(row => row.Title)]) : null;
        Project();
    }

    /// <summary>Opens a fresh review whose scope stays pinned even if the catalog refreshes.</summary>
    private async Task OpenAsync(bool organize)
    {
        if (selected is not { } current || busy || pending is not null || shell.State is not { Overlays.IsEmpty: true } || attachment is not { } active)
            return;
        busy = true;
        attempted = false;
        reviewed = current.Tracks;
        mode = RemovalMode.CatalogOnly;
        host.DiscardMaintenancePreview();
        catalogOnly.IsChecked = true;
        approveAudio.IsChecked = false;
        selection.Text = $"{string.Join(", ", current.Titles)} · Catalog revision {current.Tracks.CatalogRevision}";
        Project();
        try
        {
            await shell.OpenOverlayAsync(host.Scope.OwnerId, new OverlayIntent.ReviewMaintenance(organize, current.Tracks.TrackIds, current.Tracks.CatalogRevision), active.Token);
            if (CurrentOverlay() is null || active.IsCancellationRequested)
                return;
            if (organize || !host.HasLocalNativeRemoval)
                await host.RefreshJobAccessAsync(active.Token);
            if (organize)
                await host.PreviewOrganizeCommand.ExecuteAsync(current.Tracks);
            else
                await host.PreviewRemovalCommand.ExecuteAsync(new(current.Tracks, mode));
        }
        finally { busy = false; Project(); }
    }

    /// <summary>Requests a distinct removal plan whenever the selected effect changes.</summary>
    private async Task ChangeModeAsync(RemovalMode next)
    {
        if (busy || attempted || next == mode || reviewed is not { } tracks || CurrentOverlay()?.Intent is not OverlayIntent.ReviewMaintenance { Organize: false })
            return;
        busy = true;
        mode = next;
        approveAudio.IsChecked = false;
        Project();
        try { await host.PreviewRemovalCommand.ExecuteAsync(new(tracks, mode)); }
        finally { busy = false; Project(); }
    }

    /// <summary>Submits only the reviewed plan and keeps its identity available after an uncertain reply.</summary>
    private async Task ConfirmAsync()
    {
        if (busy || attachment is not { } active || CurrentOverlay() is not { Intent: OverlayIntent.ReviewMaintenance intent } overlay ||
            (intent.Organize ? !confirmMoves.IsEnabled : !confirmRemoval.IsEnabled))
            return;
        var moves = host.OrganizePlan?.Moves ?? [];
        var approval = Approval();
        var prior = host.AcceptedJob;
        var priorStage = host.StagedChange;
        busy = true;
        attempted = true;
        Project();
        try
        {
            if (intent.Organize)
                await host.ConfirmMovesCommand.ExecuteAsync(null);
            else
                await host.ConfirmRemovalCommand.ExecuteAsync(approval);
            if (CurrentOverlay()?.OverlayId != overlay.OverlayId || host.Failure is not null || active.IsCancellationRequested)
                return;
            if (!ReferenceEquals(priorStage, host.StagedChange) && host.StagedChange is not null)
                Status.Text = "Change staged in the local batch.";
            else if (!ReferenceEquals(prior, host.AcceptedJob) && host.AcceptedJob is { JobId: var id } receipt && id != Guid.Empty)
            {
                var result = intent.Organize ? $"{moves.Length} files organized · Originals retained · {string.Join(" · ", moves.Select(move => move.Destination))}" :
                    mode == RemovalMode.CatalogOnly ? $"{intent.TrackIds.Length} catalog records removed · Audio retained" :
                    $"{intent.TrackIds.Length} catalog records and their audio removed";
                observedJob = null;
                pending = (receipt, result);
                Status.Text = "Maintenance accepted. Waiting for the job.";
            }
            else
                return;
            await shell.CloseDialogCommand.ExecuteAsync(overlay.OverlayId);
        }
        finally { busy = false; Project(); }
    }

    /// <summary>Closes the review without making changes and restores the originating Details selection.</summary>
    private async Task CancelAsync()
    {
        if (busy || CurrentOverlay() is not { } overlay)
            return;
        await shell.CancelDialogCommand.ExecuteAsync(overlay.OverlayId);
        if (CurrentOverlay() is null)
        {
            host.DiscardMaintenancePreview();
            Status.Text = overlay.Intent is OverlayIntent.ReviewMaintenance { Organize: true }
                ? "Organization canceled. Original paths retained." : "Removal canceled.";
            Project();
        }
    }

    /// <summary>Projects job status separately from the local arrival of the published catalog revision.</summary>
    private async Task FollowAsync()
    {
        if (following || pending is not { } job || attachment is not { } active)
            return;
        following = true;
        var token = active.Token;
        try
        {
            if (observedJob?.Phase != LibraryJobPhase.Published)
                await host.ObserveMaintenanceJobAsync(job.Receipt, observedJob?.Revision ?? job.Receipt.Revision, result => observedJob = result, token);
            if (token.IsCancellationRequested || observedJob is not { } state)
                return;
            if (state.Phase == LibraryJobPhase.Published && state.CatalogRevision is { } revision)
            {
                Status.Text = $"Waiting for the catalog at revision {revision}.";
                if (await library.RefreshMaintenanceCatalogAsync(revision, token) && !token.IsCancellationRequested)
                {
                    Status.Text = $"{job.ResultCaption} · Catalog published at revision {revision}.";
                    pending = null;
                }
            }
            else if (state.Phase is LibraryJobPhase.Failed or LibraryJobPhase.Skipped or LibraryJobPhase.ReviewRequired)
            {
                Status.Text = $"Maintenance {state.Phase.ToString().ToLowerInvariant()}. {state.FailureCode ?? "See Library jobs for details."}";
                pending = null;
            }
            else if (state.Phase == LibraryJobPhase.Running)
                Status.Text = "Maintenance is in progress.";
        }
        finally { following = false; Project(); }
    }

    /// <summary>Projects the active mode, exact paths, share membership, confirmation availability, and wait pointer.</summary>
    /// <remarks>2026-11-27: Show complete, partial or unavailable SCR41 membership for FR-BEETS-001#ac-edit.</remarks>
    private void Project()
    {
        var overlay = CurrentOverlay()?.Intent as OverlayIntent.ReviewMaintenance;
        var organizing = overlay is { Organize: true };
        var removing = overlay is { Organize: false };
        var audio = removing && mode == RemovalMode.CatalogAndAudio;
        var available = selected is not null && !busy && !host.IsWriting && pending is null && host.IsActive;
        var canUseHost = hasHost && (host.BatchMode is { IsEnabled: true, IsCommitting: false } ||
            !library.IsCatalogOffline && host.Library is not { CanEdit: false });
        Organize.IsVisible = selected is not null && hasHost && !host.HasLocalNativeRemoval;
        Remove.IsVisible = selected is not null && (hasHost || host.HasLocalNativeRemoval);
        Organize.IsEnabled = available && canUseHost;
        Remove.IsEnabled = available && (canUseHost || host.HasLocalNativeRemoval && host.BatchMode is not { IsCommitting: true });
        Status.IsVisible = !string.IsNullOrEmpty(Status.Text);
        Dialog.IsVisible = overlay is not null;
        if (overlay is null)
        {
            SetWait(false);
            return;
        }
        heading.Text = organizing ? "Organize Preview" : "Remove Music";
        pathHeader.IsVisible = organizing;
        removalChoices.IsVisible = removing;
        shares.Text = removing ? DescribeShares(host.RemovalPlan, busy) : null;
        catalogOnly.IsEnabled = catalogAndAudio.IsEnabled = !busy && !attempted;
        approveAudio.IsVisible = audio && host.RemovalPlan is { Mode: RemovalMode.CatalogAndAudio };
        approveAudio.IsEnabled = !busy;
        confirmMoves.IsVisible = cancelMoves.IsVisible = organizing;
        confirmRemoval.IsVisible = cancelRemoval.IsVisible = removing;
        cancelMoves.IsEnabled = cancelRemoval.IsEnabled = !busy;
        var canConfirm = !busy && host.Failure is not { Kind: PresentationFailureKind.Conflict };
        confirmMoves.IsEnabled = organizing && canConfirm && host.ConfirmMovesCommand.CanExecute(null);
        confirmRemoval.IsEnabled = removing && canConfirm && (!audio || approveAudio.IsChecked == true) && host.ConfirmRemovalCommand.CanExecute(Approval());
        RenderPaths(organizing ? host.OrganizePlan : host.RemovalPlan);
        effect.Text = organizing ? host.OrganizePlan switch
        {
            { Moves.IsEmpty: false } plan => $"Paths validated · {plan.Moves.Length} proposed moves",
            not null => "The selected files are already in their proposed locations.",
            _ => null
        } : audio ? "Confirming this selection deletes the listed audio and their catalog records." : "This action keeps the audio files and shared copies.";
        feedback.Text = busy ? "Waiting for the library host…" : host.Failure is { } failure
            ? failure.Issues.FirstOrDefault()?.Code ?? failure.Code ?? "Could not complete the requested change."
            : displayedPaths is null ? "No matching plan is available for this catalog revision." : null;
        SetWait(busy && TopLevel.GetTopLevel(Dialog) is not null);
    }

    /// <summary>Describes only the observed share matches for the current versioned removal preview.</summary>
    private static string DescribeShares(RemovalPlan? plan, bool loading)
    {
        if (plan?.ShareMembership is not { } membership)
            return loading ? "Checking shares…" : "Share membership unavailable";
        if (membership.Complete && membership.Shares.Length == 0)
            return "No matching shares";
        var lines = membership.Shares.Select(share => $"{share.Name} · {share.TrackIds.Length} of {plan.TrackIds.Length} selected tracks");
        return string.Join(Environment.NewLine, membership.Complete ? lines : lines.Append("Some shares couldn't be checked."));
    }

    /// <summary>Lists matched paths in plan order without refreshing them on unrelated state changes.</summary>
    private void RenderPaths(object? plan)
    {
        if (ReferenceEquals(displayedPaths, plan))
            return;
        displayedPaths = plan;
        paths.Children.Clear();
        if (plan is OrganizePlan moves)
            paths.Children.AddRange(moves.Moves.Select(move => PathRow(move.Source, move.Destination)));
        else if (plan is RemovalPlan removal && !removal.AudioPaths.IsDefault)
            paths.Children.AddRange(removal.AudioPaths.Select(path => Text(path)));
    }

    private RemovalApproval? Approval() => host.RemovalPlan is { } plan && plan.Mode == mode ? new(plan.PlanId, mode) : null;

    private OverlayState? CurrentOverlay() => shell.State is { Overlays.IsEmpty: false } state && state.Overlays[^1] is
        { Intent: OverlayIntent.ReviewMaintenance } overlay && overlay.OwnerId == host.Scope.OwnerId ? overlay : null;

    private void Changed(object? sender, PropertyChangedEventArgs args) => Project();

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

    private static Grid PathRow(string source, string destination, bool header = false)
    {
        var current = Text(source);
        var proposed = Text(destination);
        if (header)
            current.FontWeight = proposed.FontWeight = FontWeight.SemiBold;
        Grid.SetColumn(proposed, 1);
        return new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), Children = { current, proposed } }.WithSpacing(columnGap: 16);
    }

    private static Button Action(string label, string id, string glyph, Func<Task> run)
    {
        var button = LibraryView.IconButton(label, id, glyph, null);
        button.Click += async (_, _) => await run();
        return button;
    }

    private static TextBlock Text(string? value = null) => new() { Text = value, TextWrapping = TextWrapping.Wrap };

    private static T Named<T>(T control, string id) where T : Control
    {
        AutomationProperties.SetAutomationId(control, id);
        return control;
    }
}
