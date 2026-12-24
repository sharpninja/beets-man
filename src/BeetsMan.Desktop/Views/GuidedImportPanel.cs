using System.Collections.Immutable;
using System.ComponentModel;
using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Presentation;
using CommunityToolkit.Mvvm.Input;

namespace BeetsMan.Desktop.Views;

/// <summary>Displays source selection, confirmed copy progress, and the registered desktop's library jobs.</summary>
/// <remarks>2026-11-26: Bind SCR36 through SCR38 and STB08 for FR-BEETS-001#ac-import and ac-recover.</remarks>
/// <remarks>2026-11-26: Restore and page persisted SCR38 jobs for FR-BEETS-001#ac-recover.</remarks>
/// <remarks>2026-11-27: Bind app-owned spacing to the accepted layout for TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout.</remarks>
internal sealed class GuidedImportPanel
{
    private const string CloseGlyph = "M 2,0 L 8,6 L 14,0 L 16,2 L 10,8 L 16,14 L 14,16 L 8,10 L 2,16 L 0,14 L 6,8 L 0,2 Z";
    private readonly HostLibraryViewModel host;
    private readonly ShellViewModel shell;
    private readonly TagEditViewModel? tags;
    private readonly string hostName;
    private readonly DataGrid sources = Table("Import.Sources");
    private readonly DataGrid comparison = Table("Import.Comparison");
    private readonly ListBox candidates = Named(new ListBox(), "Import.Candidates");
    private readonly DataGrid jobs = Table("Library.Jobs.List");
    private readonly TextBlock destination = new();
    private readonly TextBlock progress = Named(new TextBlock(), "Import.Progress");
    private readonly TextBlock sourceFeedback = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock reviewFeedback = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock candidateDetails = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock phase = Named(new TextBlock(), "Library.Jobs.Phase");
    private readonly TextBlock jobDetails = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock jobFeedback = Named(new TextBlock { TextWrapping = TextWrapping.Wrap }, "Library.Jobs.Feedback");
    private readonly Button browse;
    private readonly Button upload;
    private readonly Button cancel;
    private readonly Button use;
    private readonly Button keep;
    private readonly Button skip;
    private readonly Button closeReview;
    private readonly Button inspect;
    private readonly Button retry;
    private readonly Button moreJobs;
    private readonly DispatcherTimer poll = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private readonly Dictionary<Guid, LibraryJobStatus> observed = [];
    private readonly Dictionary<Guid, LibraryJobKind> jobKinds = [];
    private readonly Dictionary<Guid, TrackTagJob> tagJobs = [];
    private ImportSourceSelection? displayedSources;
    private LibraryJobsPage? displayedHistory;
    private ImportReviewItem? displayedReview;
    private ImportMatch? displayedMatch;
    private int displayedCopies = -1;
    private bool openingSources;
    private bool openingReview;
    private bool watching;
    private bool offerReview;
    private Cursor? waitCursor;

    /// <summary>Connects import and review actions to the active desktop and host command owners.</summary>
    /// <remarks>2026-11-26: Retain confirmed track tag results in SCR38 for FR-BEETS-001#ac-edit.</remarks>
    internal GuidedImportPanel(HostLibraryViewModel host, ShellViewModel shell, string? hostName, TagEditViewModel? tags = null)
    {
        this.host = host;
        this.shell = shell;
        this.tags = tags;
        this.hostName = hostName ?? "the library host";
        OpenSourcesButton = Action("Import audio", "Library.Import", "M 6,1 H 9 V 6 H 14 V 9 H 9 V 14 H 6 V 9 H 1 V 6 H 6 Z", OpenSourcesAsync);
        OpenJobsButton = Action("Library jobs", "Library.OpenJobs", "F0 M 1,2 H 15 V 15 H 1 Z M 3,5 H 13 V 7 H 3 Z M 3,10 H 13 V 12 H 3 Z",
            OpenJobsAsync);
        browse = Action("Browse files", "Import.BrowseFiles", "M 1,3 H 7 L 9,5 H 15 V 14 H 1 Z", () => host.PickSourcesCommand.ExecuteAsync(null));
        upload = Action("Upload copies", "SCR36.C01", "M 7,0 L 13,6 H 9 V 11 H 5 V 6 H 1 Z M 1,12 H 13 V 15 H 1 Z", UploadAsync);
        cancel = Action("Cancel import selection", "SCR36.C02", CloseGlyph, CancelSourcesAsync);
        var closeSource = Action("Close import source", "Import.Source.Close", CloseGlyph, CloseSourcesAsync);
        AddColumn(sources, "File", nameof(SourceLine.Name), 2);
        AddColumn(sources, "Format", nameof(SourceLine.Format), 0.7);
        AddColumn(sources, "Size", nameof(SourceLine.Size), 0.8, nameof(SourceLine.Bytes));
        AddColumn(sources, "Upload", nameof(SourceLine.Status), 1);
        var drop = new Border { BorderBrush = Brushes.Gray, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5), Child = Panel(Heading("Drop audio files or a folder here", 15), destination, Actions(browse)) }.WithSpacing(padding: new Thickness(12));
        BindDrop(drop);
        SourceDialog = WorkspaceDialog.Frame(Panel(Title("Import Source", closeSource), drop, sources, progress, sourceFeedback, Actions(cancel, upload)),
            maxWidth: 850, centered: true);
        SourceDialog.IsVisible = false;

        use = Action("Use match", "SCR37.C01", SettingsView.CheckGlyph, () =>
            ChooseAsync(host.ChooseImportMatchCommand, (candidates.SelectedItem as ImportMatch)?.MatchId));
        keep = Action("Keep tags", "SCR37.C02", "M 1,3 H 14 V 13 H 1 Z", () => ChooseAsync(host.KeepTagsCommand, null));
        skip = Action("Skip album", "SCR37.C03", "M 1,2 L 10,7 L 1,12 Z M 11,2 H 14 V 12 H 11 Z", () => ChooseAsync(host.SkipImportItemCommand, null));
        closeReview = Action("Close autotag review", "Import.Review.Close", CloseGlyph, CloseReviewAsync);
        candidates.ItemTemplate = new FuncDataTemplate<ImportMatch>((item, _) => new TextBlock { Text = item is null ? null : item.Title + " · " + item.Artist,
            TextWrapping = TextWrapping.Wrap });
        AddColumn(comparison, "Source tag", nameof(ComparisonLine.OriginalTitle), 2);
        AddColumn(comparison, "Suggested tag", nameof(ComparisonLine.ProposedTitle), 2);
        AddColumn(comparison, "Match", nameof(ComparisonLine.Status), 0.66);
        var details = Panel(candidateDetails, comparison);
        var reviewContent = new Grid { ColumnDefinitions = new ColumnDefinitions("*,2*"), Children = { candidates, details } }.WithSpacing(columnGap: 14);
        Grid.SetColumn(details, 1);
        ReviewDialog = WorkspaceDialog.Frame(Panel(Title("Autotag Review", closeReview), reviewContent, reviewFeedback, Actions(skip, keep, use)),
            maxWidth: 950, centered: true);
        AutomationProperties.SetAutomationId(ReviewDialog, "Import.Review");
        ReviewDialog.IsVisible = false;

        inspect = Action("Inspect job", "SCR38.C02", SettingsView.CheckGlyph, InspectAsync);
        retry = Action("Retry job", "SCR38.C01", SettingsView.ResetGlyph, RetryAsync);
        moreJobs = LibraryView.IconButton("More library jobs", "Library.Jobs.NextPage", "M 4,1 L 11,7 L 4,13 L 2,11 L 7,7 L 2,3 Z", host.LoadJobsCommand);
        AddColumn(jobs, "Job", nameof(JobLine.DisplayId), 1.25, nameof(JobLine.JobId), minWidth: 180);
        AddColumn(jobs, "Operation", nameof(JobLine.Operation), 2);
        AddColumn(jobs, "Status", nameof(JobLine.StatusText), 1, nameof(JobLine.Phase));
        AddColumn(jobs, "Job revision", nameof(JobLine.Revision), 0.7);
        AutomationProperties.SetAutomationId(jobDetails, "Library.Jobs.Details");
        Jobs = Panel(Heading("Library jobs", 27), jobs, phase, jobDetails, jobFeedback, Actions(moreJobs, inspect, retry));
        Jobs.WithSpacing(margin: new Thickness(18));
        Jobs.IsVisible = false;
        candidates.SelectionChanged += (_, _) => ProjectReview();
        jobs.SelectionChanged += (_, _) => { ProjectJobDetails(); ProjectActions(); };
        Jobs.AttachedToVisualTree += (_, _) =>
        {
            host.PropertyChanged += ModelChanged;
            shell.PropertyChanged += ModelChanged;
            poll.Start();
            Project();
        };
        Jobs.DetachedFromVisualTree += (_, _) =>
        {
            poll.Stop();
            host.PropertyChanged -= ModelChanged;
            shell.PropertyChanged -= ModelChanged;
            ApplyWait(false);
        };
        poll.Tick += async (_, _) => await FollowJobAsync();
        Project();
    }

    /// <summary>Gets the source selector entry point.</summary>
    internal Button OpenSourcesButton { get; }
    /// <summary>Gets the library jobs entry point.</summary>
    internal Button OpenJobsButton { get; }
    /// <summary>Gets the window-owned import selector.</summary>
    internal Border SourceDialog { get; }
    /// <summary>Gets the window-owned review for the active job item.</summary>
    internal Border ReviewDialog { get; }
    /// <summary>Gets the current and persisted jobs for the authenticated desktop.</summary>
    internal StackPanel Jobs { get; }

    /// <summary>Opens the authorized job roster and checks which job actions the desktop may use.</summary>
    /// <remarks>2026-11-26: Allow a fresh SCR38 window to discover jobs under FR-BEETS-001#ac-recover.</remarks>
    private async Task OpenJobsAsync()
    {
        await shell.NavigateCommand.ExecuteAsync(new(Workspace.LibraryJobs));
        if (shell.State?.Route.Workspace == Workspace.LibraryJobs)
            await Task.WhenAll(host.LoadJobsCommand.ExecuteAsync(null), host.RefreshJobAccessAsync(CancellationToken.None));
    }

    /// <summary>Follows the accepted SCR39 job without carrying the local draft into the host outcome.</summary>
    /// <remarks>2026-11-26: Show exact publication and metadata for FR-BEETS-001#ac-edit and ac-recover.</remarks>
    internal async Task ShowTagJobAsync(LibraryJobReceipt receipt, Guid trackId, ImmutableArray<(string Key, string Label)> fields)
    {
        if (tags is null)
            return;
        tagJobs[receipt.JobId] = new(trackId, fields);
        jobKinds[receipt.JobId] = LibraryJobKind.TrackTags;
        if (!host.FollowAcceptedJob(receipt))
        {
            tagJobs.Remove(receipt.JobId);
            jobKinds.Remove(receipt.JobId);
            return;
        }
        offerReview = false;
        await shell.NavigateCommand.ExecuteAsync(new(Workspace.LibraryJobs));
        if (host.Job?.JobId == receipt.JobId && shell.State?.Route.Workspace == Workspace.LibraryJobs)
            await Task.WhenAll(host.InspectJobCommand.ExecuteAsync(receipt.JobId), host.LoadJobsCommand.ExecuteAsync(null),
                host.RefreshJobAccessAsync(CancellationToken.None));
    }

    /// <summary>Opens the current host-backed guided import source review.</summary>
    /// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-explicit-provider shares the existing command owner with the metadata settings route.</remarks>
    internal async Task OpenSourcesAsync()
    {
        if (openingSources || SourceOverlay() is not null || !host.IsActive)
            return;
        openingSources = true;
        try
        {
            await shell.OpenOverlayAsync(host.Scope.OwnerId, new OverlayIntent.ImportSources(), CancellationToken.None);
            if (SourceOverlay() is not null && !host.IsUploadingCopies)
                await host.OpenLibraryCommand.ExecuteAsync(null);
        }
        finally
        {
            openingSources = false;
            Project();
        }
    }

    /// <summary>Closes the source view while allowing already approved copies to continue.</summary>
    private Task CloseSourcesAsync() => SourceOverlay() is { } current
        ? shell.CloseDialogCommand.ExecuteAsync(current.OverlayId) : Task.CompletedTask;

    /// <summary>Discards an unsubmitted selection and leaves the library alone.</summary>
    private async Task CancelSourcesAsync()
    {
        if (host.IsWriting || host.IsUploadingCopies)
            return;
        host.SourceSelection = null;
        if (SourceOverlay() is { } current)
            await shell.CancelDialogCommand.ExecuteAsync(current.OverlayId);
    }

    /// <summary>Starts the approved copy and offers its review only if the initiating surface is still current.</summary>
    private async Task UploadAsync()
    {
        if (SourceOverlay() is not { } current || !host.UploadCopiesCommand.CanExecute(null))
            return;
        await host.UploadCopiesCommand.ExecuteAsync(null);
        if (host.Failure is not null || host.SourceSelection is not null || SourceOverlay()?.OverlayId != current.OverlayId)
            return;
        var route = shell.State?.Route;
        await shell.CloseDialogCommand.ExecuteAsync(current.OverlayId);
        if (host.AcceptedJob is { JobId: var id } && route == shell.State?.Route)
        {
            offerReview = true;
            await shell.NavigateCommand.ExecuteAsync(new(Workspace.LibraryJobs));
            await Task.WhenAll(host.InspectJobCommand.ExecuteAsync(id), host.LoadJobsCommand.ExecuteAsync(null));
            await OfferReviewAsync();
        }
    }

    private async Task InspectAsync()
    {
        if (jobs.SelectedItem is not JobLine line)
            return;
        if (tagJobs.TryGetValue(line.JobId, out var tagJob) && tagJob.Snapshot is null)
            tagJobs[line.JobId] = tagJob with { ReadAttempted = false };
        await host.InspectJobCommand.ExecuteAsync(line.JobId);
        offerReview = host.Failure is null && host.Job?.JobId == line.JobId && (jobs.SelectedItem as JobLine)?.JobId == line.JobId;
        await OfferReviewAsync();
    }

    private async Task RetryAsync()
    {
        if (jobs.SelectedItem is not JobLine line || !CanRetry(line))
            return;
        await host.RetryJobCommand.ExecuteAsync(null);
        offerReview = host.Failure is null;
        if (offerReview)
            await host.InspectJobCommand.ExecuteAsync(line.JobId);
        await OfferReviewAsync();
    }

    /// <summary>Follows nonterminal jobs while the operator uses other parts of the window.</summary>
    private async Task FollowJobAsync()
    {
        if (watching || !host.IsActive || host.IsWriting || host.Job is not { } job)
            return;
        watching = true;
        try
        {
            if (job.Phase is LibraryJobPhase.Accepted or LibraryJobPhase.Running)
                await host.RefreshJobAsync(job.JobId, CancellationToken.None);
            if (tags is not null && host.Job is { Phase: LibraryJobPhase.Published, CatalogRevision: { } revision } published &&
                tagJobs.TryGetValue(published.JobId, out var tagJob) && !tagJob.ReadAttempted)
            {
                var attempted = tagJob with { ReadAttempted = true };
                tagJobs[published.JobId] = attempted;
                await tags.ReadPublishedTagsAsync(tagJob.TrackId, revision, snapshot =>
                {
                    if (tagJobs.GetValueOrDefault(published.JobId) != attempted)
                        return;
                    tagJobs[published.JobId] = attempted with { Snapshot = snapshot };
                    ProjectJob();
                }, CancellationToken.None);
            }
            await OfferReviewAsync();
        }
        finally { watching = false; }
    }

    private async Task OfferReviewAsync()
    {
        if (!offerReview || openingReview || shell.State is not { Route.Workspace: Workspace.LibraryJobs, Overlays.IsEmpty: true } ||
            host.Job is not { Phase: LibraryJobPhase.ReviewRequired, Review: { } review } job ||
            observed.GetValueOrDefault(job.JobId)?.Revision != job.Revision)
            return;
        openingReview = true;
        try
        {
            await shell.OpenOverlayAsync(host.Scope.OwnerId, new OverlayIntent.ReviewImport(job.JobId, review.ItemId), CancellationToken.None);
            if (ReviewOverlay() is not null)
                offerReview = false;
        }
        finally { openingReview = false; }
    }

    private async Task ChooseAsync(IAsyncRelayCommand command, object? input)
    {
        if (ReviewOverlay() is not { } overlay || host.Job is not { Review: { } } current || !command.CanExecute(input))
            return;
        await command.ExecuteAsync(input);
        if (host.Failure is not null || TopOverlay()?.OverlayId != overlay.OverlayId || host.Job?.Phase == LibraryJobPhase.ReviewRequired)
            return;
        await shell.CloseDialogCommand.ExecuteAsync(overlay.OverlayId);
        await host.InspectJobCommand.ExecuteAsync(current.JobId);
    }

    private async Task CloseReviewAsync()
    {
        offerReview = false;
        if (ReviewOverlay() is { } current && !host.IsWriting)
            await shell.CancelDialogCommand.ExecuteAsync(current.OverlayId);
    }

    private void BindDrop(Border target)
    {
        DragDrop.SetAllowDrop(target, true);
        target.AddHandler(DragDrop.DragOverEvent, (_, args) =>
        {
            args.DragEffects = CanPickSources() && args.DataTransfer.Formats.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None;
            args.Handled = true;
        });
        target.AddHandler(DragDrop.DropEvent, async (_, args) =>
        {
            var paths = args.DataTransfer.TryGetFiles()?.Select(item => item.TryGetLocalPath()).OfType<string>().ToImmutableArray() ?? [];
            args.Handled = true;
            args.DragEffects = CanPickSources() && !paths.IsEmpty ? DragDropEffects.Copy : DragDropEffects.None;
            if (args.DragEffects == DragDropEffects.Copy)
                await host.DropSourcesCommand.ExecuteAsync(paths);
        });
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs args) => Project();

    private void Project()
    {
        SourceDialog.IsVisible = SourceOverlay() is not null;
        ReviewDialog.IsVisible = ReviewOverlay() is not null || host.IsWriting && TopOverlay()?.Intent is OverlayIntent.ReviewImport;
        ProjectSources();
        ProjectJob();
        ProjectReview();
        var failure = host.Failure;
        var feedback = failure?.Issues.FirstOrDefault()?.Code ?? failure?.Code ?? string.Empty;
        sourceFeedback.Text = openingSources ? "Checking host access…" : feedback;
        sourceFeedback.IsVisible = sourceFeedback.Text.Length > 0;
        reviewFeedback.Text = feedback;
        reviewFeedback.IsVisible = feedback.Length > 0;
        jobFeedback.Text = host.IsUploadingCopies ? progress.Text : feedback.Length > 0 ? feedback : host.JobHistoryUnavailable
            ? "Job history is unavailable. Reopen Library jobs to try again." : string.Empty;
        jobFeedback.IsVisible = !string.IsNullOrEmpty(jobFeedback.Text);
        ProjectActions();
        ApplyWait((SourceDialog.IsVisible || ReviewDialog.IsVisible) && host.IsWriting);
    }

    private void ProjectSources()
    {
        var selected = host.SourceSelection;
        var copied = host.CopiedSourceCount;
        var batch = host.BatchMode is { IsEnabled: true };
        destination.Text = batch ? "Private batch on this desktop" : $"Staged copies on {hostName}";
        if (displayedSources != selected || displayedCopies != copied)
        {
            displayedSources = selected;
            displayedCopies = copied;
            sources.ItemsSource = selected?.Names.Select((name, index) =>
                new SourceLine(name, index < selected.Sizes.Length ? selected.Sizes[index] : null, index < copied)).ToArray();
        }
        var count = selected?.Names.Length ?? 0;
        progress.Text = count == 0 ? string.Empty : host.IsUploadingCopies
            ? batch ? "Preparing private copies…" : $"{copied} of {count} copies received" : $"{count} files";
        progress.IsVisible = !string.IsNullOrEmpty(progress.Text);
    }

    /// <summary>Merges persisted job summaries without replacing a newer individually inspected state.</summary>
    /// <remarks>2026-11-26: Retain the selected SCR38 identity across page reads for FR-BEETS-001#ac-recover.</remarks>
    private void ProjectJob()
    {
        var selected = (jobs.SelectedItem as JobLine)?.JobId;
        var changed = displayedHistory != host.JobHistory;
        if (changed)
        {
            displayedHistory = host.JobHistory;
            foreach (var entry in displayedHistory?.Jobs ?? [])
            {
                var id = entry.Status.JobId;
                jobKinds[id] = entry.Kind;
                if (!observed.TryGetValue(id, out var earlier) || earlier.Revision < entry.Status.Revision)
                    observed[id] = entry.Status;
            }
        }
        if (host.Job is { } current && (!observed.TryGetValue(current.JobId, out var previous) ||
            current.Revision >= previous.Revision && current != previous))
        {
            if (previous is null)
                selected = current.JobId;
            observed[current.JobId] = current;
            changed = true;
        }
        if (changed)
        {
            var lines = observed.Values.Reverse().Select(job => new JobLine(job.JobId, job.Phase, job.Revision,
                JobOperation(jobKinds.GetValueOrDefault(job.JobId)))).ToArray();
            jobs.ItemsSource = lines;
            jobs.SelectedItem = lines.FirstOrDefault(line => line.JobId == selected);
        }
        ProjectJobDetails();
    }

    private void ProjectJobDetails()
    {
        var job = jobs.SelectedItem is JobLine line ? observed.GetValueOrDefault(line.JobId) : null;
        phase.Text = job?.Phase.ToString() ?? string.Empty;
        var detail = job is not null ? job.Phase switch
        {
            LibraryJobPhase.Published => PublishedDetails(job),
            LibraryJobPhase.Skipped => "No catalog records were added.",
            LibraryJobPhase.Failed => job.FailureCode,
            _ => null
        } : host.StagedChange is not null ? "Added to the local batch for review." : host.IsReadingJobHistory ? "Loading job history…" :
            observed.Count == 0 && displayedHistory is not null ? "No library jobs." : string.Empty;
        jobDetails.Text = job is null ? detail : string.IsNullOrEmpty(detail) ? $"Job {job.JobId:D}" : $"Job {job.JobId:D}\n{detail}";
    }

    private static string JobOperation(LibraryJobKind kind) => kind switch
    {
        LibraryJobKind.TrackTags => "Track tags",
        LibraryJobKind.Organize => "Organize files",
        LibraryJobKind.RemoveCatalog => "Remove catalog records",
        LibraryJobKind.RemoveAudio => "Remove tracks and audio",
        LibraryJobKind.Maintenance => "File operation",
        _ => "Guided import"
    };

    /// <summary>Formats the acknowledged revision and authoritative values for the changed fields.</summary>
    /// <remarks>2026-11-26: Confirm SCR38 tag readback for FR-BEETS-001#ac-edit.</remarks>
    /// <remarks>2026-11-27: Distinguish the two completed import choices in SCR38 for FR-BEETS-001#ac-import.</remarks>
    private string PublishedDetails(LibraryJobStatus job)
    {
        var revision = $"Catalog revision {job.CatalogRevision}";
        if (job.Publication is { } import)
        {
            var outcome = import.KeptTags ? "Imported with existing tags." : "Import complete using the selected match.";
            var tracks = import.TrackCount == 1 ? "1 track" : $"{import.TrackCount} tracks";
            return $"{import.AlbumTitle}\n{outcome}\n{tracks} published · {revision}";
        }
        if (!tagJobs.TryGetValue(job.JobId, out var tags))
            return revision;
        if (tags.Snapshot is not { } snapshot)
            return $"Track tags · {revision}";
        var changed = tags.Fields.Select(field => $"{field.Label}: {snapshot.Tags.GetValueOrDefault(field.Key) ?? "Cleared"}");
        var title = snapshot.Tags.GetValueOrDefault("title") ?? "Track";
        var source = snapshot.CatalogRevision == job.CatalogRevision ? title : $"{title} · latest tags at revision {snapshot.CatalogRevision}";
        return $"Track tags · {revision}\n{source} · {string.Join(" · ", changed)}";
    }

    private void ProjectReview()
    {
        var item = host.Job?.Review;
        if (item != displayedReview)
        {
            displayedReview = item;
            displayedMatch = null;
            candidates.ItemsSource = item?.Matches;
            candidates.SelectedIndex = item is { Matches.IsEmpty: false } ? 0 : -1;
        }
        var match = candidates.SelectedItem as ImportMatch;
        candidateDetails.Text = match is null ? "No suggested match." : string.Join(" · ", new[] { match.Title, match.Artist,
            match.Details?.ReleaseDate, match.Details?.Country }.Where(text => !string.IsNullOrWhiteSpace(text)));
        if (match != displayedMatch || match is null)
        {
            displayedMatch = match;
            comparison.ItemsSource = match?.Details?.Tracks.Select(row => new ComparisonLine(row.OriginalTitle, row.ProposedTitle)).ToArray() ??
                item?.SourceNames.Select(name => new ComparisonLine(name, null)).ToArray();
        }
        use.IsEnabled = match is not null && host.ChooseImportMatchCommand.CanExecute(match.MatchId);
    }

    private void ProjectActions()
    {
        browse.IsEnabled = CanPickSources();
        upload.IsEnabled = host.UploadCopiesCommand.CanExecute(null) && !host.IsUploadingCopies;
        cancel.IsEnabled = !host.IsWriting && !host.IsUploadingCopies;
        closeReview.IsEnabled = !host.IsWriting;
        keep.IsEnabled = host.KeepTagsCommand.CanExecute(null);
        skip.IsEnabled = host.SkipImportItemCommand.CanExecute(null);
        inspect.IsEnabled = jobs.SelectedItem is JobLine && !host.IsWriting;
        retry.IsEnabled = jobs.SelectedItem is JobLine line && CanRetry(line);
        moreJobs.CommandParameter = host.JobHistory?.NextAfterJobId;
        moreJobs.IsVisible = host.JobHistory?.NextAfterJobId is not null;
        moreJobs.IsEnabled = !host.IsReadingJobHistory;
    }

    private bool CanRetry(JobLine line) => host.Job is { } job && job.JobId == line.JobId && job.Revision == line.Revision &&
        host.RetryJobCommand.CanExecute(null);

    private bool CanPickSources() => !openingSources && !host.IsWriting && !host.IsUploadingCopies &&
        (host.Library is { CanEdit: true, IsOnline: true } || host.BatchMode is { IsEnabled: true, IsCommitting: false });
    private OverlayState? TopOverlay() => shell.State is { Overlays.IsDefaultOrEmpty: false } current &&
        current.Overlays[^1].OwnerId == host.Scope.OwnerId ? current.Overlays[^1] : null;
    private OverlayState? SourceOverlay() => TopOverlay() is { Intent: OverlayIntent.ImportSources } overlay ? overlay : null;
    private OverlayState? ReviewOverlay() => TopOverlay() is { Intent: OverlayIntent.ReviewImport intent } overlay &&
        host.Job is { Review: { } item } job && intent.JobId == job.JobId && intent.ItemId == item.ItemId ? overlay : null;

    private void ApplyWait(bool blocked)
    {
        if (blocked)
        {
            waitCursor ??= new Cursor(StandardCursorType.Wait);
            SourceDialog.Cursor = ReviewDialog.Cursor = waitCursor;
        }
        else if (waitCursor is { } cursor)
        {
            SourceDialog.ClearValue(InputElement.CursorProperty);
            ReviewDialog.ClearValue(InputElement.CursorProperty);
            cursor.Dispose();
            waitCursor = null;
        }
    }

    private static TextBlock Heading(string title, int size) => new() { Text = title, FontSize = size, FontWeight = FontWeight.SemiBold };
    private static Grid Title(string title, Button close)
    {
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Children = { Heading(title, 24), close } };
        Grid.SetColumn(close, 1);
        return header;
    }

    private static StackPanel Panel(params Control[] controls)
    {
        var panel = new StackPanel().WithSpacing(gap: 10);
        panel.Children.AddRange(controls);
        return panel;
    }

    private static StackPanel Actions(params Button[] controls)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right }.WithSpacing(gap: 8);
        row.Children.AddRange(controls);
        return row;
    }

    private static Button Action(string label, string id, string glyph, Func<Task> run)
    {
        var button = LibraryView.IconButton(label, id, glyph, null);
        button.Click += async (_, _) => await run();
        return button;
    }

    private static DataGrid Table(string id) => Named(new DataGrid { AutoGenerateColumns = false, IsReadOnly = true,
        CanUserResizeColumns = true, CanUserSortColumns = true, MinHeight = 145, MaxHeight = 250 }, id);

    /// <summary>Provides sortable, resizable columns with a suitable minimum width for their content.</summary>
    /// <remarks>2026-11-26: Keep SCR38 job keys readable for FR-BEETS-001#ac-recover.</remarks>
    private static void AddColumn(DataGrid grid, string header, string path, double width, string? sortPath = null, double minWidth = 35) =>
        grid.Columns.Add(new DataGridTextColumn { Header = header, Binding = new Binding(path), SortMemberPath = sortPath ?? path,
            Width = new DataGridLength(width, DataGridLengthUnitType.Star), MinWidth = minWidth });

    private static T Named<T>(T control, string id) where T : Control
    {
        AutomationProperties.SetAutomationId(control, id);
        return control;
    }

    internal sealed record SourceLine(string Name, long? Bytes, bool Copied)
    {
        public string Format => Path.GetExtension(Name).TrimStart('.').ToUpperInvariant();
        public string Size => Bytes is { } bytes ? $"{(bytes / (1024d * 1024)).ToString("0.##", CultureInfo.CurrentCulture)} MB" : string.Empty;
        public string Status => Copied ? "Received" : "Ready";
        public override string ToString() => Name;
    }

    internal sealed record ComparisonLine(string OriginalTitle, string? ProposedTitle)
    {
        public string Status => ProposedTitle is null ? "Unmatched" : "Matched";
        public override string ToString() => OriginalTitle + " → " + ProposedTitle;
    }

    /// <summary>Shows the acknowledged job kind in the sortable list.</summary>
    /// <remarks>2026-11-26: Distinguish tag changes from imports in SCR38 for FR-BEETS-001#ac-edit.</remarks>
    /// <remarks>2026-11-26: Keep job IDs distinguishable in persisted SCR38 history for FR-BEETS-001#ac-recover.</remarks>
    internal sealed record JobLine(Guid JobId, LibraryJobPhase Phase, long Revision, string Operation)
    {
        public string DisplayId
        {
            get
            {
                var id = JobId.ToString("N");
                return $"{id[..8]}…{id[^8..]}";
            }
        }
        public string StatusText => Phase == LibraryJobPhase.ReviewRequired ? "Match review" : Phase.ToString();
    }

    /// <summary>Retains a tag job's track, edited fields and verified readback within the current window.</summary>
    /// <remarks>2026-11-26: Keep displayed tag results scoped to the exact job for FR-BEETS-001#ac-edit.</remarks>
    private sealed record TrackTagJob(Guid TrackId, ImmutableArray<(string Key, string Label)> Fields, TrackTagSnapshot? Snapshot = null,
        bool ReadAttempted = false);
}
