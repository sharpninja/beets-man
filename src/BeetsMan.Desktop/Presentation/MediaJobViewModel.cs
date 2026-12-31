using System.Collections.Immutable;
using BeetsMan.Desktop.Application.MediaJobs;
using BeetsMan.Desktop.Application.MetadataProviders;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace BeetsMan.Desktop.Presentation;

/// <summary>Projects disc intake, local conversion, and persistent job recovery through application commands.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc, ac-runtime-capabilities, ac-convert-extract and ac-explicit-provider bind approved designer actions through CommunityToolkit.Mvvm.</remarks>
public sealed partial class MediaJobViewModel(PresentationServices services, Guid ownerId)
    : PresentationViewModel(services, ownerId)
{
    private readonly Guid cancellationOwner = Guid.NewGuid();

    [ObservableProperty] private ImmutableArray<AudioDiscDevice> drives = [];
    [ObservableProperty] private AudioDiscDevice? selectedDrive;
    [ObservableProperty] private AudioDiscLayout? disc;
    [ObservableProperty] private MetadataLookupResult? discMetadata;
    [ObservableProperty] private MediaRuntime? runtime;
    [ObservableProperty] private MediaFileFacts? source;
    [ObservableProperty] private ImmutableArray<MediaJob> savedJobs = [];
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(RunJobCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelJobCommand))]
    [NotifyCanExecuteChangedFor(nameof(KeepVerifiedTracksCommand))]
    [NotifyCanExecuteChangedFor(nameof(PrepareImportCommand))]
    private MediaJob? job;
    [ObservableProperty] private MediaJobProgress? progress;
    [ObservableProperty] private MediaImportDraft? preparedImport;

    /// <summary>Gets whether the published job offers a separate native import review.</summary>
    /// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc retains the review action while publication releases its write lease.</remarks>
    internal bool OffersImport => Job is { State: MediaJobState.Published, ImportTarget: not null };

    /// <summary>Reads drives without changing the current disc or job.</summary>
    [RelayCommand]
    private Task LoadDrivesAsync(CancellationToken token) =>
        ReadAsync(new GetAudioDiscDevices(), "media-drives", result => Drives = result, token);

    /// <summary>Opens and identifies the current layout of the selected drive.</summary>
    [RelayCommand]
    private Task OpenDiscAsync(AudioDiscDevice? selected, CancellationToken token)
    {
        SelectedDrive = selected;
        Disc = null;
        DiscMetadata = null;
        DiscardQuery("media-disc");
        DiscardQuery("media-disc-metadata");
        return selected is null ? Task.CompletedTask : ReadAsync(new InspectAudioDisc(selected.DeviceId), "media-disc",
            result => Disc = result, token, _ => SelectedDrive == selected);
    }

    /// <summary>Obtains metadata for the selected exact layout and optional one-time provider.</summary>
    /// <remarks>2026-12-31: Bind the metadata listener to the desktop request origin under FR-MEDIAWORKFLOW-001#ac-explicit-provider and TEST-MEDIAWORKFLOW-001#ac-disc-desktop-metadata-listener.</remarks>
    [RelayCommand]
    private Task IdentifyDiscAsync(string? alternateProviderId, CancellationToken token)
    {
        if (SelectedDrive is not { } drive || Disc is not { } disc)
            return Task.CompletedTask;
        var listener = Services.OriginInstanceId ?? Scope.OwnerId;
        return ReadAsync(new IdentifyAudioDisc(drive.DeviceId, disc.LayoutDigest, listener, alternateProviderId),
            "media-disc-metadata", result => DiscMetadata = result, token, _ => SelectedDrive == drive && Disc == disc);
    }

    /// <summary>Reads the current FFmpeg capability choices.</summary>
    [RelayCommand]
    private Task LoadRuntimeAsync(CancellationToken token)
    {
        Runtime = null;
        return ReadAsync(new GetMediaRuntime(), "media-runtime", result => Runtime = result, token);
    }

    /// <summary>Inspects one chosen local source before it can be reviewed.</summary>
    [RelayCommand]
    private Task InspectSourceAsync(string? path, CancellationToken token)
    {
        Source = null;
        DiscardQuery("media-source");
        return string.IsNullOrWhiteSpace(path) ? Task.CompletedTask : ReadAsync(new InspectMediaSource(path),
            "media-source", result => Source = result, token);
    }

    /// <summary>Prepares an exact local conversion proposal and records the accepted job revision.</summary>
    [RelayCommand]
    private Task ReviewConversionAsync(ReviewMediaConversion? command, CancellationToken token) =>
        command is null ? Task.CompletedTask : WriteAsync(command, SetJob, token, blocksInteraction: true);

    /// <summary>Prepares a disc capture proposal using the exact reviewed metadata and sectors.</summary>
    [RelayCommand]
    private Task ReviewRipAsync(ReviewAudioDiscRip? command, CancellationToken token) =>
        command is null ? Task.CompletedTask : WriteAsync(command, SetJob, token, blocksInteraction: true);

    /// <summary>Lists stored jobs independently of those started during this UI session.</summary>
    [RelayCommand]
    private Task LoadJobsAsync(CancellationToken token) =>
        ReadAsync(new GetMediaJobs(), "media-jobs", result => SavedJobs = result, token);

    /// <summary>Reopens a retained job revision without repeating any effects.</summary>
    [RelayCommand]
    private Task OpenJobAsync(MediaJob? selected, CancellationToken token)
    {
        if (IsWriting)
            return Task.CompletedTask;
        DiscardQuery("media-job");
        DiscardQuery("media-progress");
        Job = selected;
        Progress = null;
        PreparedImport = null;
        return selected is null ? Task.CompletedTask : RefreshJobAsync(selected.JobId, token);
    }

    /// <summary>Runs the current reviewed revision while periodic reads keep progress and cancellation current.</summary>
    [RelayCommand(CanExecute = nameof(CanRunJob))]
    private async Task RunJobAsync(CancellationToken token)
    {
        if (Job is not { } review)
            return;
        var scope = Scope;
        using var watch = CancellationTokenSource.CreateLinkedTokenSource(token);
        var execution = WriteAsync(new RunReviewedMediaJob(review.JobId, review.Revision), ApplyJob, token,
            accepts: candidate => IsCurrentRevision(review.JobId, candidate));
        var observation = ObserveJobAsync(scope, review.JobId, watch.Token);
        try { await execution.ConfigureAwait(false); }
        finally
        {
            await watch.CancelAsync().ConfigureAwait(false);
            await observation.ConfigureAwait(false);
            await PostAsync(scope, () =>
            {
                DiscardQuery("media-progress");
                Progress = null;
            }).ConfigureAwait(false);
        }
    }

    /// <summary>Cancels the observed running revision through a separate command owner.</summary>
    [RelayCommand(CanExecute = nameof(CanCancelJob))]
    private Task CancelJobAsync(CancellationToken token) => Job is { } current
        ? WriteAsync(new CancelMediaJob(current.JobId, current.Revision), ApplyJob, token,
            accepts: candidate => IsCurrentRevision(current.JobId, candidate), writeOwner: cancellationOwner)
        : Task.CompletedTask;

    /// <summary>Explicitly publishes the retained verified subset of an interrupted disc capture.</summary>
    /// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc binds the reviewed Keep verified tracks action.</remarks>
    [RelayCommand(CanExecute = nameof(CanKeepVerifiedTracks))]
    private async Task KeepVerifiedTracksAsync(CancellationToken token)
    {
        if (Job is not { } current)
            return;
        var scope = Scope;
        await WriteAsync(new PublishVerifiedDiscTracks(current.JobId, current.Revision), ApplyJob, token,
            accepts: candidate => IsCurrentRevision(current.JobId, candidate), blocksInteraction: true).ConfigureAwait(false);
        Task? refresh = null;
        await PostAsync(scope, () => refresh = RefreshJobAsync(current.JobId, token)).ConfigureAwait(false);
        if (refresh is not null)
            await refresh.ConfigureAwait(false);
    }

    /// <summary>Opens a separate regular native import review from the published file receipt.</summary>
    [RelayCommand(CanExecute = nameof(CanPrepareImport))]
    private Task PrepareImportAsync(CancellationToken token) => Job is { } current
        ? WriteAsync(new PrepareMediaJobImport(current.JobId, current.Revision), result => PreparedImport = result, token,
            accepts: result => Job?.JobId == current.JobId && Job?.Revision == result.JobRevision, blocksInteraction: true)
        : Task.CompletedTask;

    /// <inheritdoc />
    protected override void OnWriteAvailabilityChanged()
    {
        RunJobCommand.NotifyCanExecuteChanged();
        CancelJobCommand.NotifyCanExecuteChanged();
        KeepVerifiedTracksCommand.NotifyCanExecuteChanged();
        PrepareImportCommand.NotifyCanExecuteChanged();
    }

    private bool CanRunJob() => CanWrite && Job?.State is MediaJobState.Reviewed or MediaJobState.Interrupted;
    private bool CanCancelJob() => IsActive && Job?.State == MediaJobState.Running && !Services.HasWrite(cancellationOwner);
    private bool CanKeepVerifiedTracks() => CanWrite && Job is { Disc: not null, State: MediaJobState.Interrupted or MediaJobState.Cancelled } current &&
        (!current.StagedDiscFiles.IsEmpty || current.PendingPublication is not null);
    private bool CanPrepareImport() => CanWrite && OffersImport;

    private void SetJob(MediaJob result)
    {
        DiscardQuery("media-job");
        DiscardQuery("media-progress");
        Job = result;
        Progress = null;
        PreparedImport = null;
    }

    private void ApplyJob(MediaJob result)
    {
        if (IsCurrentRevision(result.JobId, result))
            Job = result;
    }

    private bool IsCurrentRevision(Guid expectedId, MediaJob candidate) =>
        Job is { } current && candidate.JobId == expectedId && current.JobId == expectedId && candidate.Revision >= current.Revision;

    private Task RefreshJobAsync(Guid jobId, CancellationToken token) =>
        ReadAsync(new GetMediaJob(jobId), "media-job", ApplyJob, token, candidate => IsCurrentRevision(jobId, candidate),
            preserveFailure: true);

    private async Task ObserveJobAsync(PresentationScope scope, Guid id, CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(500));
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                Task? read = null;
                await PostAsync(scope, () => read = Task.WhenAll(RefreshJobAsync(id, token),
                    ReadAsync(new GetMediaJobProgress(id), "media-progress", result => Progress = result, token,
                        result => Job?.JobId == id && (result is null || result.JobId == id), preserveFailure: true))).ConfigureAwait(false);
                if (read is null)
                    return;
                await read.ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }
}
