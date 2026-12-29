using System.ComponentModel;
using System.Windows.Input;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using BeetsMan.Desktop.Application.MediaJobs;
using BeetsMan.Desktop.Presentation;
using Microsoft.Extensions.Logging;

namespace BeetsMan.Desktop.Views;

/// <summary>Shows the approved media source, review, processing and recovery views over the Library workspace.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc, ac-convert-extract and ac-runtime-capabilities bind the media storyboard to the Toolkit command owner.</remarks>
internal sealed partial class MediaJobsDialog
{
    private readonly MediaJobViewModel model;
    private readonly Func<MediaImportTarget?> importTarget;
    private readonly Action openSettings;
    private readonly ILogger logger;
    private readonly Func<MediaImportDraft, Task>? openNativeIntake;
    private readonly Func<AudioDiscDevice, AudioDiscLayout, Task<string?>>? playDisc;
    private readonly StackPanel body = new StackPanel().WithSpacing(gap: 12);
    private readonly TextBlock feedback = Text(string.Empty);
    private readonly TextBlock currentProgress = Text(string.Empty);
    private readonly ProgressBar progress = Named(new ProgressBar { Maximum = 1 }, "Media.Progress");
    private readonly Cursor wait = new(StandardCursorType.Wait);
    private Page current;
    private bool playDiscOnly;

    /// <summary>Creates a single modal host shared by the source list and the Settings CD action.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag opens the separate approved native review from exact published media.</remarks>
    internal MediaJobsDialog(MediaJobViewModel model, Func<MediaImportTarget?> importTarget, Action openSettings, ILogger logger,
        Func<MediaImportDraft, Task>? openNativeIntake = null, Func<AudioDiscDevice, AudioDiscLayout, Task<string?>>? playDisc = null)
    {
        this.model = model;
        this.importTarget = importTarget;
        this.openSettings = openSettings;
        this.logger = logger;
        this.openNativeIntake = openNativeIntake;
        this.playDisc = playDisc;
        var close = Action("Close", "Media.Close", () => { Close(); return Task.CompletedTask; });
        var content = new Grid { RowDefinitions = new RowDefinitions("*,Auto,Auto") };
        content.Children.Add(new ScrollViewer { Content = body });
        Grid.SetRow(feedback, 1);
        content.Children.Add(feedback);
        close.HorizontalAlignment = HorizontalAlignment.Right;
        Grid.SetRow(close, 2);
        content.Children.Add(close);
        KeyboardNavigation.SetTabNavigation(content, KeyboardNavigationMode.Cycle);
        Dialog = Named(WorkspaceDialog.Frame(content, 850, centered: true), "Media.Dialog");
        Dialog.IsVisible = false;
        Dialog.AttachedToVisualTree += (_, _) => model.PropertyChanged += ModelChanged;
        Dialog.DetachedFromVisualTree += (_, _) => model.PropertyChanged -= ModelChanged;
        Dialog.KeyDown += (_, args) =>
        {
            if (args.Key != Key.Escape || model.IsInteractionBlocked)
                return;
            Close();
            args.Handled = true;
        };
    }

    /// <summary>Gets the modal surface hosted by the workspace.</summary>
    internal Border Dialog { get; }

    /// <summary>Opens the Add music choices over the current workspace.</summary>
    internal void Open() => Show(Page.Sources);

    /// <summary>Opens CD identification directly from the current Settings page.</summary>
    internal Task OpenDiscAsync() => OpenDiscPickerAsync(false);

    /// <summary>Refreshes the native drive list for playback or intake.</summary>
    /// <remarks>2026-12-29: Keep the playback picker independent of metadata lookup for FR-PLAYQUEUE-001#ac-cd-album-mode.</remarks>
    private async Task OpenDiscPickerAsync(bool play)
    {
        playDiscOnly = play;
        Show(Page.Disc);
        await model.LoadDrivesCommand.ExecuteAsync(null).ConfigureAwait(true);
        if (current == Page.Disc && Dialog.IsVisible)
            Show(Page.Disc);
    }

    private void Close()
    {
        if (!model.IsInteractionBlocked)
            Dialog.IsVisible = false;
    }

    private void Show(Page page)
    {
        current = page;
        Dialog.IsVisible = true;
        body.Children.Clear();
        switch (page)
        {
            case Page.Sources: ShowSources(); break;
            case Page.Audio: ShowFileForm(video: false); break;
            case Page.Video: ShowFileForm(video: true); break;
            case Page.Disc: ShowDisc(); break;
            case Page.DiscEncoding: ShowDiscEncoding(); break;
            case Page.Job: ShowJob(); break;
            case Page.History: ShowHistory(); break;
        }
        UpdateStatus();
    }

    private void ShowSources()
    {
        AddTitle("Add music", "Choose the source to prepare.");
        var discActions = Actions(Action("Rip audio CD", "Media.Source.Disc", OpenDiscAsync));
        if (playDisc is not null)
            discActions.Children.Insert(0, Action("Play audio CD", "Media.Source.PlayDisc", () => OpenDiscPickerAsync(true)));
        body.Children.Add(WorkspaceChrome.Card(Panel(Text("Audio CD", 17), discActions)).WithSpacing(padding: new Thickness(14)));
        body.Children.Add(WorkspaceChrome.Card(Panel(Text("Local audio", 17),
            Action("Convert audio", "Media.Source.Audio", () => OpenFileAsync(video: false)))).WithSpacing(padding: new Thickness(14)));
        body.Children.Add(WorkspaceChrome.Card(Panel(Text("Local video", 17),
            Action("Extract audio", "Media.Source.Video", () => OpenFileAsync(video: true)))).WithSpacing(padding: new Thickness(14)));
        body.Children.Add(Actions(
            Action("Metadata sources", "Media.Source.Metadata", () => { Close(); openSettings(); return Task.CompletedTask; }),
            Action("Media jobs", "Media.Source.History", async () =>
            {
                await model.LoadJobsCommand.ExecuteAsync(null).ConfigureAwait(true);
                Show(Page.History);
            })));
    }

    private async Task OpenFileAsync(bool video)
    {
        await model.InspectSourceCommand.ExecuteAsync(null).ConfigureAwait(true);
        Show(video ? Page.Video : Page.Audio);
        await model.LoadRuntimeCommand.ExecuteAsync(null).ConfigureAwait(true);
        if (Dialog.IsVisible && current == (video ? Page.Video : Page.Audio))
            Show(current);
    }

    private void ShowHistory()
    {
        AddTitle("Media jobs", model.SavedJobs.IsEmpty ? "There are no saved media jobs." : null);
        foreach (var job in model.SavedJobs)
        {
            var name = job.Conversion is { } conversion ? Path.GetFileName(conversion.Source.FullPath) :
                job.Disc?.Tracks.FirstOrDefault()?.Tags.Album ?? "Audio CD";
            body.Children.Add(Action($"{name} · {JobStatus(job)}", $"Media.History.{job.JobId:N}", async () =>
            {
                await model.OpenJobCommand.ExecuteAsync(job).ConfigureAwait(true);
                Show(Page.Job);
            }));
        }
        body.Children.Add(Back(Page.Sources));
    }

    private void ShowJob()
    {
        if (model.Job is not { } job)
            return;
        AddTitle(JobStatus(job), job.Diagnostic is { } code ? FailureText(code) : null);
        if (job.State == MediaJobState.Running || job.State == MediaJobState.Reviewed && model.RunJobCommand.IsRunning)
        {
            body.Children.Add(currentProgress);
            body.Children.Add(progress);
            body.Children.Add(Command("Cancel job", "Media.Job.Cancel", model.CancelJobCommand));
        }
        AddOutputGrid(job);
        var actions = new List<Control>();
        if (job.State is MediaJobState.Reviewed or MediaJobState.Interrupted)
            actions.Add(Command(job.State == MediaJobState.Reviewed ? "Start job" : "Retry job", "Media.Job.Run", model.RunJobCommand));
        if (!job.StagedDiscFiles.IsEmpty || job.PendingPublication is not null && job.Disc is not null)
            actions.Add(Command("Publish verified tracks", "Media.Job.PublishVerified", model.KeepVerifiedTracksCommand));
        if (model.OffersImport || model.PreparedImport is not null)
            actions.Add(Command("Review files for import", "Media.Job.PrepareImport", model.PrepareImportCommand));
        if (model.PreparedImport is { } import)
        {
            body.Children.Add(Text("Verified files for native import", 17));
            foreach (var file in import.Files)
                body.Children.Add(Text(file.Path));
            if (openNativeIntake is not null && import.Target == importTarget())
                actions.Add(Action("Continue to import", "Media.Job.OpenNativeIntake", async () =>
                {
                    Close();
                    await openNativeIntake(import).ConfigureAwait(true);
                }));
        }
        actions.Add(Back(Page.Sources));
        body.Children.Add(Actions([.. actions]));
    }

    /// <summary>Shows published and privately retained tracks with the actual persisted disposition of each file.</summary>
    /// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc uses the shared grid for interrupted and verified outcomes.</remarks>
    private void AddOutputGrid(MediaJob job)
    {
        var published = job.Published.Select(file => new MediaOutputRow(file.Tags.Title ?? string.Empty, file.Path, "Published and verified"));
        var staged = job.StagedDiscFiles.Select(file => new MediaOutputRow(file.Output.Tags.Title ?? string.Empty,
            file.Output.Path, "Verified in staging"));
        var incomplete = job.Disc?.Tracks.FirstOrDefault(track => track.TrackNumber == job.InterruptedDiscTrack);
        var rows = published.Concat(staged).ToList();
        if (incomplete is not null)
            rows.Add(new(incomplete.Tags.Title ?? string.Empty, incomplete.DestinationPath, "Incomplete staging file discarded"));
        if (rows.Count == 0)
            return;

        var grid = Named(new MusicGridControl<MediaOutputRow> { MinHeight = 125, MaxHeight = 265, ItemsSource = rows }, "Media.Job.Outputs");
        grid.AddTextColumn("Track", nameof(MediaOutputRow.Title), row => row.Title, 1, textEms: 8);
        grid.AddTextColumn("File", nameof(MediaOutputRow.File), row => row.File, 2, textEms: 10);
        grid.AddTextColumn("Disposition", nameof(MediaOutputRow.Disposition), row => row.Disposition, 1.2, textEms: 10);
        body.Children.Add(grid);
    }

    private void ModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (!Dialog.IsVisible)
            return;
        if (current == Page.Job && args.PropertyName is nameof(MediaJobViewModel.Job) or nameof(MediaJobViewModel.PreparedImport))
            Show(Page.Job);
        else if (args.PropertyName is nameof(MediaJobViewModel.Progress) or nameof(MediaJobViewModel.Failure) or nameof(MediaJobViewModel.IsInteractionBlocked))
            UpdateStatus();
    }

    private void UpdateStatus()
    {
        Dialog.Cursor = model.IsInteractionBlocked ? wait : null;
        body.IsEnabled = !model.IsInteractionBlocked;
        var failure = model.Failure?.Code ?? model.Failure?.Issues.FirstOrDefault()?.Code;
        feedback.Text = failure is null ? string.Empty : FailureText(failure);
        feedback.IsVisible = failure is not null;
        progress.IsIndeterminate = model.Progress?.Fraction is null;
        progress.Value = model.Progress?.Fraction ?? 0;
        if (model.Progress is { } status)
            currentProgress.Text = status.TrackNumber is { } track ?
                FormattableString.Invariant($"Track {track:00} · {status.VerifiedFiles} verified") : "Processing the selected audio";
        else
            currentProgress.Text = "Preparing the worker";
    }

    private void AddTitle(string title, string? description = null)
    {
        var heading = Named(Text(title, 26), "Media.Heading");
        heading.Focusable = true;
        heading.IsTabStop = false;
        body.Children.Add(heading);
        Dispatcher.UIThread.Post(() =>
        {
            if (Dialog.IsVisible && body.Children.Contains(heading))
                heading.Focus();
        }, DispatcherPriority.Loaded);
        if (description is not null)
            body.Children.Add(Text(description));
    }

    private Button Back(Page target) => Action("Back", "Media.Back", () => { Show(target); return Task.CompletedTask; });

    private Button Action(string label, string id, Func<Task> action)
    {
        var button = Named(new Button { Content = label }, id);
        button.Click += async (_, _) => await RunActionAsync(action).ConfigureAwait(true);
        return button;
    }

    internal async Task RunActionAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception error)
        {
            logger.LogError(error, "A media workspace action failed.");
            feedback.Text = "The action could not be completed. Review the selection and try again.";
            feedback.IsVisible = true;
        }
    }

    private static string JobStatus(MediaJob job) => job.State switch
    {
        MediaJobState.Reviewed => "Review audio output",
        MediaJobState.Running => "Processing audio",
        MediaJobState.Interrupted when job.Disc is not null => "CD output interrupted",
        MediaJobState.Interrupted => "Audio processing interrupted",
        MediaJobState.Published => "Verified audio output",
        _ => "Media job cancelled"
    };

    private static string FailureText(string code) => code switch
    {
        "media-runtime-unavailable" => "FFmpeg and FFprobe are unavailable. Install or restore the media tools and retry.",
        "media-encoder-unavailable" => "The reviewed encoder is unavailable. Restore it and retry the saved job.",
        "media-audio-stream-unavailable" => "The selected audio stream is unavailable. Choose another stream.",
        "media-import-target-required" => "Select a writable native library or turn off Import to library.",
        "media-job-restart-recovery" => "This job was interrupted when Beets Man closed. Retry from its verified checkpoint.",
        "media-protected-publication-unavailable" => "This folder cannot publish verified audio safely. The capture remains in this job. Start a new review to choose a supported folder.",
        "media-output-already-exists" or "media-publication-collision" => "The destination is already occupied. The existing file was preserved.",
        "disc-source-changed" => "The disc in the selected drive changed. Reinsert the reviewed disc or start a new review.",
        _ => code.Replace('-', ' ')
    };

    private static StackPanel Panel(params Control[] items)
    {
        var panel = new StackPanel().WithSpacing(gap: 8);
        panel.Children.AddRange(items);
        return panel;
    }

    private static WrapPanel Actions(params Control[] items)
    {
        var panel = new WrapPanel().WithSpacing(itemGap: 8, lineGap: 8);
        panel.Children.AddRange(items);
        return panel;
    }

    private static Button Command(string title, string id, ICommand command) => Named(new Button { Content = title, Command = command }, id);

    private static TextBlock Text(string value, int size = 14) => new()
    {
        Text = value, FontSize = size, TextWrapping = TextWrapping.Wrap,
        FontWeight = size >= 17 ? FontWeight.SemiBold : FontWeight.Normal
    };

    private static T Named<T>(T control, string id) where T : Control
    {
        AutomationProperties.SetAutomationId(control, id);
        return control;
    }

    private static ComboBox Choose<T>(IEnumerable<T> items, Func<T, string> label, string id) where T : class =>
        Named(new ComboBox { ItemsSource = items, ItemTemplate = new FuncDataTemplate<T>((item, _) =>
            Text(item is null ? string.Empty : label(item))) }, id);

    private enum Page { Sources, Audio, Video, Disc, DiscEncoding, Job, History }

    private sealed record MediaOutputRow(string Title, string File, string Disposition);
}
