using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Presentation;

namespace BeetsMan.Desktop.Views;

/// <summary>Connects the Library batch toggle and its review dialog to the existing command owner.</summary>
/// <remarks>2026-11-26: Bind FR-LIBRARY-002#ac-batch-local, ac-batch-review, ac-batch-commit, ac-batch-revert and ac-batch-toggle-off.</remarks>
/// <remarks>2026-11-27: Bind app-owned spacing to the accepted layout for TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout.</remarks>
internal sealed partial class LibraryBatchControls
{
    private readonly LibraryBatchViewModel model;
    private readonly Func<Guid, CatalogRow?> trackMetadata;
    private readonly ToggleSwitch toggle = new() { OnContent = "Batch mode", OffContent = "Batch mode" };
    private readonly TextBlock summary = new() { TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock guidance = new() { TextWrapping = TextWrapping.Wrap };
    /// <summary>Shows alternating rows for the retained batch operations.</summary>
    /// <remarks>2026-12-29: Use the shared row surfaces for TR-DESKTOPSTYLE-ARCH-001#ac-visible-row-order.</remarks>
    private readonly StackPanel changes = DesktopTheme.StyleDataList(new StackPanel()).WithSpacing(gap: 12);
    private readonly StackPanel importRows = DesktopTheme.StyleDataList(new StackPanel { IsVisible = false }).WithSpacing(gap: 12);
    private readonly Button review;
    private readonly Button cancel;
    private readonly Button commit;
    private readonly Button revert;
    private readonly Button refresh;
    private readonly Button resume;
    private readonly Button importChoices;
    private LibraryBatchReview? displayed;
    private LibraryBatchImportReviews? displayedImports;
    private Cursor? wait;
    private bool dialogOpen;
    private bool keepEnabled;
    private bool importsRequested;

    /// <summary>Creates independent toolbar and dialog surfaces with one projection of the local batch.</summary>
    internal LibraryBatchControls(LibraryBatchViewModel model, Func<Guid, CatalogRow?> trackMetadata)
    {
        this.model = model;
        this.trackMetadata = trackMetadata;
        AutomationProperties.SetAutomationId(toggle, "Library.Batch.Toggle");
        AutomationProperties.SetName(toggle, "Batch mode");
        AutomationProperties.SetAutomationId(summary, "Library.Batch.Status");
        AutomationProperties.SetAutomationId(changes, "Library.Batch.Changes");
        review = Action("Review changes", "Review", () => OpenAsync(leaveModeOn: true));
        cancel = Action("Cancel", "Cancel", () => { Close(); return Task.CompletedTask; });
        commit = Action("Commit batch", "Commit", () => model.CommitCommand.ExecuteAsync(keepEnabled));
        revert = Action("Revert batch", "Revert", () => model.RevertCommand.ExecuteAsync(keepEnabled));
        refresh = Action("Refresh changes", "Refresh", RefreshAsync);
        resume = Action("Resume commit", "Resume", () => model.ResumeCommitCommand.ExecuteAsync(null));
        importChoices = Action("Review import choices", "ImportChoices", OpenImportChoicesAsync);
        toggle.Click += async (_, _) => await ChangeModeAsync();

        Toolbar = new WrapPanel { Orientation = Orientation.Horizontal, Children = { toggle, review, summary } }.WithSpacing(itemGap: 8, lineGap: 5);
        AutomationProperties.SetAutomationId(importRows, "Library.Batch.Imports");
        var scroll = new ScrollViewer { Content = new StackPanel { Children = { changes, importRows } }.WithSpacing(gap: 18),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        var header = new StackPanel { Children =
            { new TextBlock { Text = "Review library changes", FontSize = 27, FontWeight = FontWeight.SemiBold }, guidance } }.WithSpacing(gap: 6);
        var actions = new WrapPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, refresh, importChoices, resume, revert, commit }
        }.WithSpacing(itemGap: 8, lineGap: 5);
        var content = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), Children = { header, scroll, actions } }.WithSpacing(rowGap: 15);
        Grid.SetRow(scroll, 1);
        Grid.SetRow(actions, 2);
        Dialog = WorkspaceDialog.Frame(content);
        AutomationProperties.SetAutomationId(Dialog, "Library.Batch.Dialog");
        Dialog.KeyDown += (_, args) =>
        {
            if (args.Key != Key.Escape || !cancel.IsEnabled)
                return;
            Close();
            args.Handled = true;
        };
        Toolbar.AttachedToVisualTree += (_, _) =>
        {
            model.PropertyChanged += BatchChanged;
            model.OpenReviewCommand.CanExecuteChanged += ReviewAvailabilityChanged;
            Project();
        };
        Toolbar.DetachedFromVisualTree += (_, _) =>
        {
            model.PropertyChanged -= BatchChanged;
            model.OpenReviewCommand.CanExecuteChanged -= ReviewAvailabilityChanged;
            ProjectWait(false);
        };
        Project();
    }

    /// <summary>Gets the persistent toggle and entry point for pending changes.</summary>
    internal Control Toolbar { get; }

    /// <summary>Gets the modal surface that lists the exact review before resolution.</summary>
    internal Border Dialog { get; }

    /// <summary>Refreshes the catalog labels when visible metadata becomes available.</summary>
    internal void RefreshMetadata() => PresentChanges(model.Review);

    /// <summary>Routes turning off a nonempty batch to review while keeping the current mode in effect.</summary>
    private async Task ChangeModeAsync()
    {
        Project();
        if (model.Mode is not { } mode)
            return;
        if (mode is { IsEnabled: true, ChangeCount: > 0 })
        {
            await OpenAsync(leaveModeOn: false);
            return;
        }
        if (!model.SetModeCommand.CanExecute(!mode.IsEnabled))
            return;
        await model.SetModeCommand.ExecuteAsync(!mode.IsEnabled);
        if (mode.IsEnabled && model.Failure is { Code: "library-batch-resolution-required" or "stale-library-batch-mode" })
        {
            await model.LoadCommand.ExecuteAsync(null);
            if (model.Mode is { IsEnabled: true, ChangeCount: > 0 })
                await OpenAsync(leaveModeOn: false);
        }
    }

    private async Task OpenAsync(bool leaveModeOn)
    {
        if (!model.OpenReviewCommand.CanExecute(null))
            return;
        keepEnabled = leaveModeOn;
        dialogOpen = true;
        importsRequested = false;
        displayed = null;
        displayedImports = null;
        changes.Children.Clear();
        importRows.Children.Clear();
        Project();
        cancel.Focus();
        await RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        // Commit and revert remain disabled until the current revision has been displayed after this request.
        var request = model.OpenReviewCommand.ExecuteAsync(null);
        Project();
        await request;
        Project();
    }

    /// <summary>Loads the choices for the existing sealed approval without submitting a new publication.</summary>
    /// <remarks>2026-11-26: Preserve the batch identity while reviewing optional album matches for FR-BEETS-001#ac-import.</remarks>
    private async Task OpenImportChoicesAsync()
    {
        if (!model.OpenImportReviewsCommand.CanExecute(null))
            return;
        importsRequested = true;
        var loading = model.OpenImportReviewsCommand.ExecuteAsync(null);
        Project();
        await loading;
        Project();
    }

    private void Close()
    {
        dialogOpen = false;
        Project();
    }

    /// <summary>Projects only accepted mode and review results and reflects interaction blocking on the affected surface.</summary>
    private void Project()
    {
        var mode = model.Mode;
        var pending = mode?.ChangeCount ?? 0;
        var current = model.Review;
        var blocked = model.IsInteractionBlocked;
        if (mode is { ChangeCount: 0 })
            dialogOpen = false;
        if (dialogOpen && displayed != current)
            PresentChanges(current);
        Dialog.IsVisible = dialogOpen;
        toggle.IsChecked = mode?.IsEnabled == true;
        toggle.IsEnabled = mode is { IsCommitting: false } && model.SetModeCommand.CanExecute(!mode.IsEnabled);
        review.IsVisible = pending > 0;
        review.IsEnabled = model.OpenReviewCommand.CanExecute(null);
        var failure = model.Failure;
        summary.Text = mode?.IsCommitting == true ? "Batch commit pending" : pending > 0 ? $"{pending} local changes" :
            model.LastCommit is not null ? "Batch committed" : failure?.Code ?? string.Empty;
        var ready = current is not null && !model.OpenReviewCommand.IsRunning;
        cancel.IsEnabled = !blocked;
        commit.IsVisible = mode?.IsCommitting != true;
        commit.IsEnabled = ready && model.CommitCommand.CanExecute(keepEnabled);
        revert.IsEnabled = ready && model.RevertCommand.CanExecute(keepEnabled);
        refresh.IsVisible = !ready;
        refresh.IsEnabled = !blocked && model.OpenReviewCommand.CanExecute(null);
        resume.IsVisible = mode?.IsCommitting == true;
        resume.IsEnabled = model.ResumeCommitCommand.CanExecute(null) && !model.OpenImportReviewsCommand.IsRunning &&
            model.ImportReviews?.Entries.Any(entry => entry.Action is null) != true;
        importChoices.IsVisible = mode?.IsCommitting == true && current?.Entries.Any(entry => entry.Change is LibraryBatchChange.Import) == true;
        importChoices.IsEnabled = model.OpenImportReviewsCommand.CanExecute(null);
        importChoices.Content = importsRequested ? "Refresh import choices" : "Review import choices";
        importRows.IsVisible = dialogOpen && importsRequested && mode?.IsCommitting == true;
        importRows.IsEnabled = !blocked;
        if (importRows.IsVisible && (displayedImports != model.ImportReviews || importRows.Children.Count == 0))
            PresentImportChoices(model.ImportReviews);
        guidance.Text = failure is { Code: "library-batch-publication-pending" } ? "The host is processing the approved batch." :
            failure is not null ? failure.Issues.FirstOrDefault()?.Code ?? failure.Code ?? "The batch could not be resolved." :
            blocked ? "Resolving the batch…" : model.OpenReviewCommand.IsRunning ? "Loading changes…" :
            !ready ? "Refresh to see the current batch changes." : keepEnabled ? "Commit the reviewed changes to share them with peers, or revert them." :
            "Commit or revert these changes to turn batch mode off.";
        ProjectWait(blocked && TopLevel.GetTopLevel(Toolbar) is not null);
    }

    private void ProjectWait(bool blocked)
    {
        if (blocked)
        {
            wait ??= new Cursor(StandardCursorType.Wait);
            if (dialogOpen)
                Dialog.Cursor = wait;
            else
                Toolbar.Cursor = wait;
        }
        else if (wait is { } cursor)
        {
            Toolbar.ClearValue(InputElement.CursorProperty);
            Dialog.ClearValue(InputElement.CursorProperty);
            cursor.Dispose();
            wait = null;
        }
    }

    /// <summary>Lists each operation in durable order with the exact proposed values or affected files.</summary>
    private void PresentChanges(LibraryBatchReview? current)
    {
        displayed = current;
        changes.Children.Clear();
        if (current is null)
            return;
        foreach (var entry in current.Entries)
        {
            var (title, lines) = Describe(entry.Change);
            var text = string.Join(Environment.NewLine, lines.Prepend(title));
            var row = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap };
            AutomationProperties.SetAutomationId(row, $"Library.Batch.Change.{entry.Position}");
            changes.Children.Add(new Border { BorderBrush = Brushes.LightGray, BorderThickness = new Thickness(0, 0, 0, 1),
                Child = row }.WithSpacing(padding: new Thickness(0, 5, 0, 10)));
        }
    }

    /// <summary>Formats each recorded change for the batch approval dialog.</summary>
    /// <remarks>2026-11-30: Include standalone favorite changes in the existing FR-LIBRARY-002#ac-batch-review dialog.</remarks>
    /// <remarks>2026-12-13: FR-LIBRARY-002#ac-batch-review includes exact native import, maintenance and tag effects.</remarks>
    private (string Title, IEnumerable<string> Lines) Describe(LibraryBatchChange change) => change switch
    {
        LibraryBatchChange.TrackTags tags => ($"Edit tags · {TrackName(tags.TrackId)}",
            tags.Changes.Select(field => $"{field.Key}: {tags.Before.GetValueOrDefault(field.Key) ?? "(empty)"} → {field.Value ?? "(remove)"}")),
        LibraryBatchChange.NativeMetadata native => DescribeNativeMetadata(native),
        _ when change.IsNativeManagement => DescribeNativeManagementChange(change),
        LibraryBatchChange.TrackRating rating => ($"Rate track · {TrackName(rating.TrackId)}",
            [$"Rating: {RatingText(rating.Before)} → {RatingText(rating.Rating)}"]),
        LibraryBatchChange.Favorite favorite => (favorite.IsFavorite ? $"Add {TrackName(favorite.TrackId)} to favorites" :
            $"Remove {TrackName(favorite.TrackId)} from favorites", []),
        LibraryBatchChange.Import import => ("Import copies", import.Files.Select(file => file.Name)),
        LibraryBatchChange.Organize organize => ("Organize files", organize.Plan.Moves.Select(move => $"{move.Source} → {move.Destination}")),
        LibraryBatchChange.Remove remove => (remove.Approval.Mode == RemovalMode.CatalogAndAudio ? "Delete audio and remove from library" : "Remove from library",
            remove.Plan.TrackIds.Select(TrackName).Concat(remove.Plan.AudioPaths)),
        LibraryBatchChange.Playlist playlist => ($"Save {playlist.Name} ({playlist.Entries.Length} tracks)",
            playlist.Entries.Select((entry, index) => $"{index + 1}. {TrackName(entry.TrackId)}")),
        _ => throw new ArgumentOutOfRangeException(nameof(change))
    };

    private (string Title, IEnumerable<string> Lines) DescribeNativeMetadata(LibraryBatchChange.NativeMetadata change)
    {
        var intent = change.Intent;
        var title = intent.Before?.Title ?? intent.Accepted?.Title ?? TrackName(intent.StableEntityId);
        if (intent.Accepted is not { } accepted)
            return ($"Remove {title} from library", []);

        var next = NativeReplicaTrackTagPatch.Visible(accepted);
        if (intent.Before is not { } before)
            return ($"Add {title} to library", next.Select(field => $"{field.Key}: {field.Value}"));

        var prior = NativeReplicaTrackTagPatch.Visible(before);
        return ($"Edit tags · {title}", prior.Keys.Union(next.Keys, StringComparer.Ordinal)
            .Where(field => !string.Equals(prior.GetValueOrDefault(field), next.GetValueOrDefault(field), StringComparison.Ordinal))
            .Select(field => $"{field}: {prior.GetValueOrDefault(field) ?? "(empty)"} → {next.GetValueOrDefault(field) ?? "(remove)"}"));
    }

    /// <summary>Shows album sources, available matches, and the accepted decision for each import entry.</summary>
    /// <remarks>2026-11-26: Bind explicit match, keep tags, and skip choices to the displayed entry for FR-BEETS-001#ac-import.</remarks>
    private void PresentImportChoices(LibraryBatchImportReviews? reviews)
    {
        displayedImports = reviews;
        importRows.Children.Clear();
        importRows.Children.Add(DesktopTheme.StyleDataListHeading(new TextBlock { Text = "Import choices", FontWeight = FontWeight.SemiBold, FontSize = 19 }));
        if (reviews is null || reviews.Entries.IsDefaultOrEmpty)
        {
            importRows.Children.Add(DesktopTheme.StyleDataListHeading(Text("No import choices are available yet.")));
            return;
        }

        foreach (var entry in reviews.Entries)
        {
            var panel = new StackPanel().WithSpacing(gap: 6);
            var id = $"Import.{entry.Position}";
            if (!entry.Album.SourceNames.IsDefaultOrEmpty)
                panel.Children.Add(Text(string.Join(Environment.NewLine, entry.Album.SourceNames)));
            if (entry.Action is { } action)
            {
                panel.Children.Add(Text(action switch
                {
                    ImportAction.UseMatch applied => $"Selected match: {entry.Album.Matches.FirstOrDefault(match => match.MatchId == applied.MatchId)?.Title}",
                    ImportAction.KeepTags => "Keeping existing tags",
                    ImportAction.Skip => "Skipping this import",
                    _ => throw new ArgumentOutOfRangeException(nameof(action))
                }));
            }
            else
            {
                foreach (var match in entry.Album.Matches)
                {
                    panel.Children.Add(Text($"{match.Title} · {match.Artist}"));
                    if (match.Details is { } details)
                    {
                        var edition = string.Join(" · ", new[] { details.ReleaseDate, details.Country,
                            details.ReleaseTrackCount is int count ? $"{count} tracks" : null }.Where(part => !string.IsNullOrEmpty(part)));
                        if (edition.Length > 0)
                            panel.Children.Add(Text(edition));
                        if (!details.Tracks.IsDefaultOrEmpty)
                            panel.Children.Add(Text(string.Join(Environment.NewLine, details.Tracks.Select(track =>
                                $"{track.SourceIndex + 1}. {track.OriginalTitle} → {track.ProposedTitle ?? "No title proposed"}"))));
                    }
                    var selection = new BatchImportMatchSelection(entry.Position, match.MatchId);
                    var choose = Action("Use this match", $"{id}.Match.{match.MatchId:N}", () => model.UseMatchCommand.ExecuteAsync(selection));
                    choose.IsEnabled = match.Details?.CanApply == true;
                    panel.Children.Add(choose);
                }
                panel.Children.Add(new StackPanel { Orientation = Orientation.Horizontal, Children =
                    {
                        Action("Keep existing tags", $"{id}.KeepTags", () => model.KeepTagsCommand.ExecuteAsync(entry.Position)),
                        Action("Skip this import", $"{id}.Skip", () => model.SkipImportCommand.ExecuteAsync(entry.Position))
                    } }.WithSpacing(gap: 8));
            }
            importRows.Children.Add(panel);
        }
    }

    private static TextBlock Text(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };

    private string TrackName(Guid track) => trackMetadata(track)?.Title ?? track.ToString("D");

    /// <summary>Formats a reviewed rating or an explicit clear for FR-LIBRARY-003#ac-rating-batch.</summary>
    private static string RatingText(int? rating) => rating is { } stars
        ? FormattableString.Invariant($"{stars} {(stars == 1 ? "star" : "stars")}") : "Unrated";
    private void BatchChanged(object? sender, PropertyChangedEventArgs args) => Project();
    private void ReviewAvailabilityChanged(object? sender, EventArgs args) => Project();

    private static Button Action(string label, string id, Func<Task> invoke)
    {
        var button = new Button { Content = label };
        AutomationProperties.SetAutomationId(button, "Library.Batch." + id);
        button.Click += async (_, _) => await invoke();
        return button;
    }
}
