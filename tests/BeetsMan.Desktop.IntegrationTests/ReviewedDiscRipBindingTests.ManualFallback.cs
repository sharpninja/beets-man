using System.Collections.Immutable;
using System.ComponentModel;
using System.Globalization;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Adapters.MediaJobs;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MediaJobs;
using BeetsMan.Desktop.Application.MetadataProviders;
using BeetsMan.Desktop.IntegrationTests;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using BeetsMan.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BeetsMan.Desktop.Tests;

public sealed partial class ReviewedDiscRipBindingTests
{
    /// <summary>Opens a bare disc with saved Embedded tags only, then manually reviews, publishes and prepares its verified handoff.</summary>
    /// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-explicit-provider, ac-rip-tagged-disc and TEST-MEDIAWORKFLOW-001#ac-mock-then-bind use portable platform labels without a provider match.</remarks>
    [Theory]
    [InlineData("Linux")]
    [InlineData("Windows")]
    public async Task BareDiscWithEmbeddedPreferenceAllowsManualTagReviewWithoutNetwork(string platform)
    {
        var token = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("beets-bare-disc-");
        try
        {
            var database = Path.Combine(root.FullName, "desktop.db");
            var output = Path.Combine(root.FullName, "publishing");
            var native = root.CreateSubdirectory("native").FullName;
            var listener = OpticalHarness.Listener;
            var disc = new PortableDisc(platform == "Linux" ? "/dev/sr0" : "D:");
            var worker = new ObservedWorker();
            var network = new UnusedDiscNetworkSource();
            var local = new UnusedDiscFileTags();
            var catalog = new MetadataProviderCatalog([network]);
            var request = new RequestContext(Guid.NewGuid(), listener);
            var preference = new GetPreference(MetadataProviderPreferences.Source);
            var tags = ApprovedTags();
            var sourceDigests = disc.SourceDigests;
            EffectivePreference selected;
            using (var store = LiteDbDesktopPlaylistStore.Open(database, allowCreate: true, standalone: true))
            {
                var routes = Compose(store);
                var initial = Success(await routes.QueryAsync(preference, request, token));
                selected = Success(await routes.SendAsync(new SetLocalOverride(preference.Key,
                    new PreferenceValue.Text(MetadataProviderPreferences.EmbeddedTags), initial.Revision), new(request, Guid.NewGuid()), token));
            }

            Assert.Equal(PreferenceSource.LocalOverride, selected.Source);
            Assert.Equal(MetadataProviderPreferences.EmbeddedTags, Assert.IsType<PreferenceValue.Text>(selected.Value).Value);
            (MediaJob Job, MediaImportDraft Intake) published;
            using (var store = LiteDbDesktopPlaylistStore.Open(database, allowCreate: false, standalone: true))
            {
                var routes = Compose(store);
                Assert.Equal(selected, Success(await routes.QueryAsync(preference, request, token)));
                published = await VisitBareDiscAsync(routes, disc, tags, output, platform, VerifyBeforeStartAsync, token);

                async Task VerifyBeforeStartAsync()
                {
                    Assert.Equal(selected, Success(await routes.QueryAsync(preference, request, token)));
                    Assert.Equal(0, network.Calls);
                    Assert.Equal(0, local.Calls);
                    Assert.Equal(0, worker.SessionsOpened);
                    Assert.Empty(worker.Requests);
                    Assert.Empty(disc.Ranges);
                    Assert.Equal(disc.Opened, disc.DisposeCalls);
                    Assert.Equal(sourceDigests, disc.SourceDigests);
                    Assert.Empty(Success(await routes.QueryAsync(new GetMediaJobs(), request, token)));
                    Assert.False(Directory.Exists(output));
                    Assert.Empty(Directory.EnumerateFiles(native));
                }
            }

            await VerifyManualDiscOutputAsync(published, worker, tags, sourceDigests, output);
            using var reopenedStore = LiteDbDesktopPlaylistStore.Open(database, allowCreate: false, standalone: true);
            var reopened = Compose(reopenedStore);
            Assert.Equal(selected, Success(await reopened.QueryAsync(preference, request, token)));
            var persisted = Success(await reopened.QueryAsync(new GetMediaJob(published.Job.JobId), request, token));
            Assert.Equal(published.Job.Revision, persisted.Revision);
            Assert.Null(persisted.Disc!.Metadata);
            Assert.Equal(published.Job.Published, persisted.Published);
            Assert.Equal(new[] { (150, 4), (154, 4) }, disc.Ranges);
            Assert.Equal(disc.Opened, disc.DisposeCalls);
            Assert.Equal(2, worker.SessionsOpened);
            Assert.Equal(worker.SessionsOpened, worker.SessionsDisposed);
            Assert.Equal(sourceDigests, disc.SourceDigests);
            Assert.Equal(0, network.Calls);
            Assert.Equal(0, local.Calls);
            Assert.Empty(Directory.EnumerateFiles(native));

            RequestDispatcher Compose(LiteDbDesktopPlaylistStore store)
            {
                var preferences = new PlaybackPreferenceHandlers(OpticalHarness.ImportTarget.LibraryId, store,
                    canSelectMetadataProvider: catalog.CanSelect);
                var routes = preferences.Register(new RequestDispatcher.Builder());
                var metadata = new MetadataProviderHandlers(listener, preferences, catalog, local);
                metadata.Register(routes);
                new MediaJobCoordinator(disc, worker, store, metadata, root.FullName, NullLogger.Instance, new NativeDiscPublicationFiles()).Register(routes);
                return routes.Build(typeof(GetPreference), typeof(SetLocalOverride), typeof(IdentifyAudioDisc), typeof(GetMediaJobs),
                    typeof(ReviewAudioDiscRip), typeof(RunReviewedMediaJob), typeof(GetMediaJob), typeof(PrepareMediaJobImport));
            }
        }
        finally { await DeleteBareDiscFixtureAsync(root); }
    }

    /// <summary>Removes the private test fixture after any transient Windows file-sharing denial clears.</summary>
    /// <remarks>2026-12-29: Keep TEST-MEDIAWORKFLOW-001#ac-mock-then-bind strict on published effects and bounded on temporary capture teardown.</remarks>
    private static async Task DeleteBareDiscFixtureAsync(DirectoryInfo root)
    {
        const int sharingRetryLimit = 30;
        for (var retries = 0; ; retries++)
        {
            try
            {
                root.Delete(recursive: true);
                return;
            }
            catch (IOException error) when (OperatingSystem.IsWindows() && retries < sharingRetryLimit &&
                (uint)error.HResult is 0x80070020 or 0x80070021)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100)).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Drives manual review, runtime preparation, and the approved rip through the mounted dialog.</summary>
    /// <remarks>2026-12-28: Await the actual runtime command before observing its result for TEST-MEDIAWORKFLOW-001#ac-mock-then-bind.</remarks>
    private static async Task<(MediaJob Job, MediaImportDraft Intake)> VisitBareDiscAsync(IRequestDispatcher routes, PortableDisc disc,
        ReviewedDiscRipAssertions.Tag[] tags, string output, string platform, Func<Task> verifyBeforeStart, CancellationToken token)
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        return await session.Dispatch(async () =>
        {
            var listener = OpticalHarness.Listener;
            var services = new PresentationServices(routes, new AvaloniaUiScheduler());
            var playback = new PlaybackPresentation(Guid.NewGuid());
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var playlist = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback, Guid.NewGuid());
            using var shell = new ShellViewModel(services, Guid.NewGuid());
            using var model = new MediaJobViewModel(services, listener);
            var content = new LibraryView(library, playlist, shell: shell, mediaJobs: model,
                mediaImportTarget: () => OpticalHarness.ImportTarget, mediaLogger: NullLogger.Instance);
            var window = new Window { Content = content, Width = 1280, Height = 900 };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, _) =>
            {
                var screen = new DiscScreen(client, headers, token);
                await screen.ClickAsync("Library.MediaJobs");
                await screen.ClickAsync("Media.Source.Disc");
                await screen.WaitStateAsync("one available CD drive", () => model.Drives.Length == 1,
                    () => $"drives={model.Drives.Length}, {DescribeDiscFailure(model)}");
                Assert.Equal(disc.DeviceId, Assert.Single(model.Drives).DeviceId);
                await screen.ClickAsync("Media.Disc.Lookup");
                await screen.WaitStateAsync("embedded-only CD lookup", () => model.DiscMetadata is not null,
                    () => $"lookup={model.DiscMetadata?.Status}, {DescribeDiscFailure(model)}");
                var unsupported = Assert.IsType<MetadataLookupResult>(model.DiscMetadata);
                Assert.Equal(new MetadataLookupSubject(listener, MetadataConsumer.DiscIdentification, disc.Layout.LayoutDigest), unsupported.Subject);
                Assert.Equal(MetadataCapability.DiscId, unsupported.Required);
                Assert.Equal(MetadataProviderPreferences.EmbeddedTags, unsupported.Provider.Id);
                Assert.Equal(MetadataLookupStatus.Unsupported, unsupported.Status);
                Assert.Empty(unsupported.Candidates);
                Assert.Contains(MetadataRecoveryAction.ManualTags, unsupported.Alternatives);
                Assert.Equal(new[] { 1, 2 }, model.Disc!.Tracks.Select(track => track.Number));
                await screen.AssertDescendantTextAsync("Media.Dialog",
                    ["Embedded tags only cannot identify audio CDs."], absent: "Media.Disc.Release");
                RemoteControlIntegrationTests.CaptureEvidence(window, $"media-cd-bare-{platform}-unsupported.png");

                await screen.ClickAsync("Media.Disc.ManualTags");
                await screen.AssertDescendantTextAsync("Media.Dialog", ["Edit track 01"]);
                AssertBareDiscGrid(window, null, null);
                await EditBareDiscTrackAsync(screen, tags[0]);
                AssertBareDiscGrid(window, tags[0], null);
                await screen.ClickAsync("Media.Disc.ChooseEncoding");
                await screen.AssertDescendantTextAsync("Media.Dialog", ["Edit track 02"]);
                await EditBareDiscTrackAsync(screen, tags[1]);
                AssertBareDiscGrid(window, tags[0], tags[1]);
                RemoteControlIntegrationTests.CaptureEvidence(window, $"media-cd-bare-{platform}-manual-grid.png");

                await screen.ClickAsync("Media.Disc.ChooseEncoding");
                await Assert.IsAssignableFrom<Task>(model.LoadRuntimeCommand.ExecutionTask).WaitAsync(TimeSpan.FromMinutes(1), token);
                await screen.WaitStateAsync("CD encoding runtime", () => model.Runtime is not null,
                    () => $"runtime present={model.Runtime is not null}, {DescribeDiscFailure(model)}");
                var flac = model.Runtime!.Encodings.Select((choice, index) => (choice, index))
                    .Single(option => option.choice.Encoder == OpticalHarness.Encoding.Encoder).index;
                await screen.SetAsync("Media.Disc.Encoding", "SelectedIndex", flac.ToString(CultureInfo.InvariantCulture));
                await screen.SetAsync("Media.Disc.OutputDirectory", "Text", output);
                Assert.Null(model.Job);
                await verifyBeforeStart();
                (bool Visible, bool Enabled)? heldAction = null;
                model.PropertyChanged += ObservePublishedWhileWriting;
                try
                {
                    await screen.ClickAsync("Media.Disc.Start");
                    await screen.WaitStateAsync("Published CD job", () => model.Job?.State == MediaJobState.Published,
                        () => DescribeDiscJob(model));
                }
                finally
                {
                    model.PropertyChanged -= ObservePublishedWhileWriting;
                }
                Assert.True(heldAction.HasValue, "The Published projection must be observed while the write lease is held.");
                var observedDuringWrite = heldAction.GetValueOrDefault();
                ReviewedDiscRipAssertions.VerifyImportActionState(true, false, observedDuringWrite.Visible, observedDuringWrite.Enabled);
                await Assert.IsAssignableFrom<Task>(model.RunJobCommand.ExecutionTask).WaitAsync(TimeSpan.FromMinutes(1), token);
                await screen.AssertDescendantTextAsync("Media.Job.Outputs", [tags[0].Title, tags[1].Title, "Published and verified"]);
                RemoteControlIntegrationTests.CaptureEvidence(window, $"media-cd-bare-{platform}-published.png");

                await screen.WaitStateAsync("Prepare Import enabled", () => model.PrepareImportCommand.CanExecute(null),
                    () => $"can execute={model.PrepareImportCommand.CanExecute(null)}, {DescribeDiscJob(model)}");
                var publishedScreen = await screen.SnapshotAsync("published Prepare Import action");
                var prepare = publishedScreen.Nodes.SingleOrDefault(node => node.AutomationId == "Media.Job.PrepareImport");
                ReviewedDiscRipAssertions.VerifyImportActionState(true, true, prepare?.IsVisible == true, prepare?.IsEnabled == true);
                await screen.ClickAsync("Media.Job.PrepareImport");
                await screen.WaitStateAsync("prepared CD handoff", () => model.PreparedImport is not null,
                    () => $"handoff ready={model.PreparedImport is not null}, {DescribeDiscJob(model)}");
                await Assert.IsAssignableFrom<Task>(model.PrepareImportCommand.ExecutionTask).WaitAsync(TimeSpan.FromMinutes(1), token);
                Assert.Same(unsupported, model.DiscMetadata);
                RemoteControlIntegrationTests.CaptureEvidence(window, $"media-cd-bare-{platform}-handoff.png");

                void ObservePublishedWhileWriting(object? sender, PropertyChangedEventArgs change)
                {
                    if (heldAction.HasValue || !string.Equals(change.PropertyName, nameof(MediaJobViewModel.Job), StringComparison.Ordinal) ||
                        model.Job?.State != MediaJobState.Published || !model.IsWriting)
                        return;
                    // The dialog already handled this same state change before this observation.
                    var heldButton = window.GetVisualDescendants().OfType<Button>().SingleOrDefault(control =>
                        AutomationProperties.GetAutomationId(control) == "Media.Job.PrepareImport");
                    heldAction = (heldButton?.IsEffectivelyVisible == true, heldButton?.IsEffectivelyEnabled == true);
                }
            }, token, allowedProperties: ["Text", "SelectedIndex"], maxSnapshotBytes: 16 * 1024 * 1024);
            return (Assert.IsType<MediaJob>(model.Job), Assert.IsType<MediaImportDraft>(model.PreparedImport));
        }, token);
    }

    private static async Task VerifyManualDiscOutputAsync((MediaJob Job, MediaImportDraft Intake) published, ObservedWorker worker,
        ReviewedDiscRipAssertions.Tag[] tags, string[] sourceDigests, string output)
    {
        var (job, intake) = published;
        Assert.Equal(OpticalHarness.Encoding, job.Encoding);
        var disc = Assert.IsType<ReviewedAudioDiscRip>(job.Disc);
        Assert.Null(disc.Metadata);
        Assert.Equal(tags.Select(ConvertTags), disc.Tracks.Select(track => track.Tags));
        Assert.Empty(job.StagedDiscFiles);
        Assert.Equal(2, job.Published.Length);
        Assert.Equal(2, worker.Requests.Count);
        for (var index = 0; index < tags.Length; index++)
        {
            var effect = job.Published[index];
            Assert.Equal(Path.Combine(output, ReviewedDiscRipAssertions.FileName(tags[index])), effect.Path);
            await VerifyReviewedDiscFileAsync(worker.Real, job, effect, tags[index], sourceDigests[index]);
        }
        Assert.Equal((job.JobId, job.Revision, OpticalHarness.ImportTarget), (intake.JobId, intake.JobRevision, intake.Target));
        Assert.Equal(job.Published, intake.Files);
        Assert.Equal(OpticalHarness.ImportTarget, job.ImportTarget);
    }

    private static async Task EditBareDiscTrackAsync(DiscScreen screen, ReviewedDiscRipAssertions.Tag tags)
    {
        var prefix = FormattableString.Invariant($"Media.Disc.Track{tags.Number:00}");
        await screen.SetAsync($"{prefix}.Title", "Text", tags.Title);
        await screen.SetAsync($"{prefix}.Artist", "Text", tags.Artist);
        await screen.SetAsync($"{prefix}.Album", "Text", tags.Album);
        await screen.SetAsync($"{prefix}.AlbumArtist", "Text", tags.AlbumArtist);
        await screen.ClickAsync("Media.Disc.ApplyTrack");
    }

    private static void AssertBareDiscGrid(Window window, ReviewedDiscRipAssertions.Tag? first, ReviewedDiscRipAssertions.Tag? second)
    {
        var grid = Assert.Single(window.GetVisualDescendants().OfType<DataGrid>(),
            item => AutomationProperties.GetAutomationId(item) == "Media.Disc.Tracks");
        var rows = grid.GetVisualDescendants().OfType<DataGridRow>().Where(row => row.Index >= 0).OrderBy(row => row.Index).ToArray();
        Assert.Collection(rows, row => AssertBareDiscRow(row, "1", first), row => AssertBareDiscRow(row, "2", second));
    }

    private static void AssertBareDiscRow(DataGridRow row, string ordinal, ReviewedDiscRipAssertions.Tag? tags)
    {
        var cells = row.GetVisualDescendants().OfType<DataGridCell>().Take(5)
            .Select(cell => Assert.IsType<TextBlock>(cell.Content).Text ?? string.Empty).ToArray();
        Assert.Equal(new[] { ordinal, tags?.Title ?? "", tags?.Artist ?? "", tags?.Album ?? "", tags?.AlbumArtist ?? "" }, cells);
    }

    private sealed class UnusedDiscNetworkSource : IMetadataNetworkProvider
    {
        public MetadataProviderDescriptor Descriptor { get; } =
            new(MetadataProviderPreferences.MusicBrainz, "MusicBrainz", MetadataCapability.DiscId);
        internal int Calls { get; private set; }

        public Task<Outcome<ImmutableArray<MetadataCandidate>>> FindAsync(MetadataProviderRequest request, CancellationToken token)
        {
            Calls++;
            return Task.FromResult<Outcome<ImmutableArray<MetadataCandidate>>>(new Outcome<ImmutableArray<MetadataCandidate>>.Success([]));
        }
    }

    private sealed class UnusedDiscFileTags : IMetadataEmbeddedReader
    {
        internal int Calls { get; private set; }

        public Task<Outcome<ImmutableArray<MetadataCandidate>>> ReadAsync(MetadataLookupSubject subject, string path, CancellationToken token)
        {
            Calls++;
            return Task.FromResult<Outcome<ImmutableArray<MetadataCandidate>>>(new Outcome<ImmutableArray<MetadataCandidate>>.Success([]));
        }
    }
}
