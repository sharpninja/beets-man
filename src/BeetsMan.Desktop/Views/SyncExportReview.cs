using System.Collections;
using System.Collections.Immutable;
using System.ComponentModel;
using System.Windows.Input;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using BeetsMan.Desktop.Application.MediaSync;
using BeetsMan.Desktop.Presentation;

namespace BeetsMan.Desktop.Views;

/// <summary>Reviews the exact staged playlist references and file changes before publishing.</summary>
/// <remarks>2026-11-26: Bind SCR53 and SCR54 to FR-FILESYNC-001#ac-playlist-drop, ac-layouts and ac-safety.</remarks>
/// <remarks>2026-11-26: Allow column sorting and resizing while reviewing sync changes for FR-FILESYNC-001#ac-safety.</remarks>
/// <remarks>2026-11-27: Bind app-owned spacing to the accepted layout for TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout.</remarks>
internal sealed class SyncExportReview : UserControl
{
    private readonly DeviceExportViewModel model;
    private readonly Func<Guid, string?> deviceName;
    private readonly TextBlock context = new() { TextWrapping = TextWrapping.Wrap };
    private readonly StackPanel details = new StackPanel().WithSpacing(gap: 14);
    private readonly StackPanel removal = new StackPanel() { IsVisible = false, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 540 }.WithSpacing(gap: 10);
    private readonly TextBlock removalContext = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock removalPaths = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock removalFeedback = new() { TextWrapping = TextWrapping.Wrap };
    private readonly CheckBox approve = new();
    private readonly TextBlock collisions = new() { TextWrapping = TextWrapping.Wrap };
    private readonly ComboBox collisionTrack = new() { DisplayMemberBinding = new Binding(nameof(TrackPath.Path)) };
    private readonly TextBox newPath = new() { PlaceholderText = "New relative path" };
    private readonly StackPanel correction;
    private readonly Grid previewPane;
    private readonly Button cancel;
    private readonly Button publish;
    private readonly Button confirm;
    private readonly Button cancelRemoval;
    private readonly Button recheck;
    private Guid? proposalId;
    private (Guid? PlanId, string ProfileId, long ProfileRevision)? correctionScope;
    private ImmutableDictionary<Guid, string> pathEdits = ImmutableDictionary<Guid, string>.Empty;
    private Cursor? wait;

    /// <summary>Binds the dialog to the same preview owner as the staging pane.</summary>
    internal SyncExportReview(DeviceExportViewModel model, Func<Guid, string?> deviceName)
    {
        this.model = model;
        this.deviceName = deviceName;
        AutomationProperties.SetAutomationId(this, "Sync.ExportReview");
        AutomationProperties.SetAutomationId(removal, "Sync.ExportReview.Removal");
        AutomationProperties.SetAutomationId(removalPaths, "Sync.ExportReview.RemovalPaths");
        AutomationProperties.SetAutomationId(approve, "Sync.ExportReview.AcknowledgeRemoval");
        AutomationProperties.SetAutomationId(collisions, "Sync.ExportReview.Collisions");
        AutomationProperties.SetAutomationId(collisionTrack, "Sync.ExportReview.CollisionTrack");
        AutomationProperties.SetName(collisionTrack, "Track to move to a different path");
        AutomationProperties.SetAutomationId(newPath, "Sync.ExportReview.NewPath");
        cancel = Action("Cancel preview", "SCR53.C02", CliPlaybackPanel.CloseGlyph, model.CancelPreviewCommand);
        publish = Action("Publish reviewed files", "SCR53.C01", PairMediaPeerDialog.ShareGlyph, model.PublishCommand);
        confirm = Action("Confirm removal and publish", "SCR54.C01", SettingsView.CheckGlyph, model.ConfirmOwnedRemovalCommand);
        cancelRemoval = Action("Cancel removal", "SCR54.C02", CliPlaybackPanel.CloseGlyph, model.CancelPreviewCommand);
        recheck = LibraryView.IconButton("Recheck export paths", "Sync.ExportReview.RecheckPaths", SyncDirectoryView.RefreshGlyph, null);
        confirm.CommandParameter = false;
        approve.IsCheckedChanged += (_, _) => confirm.CommandParameter = approve.IsChecked == true;
        removal.Children.Add(new TextBlock { Text = "Confirm Export Removal", FontSize = 24, FontWeight = FontWeight.SemiBold });
        removal.Children.Add(removalContext);
        removal.Children.Add(removalPaths);
        removal.Children.Add(approve);
        removal.Children.Add(Message("The host library’s source files are retained."));
        removal.Children.Add(removalFeedback);
        removal.Children.Add(Actions(cancelRemoval, confirm));
        correction = new StackPanel { IsVisible = false, Children = { collisions, collisionTrack, newPath, recheck } }.WithSpacing(gap: 7);
        collisionTrack.SelectionChanged += (_, _) => ProjectBusy();
        newPath.TextChanged += (_, _) => ProjectBusy();
        recheck.Click += async (_, _) => await RecheckPathsAsync();

        var header = new StackPanel
        {
            Children = { new TextBlock { Text = "Export Preview", FontSize = 27, FontWeight = FontWeight.SemiBold }, context }
        }.WithSpacing(gap: 4);
        var scroll = new ScrollViewer { Content = details, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var footer = Actions(cancel, publish);
        previewPane = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*,Auto,Auto"), Children = { header, scroll, correction, footer }
        }.WithSpacing(rowGap: 14);
        Grid.SetRow(scroll, 1);
        Grid.SetRow(correction, 2);
        Grid.SetRow(footer, 3);
        Content = WorkspaceDialog.Frame(new Grid { Children = { previewPane, removal } });
        AttachedToVisualTree += (_, _) =>
        {
            model.PropertyChanged += ModelChanged;
            Refresh();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            model.PropertyChanged -= ModelChanged;
            Cursor = null;
            wait?.Dispose();
            wait = null;
        };
        KeyDown += (_, args) =>
        {
            if (args.Key == Key.Escape && model.CancelPreviewCommand.CanExecute(null))
            {
                model.CancelPreviewCommand.Execute(null);
                args.Handled = true;
            }
        };
        IsVisible = false;
    }

    /// <summary>Shows a current preview, the approval for its exact paths, or the scoped failure.</summary>
    private void Refresh()
    {
        var preview = model.PreviewResult;
        var show = preview is not null;
        var opening = show && !IsVisible;
        IsVisible = show;
        if (preview is null)
        {
            correctionScope = null;
            pathEdits = ImmutableDictionary<Guid, string>.Empty;
            proposalId = null;
            approve.IsChecked = false;
            Cursor = null;
            return;
        }

        var plan = preview.Plan;
        var profile = model.Layouts?.Profiles.FirstOrDefault(item => item.ProfileId == plan.ProfileId && item.Revision == plan.ProfileRevision);
        var phone = deviceName(plan.DeviceId) ?? "Selected device";
        context.Text = string.Join(" · ", new[] { phone, profile?.Name ?? plan.ProfileId, profile?.PlaylistFormat }
            .Where(value => !string.IsNullOrWhiteSpace(value)));
        details.Children.Clear();
        if (preview.Changes.Length > 0)
            details.Children.Add(FileChangesGrid(preview.Changes));
        foreach (var playlist in plan.Entries.OfType<ExportEntry.Playlist>())
        {
            details.Children.Add(new TextBlock { Text = playlist.Destination, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap });
            details.Children.Add(PlaylistGrid(playlist, phone));
        }
        foreach (var issue in preview.BlockingIssues.Where(issue => issue.Code is not ("export-destination-collision" or "invalid-track-destination")))
            details.Children.Add(Message($"{issue.Field}: {issue.Code}"));
        if (model.Failure is { } failure)
            details.Children.Add(Message(failure.Code ?? "The reviewed files could not be published."));

        ProjectCollision(preview);
        var proposal = model.RemovalProposal;
        var openingRemoval = proposal?.ProposalId != proposalId && proposal is not null;
        if (proposal?.ProposalId != proposalId)
        {
            proposalId = proposal?.ProposalId;
            approve.IsChecked = false;
        }
        removal.IsVisible = proposal is not null;
        previewPane.IsVisible = proposal is null;
        removalContext.Text = proposal is not null ? $"Confirm removal of these device-owned paths from {phone}." : null;
        removalPaths.Text = proposal is null ? null : string.Join(Environment.NewLine, proposal.Paths);
        approve.Content = $"I understand this removal will sync to {phone}";
        removalFeedback.Text = proposal is not null && model.Failure is { } removalFailure
            ? removalFailure.Code ?? string.Join(Environment.NewLine, removalFailure.Issues.Select(issue => issue.Code)) : null;
        removalFeedback.IsVisible = !string.IsNullOrEmpty(removalFeedback.Text);
        ProjectBusy();
        if (openingRemoval)
            Dispatcher.UIThread.Post(() => { if (removal.IsEffectivelyVisible) cancelRemoval.Focus(); });
        else if (opening)
            Dispatcher.UIThread.Post(() => { if (IsVisible) cancel.Focus(); });
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(DeviceExportViewModel.PreviewResult) or nameof(DeviceExportViewModel.RemovalProposal) or nameof(PresentationViewModel.Failure))
            Refresh();
        else if (args.PropertyName is nameof(PresentationViewModel.IsInteractionBlocked) or nameof(PresentationViewModel.IsWriting))
            ProjectBusy();
    }

    /// <summary>Shows host collision paths and lets the operator select the exact audio item to move.</summary>
    /// <remarks>2026-11-26: Use staged track IDs when correcting STB20 paths for FR-FILESYNC-001#ac-layouts and ac-safety.</remarks>
    private void ProjectCollision(DeviceExportPreview preview)
    {
        var scope = (preview.Plan.PlanId, preview.Plan.ProfileId, preview.Plan.ProfileRevision);
        if (correctionScope != scope)
        {
            correctionScope = scope;
            pathEdits = ImmutableDictionary<Guid, string>.Empty;
            collisionTrack.SelectedItem = null;
            newPath.Text = null;
        }
        var paths = preview.BlockingIssues.Where(issue => issue.Code is "export-destination-collision" or "invalid-track-destination")
            .Select(issue => issue.Field).Where(path => !string.IsNullOrWhiteSpace(path)).Distinct(StringComparer.Ordinal).ToArray();
        correction.IsVisible = paths.Length != 0;
        collisions.Text = paths.Length > 0 ? "Resolve the conflicting paths before publishing:\n" + string.Join(Environment.NewLine, paths) : null;
        if (!correction.IsVisible)
            return;
        var tracks = preview.Plan.Entries.SelectMany(TrackPaths).DistinctBy(track => track.Id)
            .OrderBy(track => track.Path, StringComparer.Ordinal).ToArray();
        if (collisionTrack.ItemsSource is not IEnumerable<TrackPath> before || !before.SequenceEqual(tracks))
        {
            var previous = (collisionTrack.SelectedItem as TrackPath)?.Id;
            collisionTrack.ItemsSource = tracks;
            collisionTrack.SelectedItem = previous is { } id ? tracks.FirstOrDefault(track => track.Id == id) :
                tracks.FirstOrDefault(track => paths.Contains(track.Path, StringComparer.Ordinal));
        }

        static IEnumerable<TrackPath> TrackPaths(ExportEntry entry) => entry switch
        {
            ExportEntry.Audio audio => [new(audio.TrackId, audio.Destination)],
            ExportEntry.Playlist playlist => playlist.Tracks.Select(track => new TrackPath(track.TrackId, track.Destination)),
            _ => []
        };
    }

    /// <summary>Rechecks the accumulated explicit path edits against the same reviewed profile.</summary>
    /// <remarks>2026-11-26: Keep the STB20 collision correction exact and private for FR-FILESYNC-001#ac-safety.</remarks>
    private async Task RecheckPathsAsync()
    {
        if (model.PreviewResult is not { } current || collisionTrack.SelectedItem is not TrackPath track ||
            newPath.Text is not { } path || string.IsNullOrWhiteSpace(path) || model.IsWriting)
            return;
        var profile = model.Layouts?.Profiles.FirstOrDefault(choice => choice.ProfileId == current.Plan.ProfileId && choice.Revision == current.Plan.ProfileRevision);
        if (profile is null)
            return;
        var scope = correctionScope;
        var edits = pathEdits.SetItem(track.Id, path.Trim());
        await model.ResolveLayoutCollisionCommand.ExecuteAsync(new LayoutPreviewInput(profile, new(edits)));
        if (scope == correctionScope && model.PreviewResult?.Plan.PlanRevision > current.Plan.PlanRevision)
            pathEdits = edits;
    }

    private void ProjectBusy()
    {
        var busy = model.IsInteractionBlocked;
        Cursor = busy && IsVisible ? wait ??= new Cursor(StandardCursorType.Wait) : null;
        correction.IsEnabled = !busy;
        approve.IsEnabled = !busy;
        recheck.IsEnabled = !busy && !model.IsWriting && collisionTrack.SelectedItem is TrackPath && !string.IsNullOrWhiteSpace(newPath.Text);
    }

    private static StackPanel Actions(params Button[] controls)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right }.WithSpacing(gap: 8);
        foreach (var control in controls)
            panel.Children.Add(control);
        return panel;
    }

    private static DataGrid PlaylistGrid(ExportEntry.Playlist playlist, string device)
    {
        var hasReferences = playlist.Tracks.All(track => !string.IsNullOrEmpty(track.PlaylistRelativePath));
        var grid = ReviewGrid("Sync.ExportReview.Tracks", playlist.Tracks.Select((track, index) => new TrackLine(index + 1,
            track.Destination[(track.Destination.LastIndexOf('/') + 1)..], hasReferences ? track.PlaylistRelativePath! : track.Destination,
            AudioState(track.Status))).ToArray());
        AutomationProperties.SetName(grid, $"Tracks in {playlist.Destination}");
        AddColumn(grid, "#", nameof(TrackLine.Number), 0.25);
        AddColumn(grid, "Playlist track", nameof(TrackLine.Title), 1);
        AddColumn(grid, hasReferences ? "Relative path from playlist" : "Path on device", nameof(TrackLine.Path), 2);
        AddColumn(grid, $"Audio on {device}", nameof(TrackLine.Status), 0.8);
        return grid;
    }

    /// <summary>Displays exact old and new paths from the host's reviewed changes.</summary>
    /// <remarks>2026-11-26: Bind the SCR53 path comparison for FR-FILESYNC-001#ac-safety.</remarks>
    private static DataGrid FileChangesGrid(ImmutableArray<ExportFileChange> changes)
    {
        var rows = changes.Select(change => new FileChangeLine(change.Kind.ToString(), change.Before, change.After, change.Kind switch
        {
            ExportFileChangeKind.Move or ExportFileChangeKind.Replace => "Device-owned",
            ExportFileChangeKind.Remove => "Approval needed",
            ExportFileChangeKind.Add => "Ready",
            _ => string.Empty
        })).ToArray();
        var grid = ReviewGrid("Sync.ExportReview.Changes", rows);
        AddColumn(grid, "Change", nameof(FileChangeLine.Kind), 0.7);
        AddColumn(grid, "Current path", nameof(FileChangeLine.CurrentPath), 2);
        AddColumn(grid, "Proposed path", nameof(FileChangeLine.ProposedPath), 2);
        AddColumn(grid, "Status", nameof(FileChangeLine.Status), 1);
        return grid;
    }

    private static DataGrid ReviewGrid(string id, IEnumerable rows)
    {
        var grid = new DataGrid
        {
            IsReadOnly = true, AutoGenerateColumns = false, HeadersVisibility = DataGridHeadersVisibility.Column,
            CanUserSortColumns = true, CanUserResizeColumns = true,
            GridLinesVisibility = DataGridGridLinesVisibility.Horizontal, MaxHeight = 340, ItemsSource = rows
        };
        AutomationProperties.SetAutomationId(grid, id);
        return grid;
    }

    private static void AddColumn(DataGrid grid, string name, string path, double width) => grid.Columns.Add(new DataGridTextColumn
    {
        Header = name, Binding = new Binding(path), Width = new DataGridLength(width, DataGridLengthUnitType.Star),
        MinWidth = 28
    });

    private static string AudioState(ExportAudioStatus status) => status switch
    {
        ExportAudioStatus.Present => "Already present",
        ExportAudioStatus.Staged => "Will transfer",
        ExportAudioStatus.Missing => "Missing",
        _ => "Unavailable"
    };

    private static TextBlock Message(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };

    private static Button Action(string title, string id, string icon, ICommand command)
    {
        var button = LibraryView.IconButton(title, id, icon, command);
        button.MinWidth = 48;
        return button;
    }

    /// <summary>Describes one ordered occurrence in the exported playlist.</summary>
    internal sealed record TrackLine(int Number, string Title, string Path, string Status);

    /// <summary>Describes the paths and ownership condition shown for one reviewed change.</summary>
    internal sealed record FileChangeLine(string Kind, string? CurrentPath, string? ProposedPath, string Status);

    private sealed record TrackPath(Guid Id, string Path);
}
