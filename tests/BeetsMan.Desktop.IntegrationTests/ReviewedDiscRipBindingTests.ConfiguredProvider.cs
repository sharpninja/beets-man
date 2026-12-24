using System.Collections.Immutable;
using Avalonia.Controls;
using Avalonia.Headless;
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
    /// <summary>Shows and reviews the configured provider's release after reopening the desktop profile.</summary>
    /// <remarks>2026-12-24: FR-MEDIAWORKFLOW-001#ac-explicit-provider and TEST-MEDIAWORKFLOW-001 preserve provider attribution, layout scope and each compilation artist before any rip starts.</remarks>
    [Fact]
    public async Task ConfiguredDiscProviderSurvivesReopenAndAttributesTheMountedPreview()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("beets-configured-disc-");
        try
        {
            var database = Path.Combine(root.FullName, "desktop.db");
            var disc = new PortableDisc("/dev/sr0");
            var worker = new ObservedWorker();
            var tags = ApprovedTags();
            var configured = new ConfiguredDiscProvider(tags);
            var fallback = new UnusedDiscNetworkSource();
            var embedded = new UnusedDiscFileTags();
            var providers = new MetadataProviderCatalog([fallback, configured]);
            var listener = OpticalHarness.Listener;
            var request = new RequestContext(Guid.NewGuid(), listener);
            var key = new GetPreference(MetadataProviderPreferences.Source);

            EffectivePreference saved;
            using (var store = LiteDbDesktopPlaylistStore.Open(database, allowCreate: true, standalone: true))
            {
                var routes = Compose(store);
                var current = Success(await routes.QueryAsync(key, request, token));
                Assert.Equal(MetadataProviderPreferences.MusicBrainz, Assert.IsType<PreferenceValue.Text>(current.Value).Value);
                var update = new SetLocalOverride(key.Key, new PreferenceValue.Text(configured.Descriptor.Id), current.Revision);
                saved = Success(await routes.SendAsync(update, new(request, Guid.NewGuid()), token));
            }

            using var reopened = LiteDbDesktopPlaylistStore.Open(database, allowCreate: false, standalone: true);
            var bound = Compose(reopened);
            Assert.Equal(saved, Success(await bound.QueryAsync(key, request, token)));
            await VerifyConfiguredDiscPreviewAsync(bound, disc, configured.Descriptor, tags, token);
            Assert.Equal(saved, Success(await bound.QueryAsync(key, request, token)));
            var observed = Assert.Single(configured.Requests);
            Assert.Equal(new MetadataLookupSubject(listener, MetadataConsumer.DiscIdentification, disc.Layout.LayoutDigest), observed.Subject);
            Assert.Equal(configured.Descriptor.Id, observed.ProviderId);
            Assert.Equal(MetadataCapability.DiscId, observed.Required);
            Assert.Equal("XE5kLqf_bEqP_T6w0Va98iZ..go-", observed.DiscId);
            Assert.Equal(0, fallback.Calls);
            Assert.Equal(0, embedded.Calls);
            Assert.Empty(disc.Ranges);
            Assert.Empty(worker.Requests);
            Assert.Empty(Success(await bound.QueryAsync(new GetMediaJobs(), request, token)));

            RequestDispatcher Compose(LiteDbDesktopPlaylistStore store)
            {
                var preferences = new PlaybackPreferenceHandlers(OpticalHarness.ImportTarget.LibraryId, store,
                    canSelectMetadataProvider: providers.CanSelect);
                var routes = preferences.Register(new RequestDispatcher.Builder());
                var metadata = new MetadataProviderHandlers(listener, preferences, providers, embedded);
                metadata.Register(routes);
                new MediaJobCoordinator(disc, worker, store, metadata, root.FullName, NullLogger.Instance, new NativeDiscPublicationFiles()).Register(routes);
                return routes.Build(typeof(GetPreference), typeof(SetLocalOverride), typeof(IdentifyAudioDisc), typeof(GetMediaJobs));
            }
        }
        finally { root.Delete(recursive: true); }
    }

    /// <summary>Uses the mounted Library actions to look up and preview the provider's proposed tracks.</summary>
    /// <remarks>2026-12-24: TEST-MEDIAWORKFLOW-001 checks the visible provider, selected release and review grid before publication.</remarks>
    private static Task VerifyConfiguredDiscPreviewAsync(IRequestDispatcher routes, PortableDisc disc,
        MetadataProviderDescriptor provider, ReviewedDiscRipAssertions.Tag[] tags, CancellationToken token)
    {
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        return session.Dispatch(async () =>
        {
            var services = new PresentationServices(routes, new AvaloniaUiScheduler());
            var playback = new PlaybackPresentation(Guid.NewGuid());
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var playlist = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback, Guid.NewGuid());
            using var shell = new ShellViewModel(services, Guid.NewGuid());
            using var model = new MediaJobViewModel(services, OpticalHarness.Listener);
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
                await screen.WaitStateAsync("configured release candidate", () => model.DiscMetadata?.Candidates.Length == 1,
                    () => $"lookup={model.DiscMetadata?.Status}, {DescribeDiscFailure(model)}");
                var result = Assert.IsType<MetadataLookupResult>(model.DiscMetadata);
                Assert.Equal(provider, result.Provider);
                Assert.Equal(MetadataLookupStatus.MatchForReview, result.Status);
                await screen.AssertDescendantTextAsync("Media.Dialog", [$"Suggested releases · {provider.Label}"]);
                await screen.ClickAsync("Media.Disc.ReviewRelease");
                await screen.AssertDescendantTextAsync("Media.Disc.Release", [$"{tags[0].Album} · {tags[0].AlbumArtist}"]);
                await screen.AssertDescendantTextAsync("Media.Disc.Tracks", [tags[0].Title, tags[1].Title, tags[1].Artist]);
                AssertBareDiscGrid(window, tags[0], tags[1]);
                RemoteControlIntegrationTests.CaptureEvidence(window, "pr06-configured-disc-provider-review.png");
            }, token);
            return true;
        }, token);
    }

    /// <summary>Records only the configured DiscId lookup and supplies the independent compilation candidate.</summary>
    /// <remarks>2026-12-24: TEST-MEDIAWORKFLOW-001 injects a source with DiscId capability and observable requests.</remarks>
    private sealed class ConfiguredDiscProvider(ReviewedDiscRipAssertions.Tag[] tags) : IMetadataNetworkProvider
    {
        public MetadataProviderDescriptor Descriptor { get; } =
            new("configured-disc", "Configured disc-only provider", MetadataCapability.DiscId);

        internal List<MetadataProviderRequest> Requests { get; } = [];

        public Task<Outcome<ImmutableArray<MetadataCandidate>>> FindAsync(MetadataProviderRequest request, CancellationToken token)
        {
            Requests.Add(request);
            var candidate = new MetadataCandidate("configured-compilation", tags[0].Album, Album: tags[0].Album,
                AlbumArtist: tags[0].AlbumArtist, Tracks: [.. tags.Select(tag => new MetadataTrackCandidate(tag.Number, tag.Title, tag.Artist))],
                MediumPosition: 1);
            return Task.FromResult<Outcome<ImmutableArray<MetadataCandidate>>>(new Outcome<ImmutableArray<MetadataCandidate>>.Success([candidate]));
        }
    }
}
