using System.Collections.Immutable;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Adapters.Configuration;
using BeetsMan.Desktop.Adapters.Host;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Adapters.Playback;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using BeetsMan.Host.Contracts.V1;
using SoundFlow.Components;
using SoundFlow.Structs;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Exercises Tracks selection and native local playback while the desktop is offline.</summary>
/// <remarks>2026-11-27: Bind the existing control and catalog behavior for FR-LIBRARY-001#ac-offline and TEST-LIBRARY-002.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class OfflineLibraryScreenTests
{
    private static readonly Guid Downloaded = Guid.Parse("af130000-0000-0000-0000-000000000001");
    private static readonly Guid Pending = Guid.Parse("af130000-0000-0000-0000-000000000002");

    /// <summary>Rejects each independently incorrect offline control or audio observation.</summary>
    /// <remarks>2026-11-27: Rehearse the real Tracks flow for FR-LIBRARY-001#ac-offline with deliberate negative controls.</remarks>
    [Theory]
    [InlineData(null)]
    [InlineData("live catalog")]
    [InlineData("pending action")]
    [InlineData("downloaded blocked")]
    [InlineData("pending queued")]
    [InlineData("wrong track")]
    [InlineData("stays in Tracks")]
    [InlineData("no audio")]
    public void RecognizesOfflinePlaybackEvidence(string? defect)
    {
        var observation = new OfflineObservation(defect != "live catalog", defect == "pending action",
            defect != "downloaded blocked", defect == "pending queued" ? [Downloaded, Pending] : [Downloaded],
            defect == "wrong track" ? Pending : Downloaded, defect == "stays in Tracks" ? Workspace.Library : Workspace.NowPlaying,
            defect != "no audio");
        if (defect is null)
            AssertOffline(observation);
        else
            Assert.ThrowsAny<XunitException>(() => AssertOffline(observation));
    }

    /// <summary>Rejects stale connection text and unrelated grid changes during a host outage.</summary>
    /// <remarks>2026-11-27: Rehearse the SCR08 connectivity transition for FR-LIBRARY-001#ac-offline and TEST-LIBRARY-002.</remarks>
    [Theory]
    [InlineData(null)]
    [InlineData("never connected")]
    [InlineData("still connected")]
    [InlineData("stuck offline")]
    [InlineData("lost selection")]
    [InlineData("replaced grid items")]
    [InlineData("stale query")]
    public void RecognizesConnectivityEvidence(string? defect)
    {
        var observation = new ConnectivityObservation(
            defect == "never connected" ? "Cached catalog" : "Music library",
            defect == "still connected" ? "Music library" : "Cached catalog",
            defect == "stuck offline" ? "Cached catalog" : "Music library",
            defect == "lost selection" ? [] : [Downloaded, Pending],
            defect != "replaced grid items", defect != "stale query");
        if (defect is null)
            AssertConnectivity(observation);
        else
            Assert.ThrowsAny<XunitException>(() => AssertConnectivity(observation));
    }

    /// <summary>Checks both UI transitions and verifies that a fresh catalog query also sees the disconnected state.</summary>
    /// <remarks>2026-11-27: Require live connectivity readback and preserve the existing grid for FR-LIBRARY-001#ac-offline.</remarks>
    private static void AssertConnectivity(ConnectivityObservation observation)
    {
        Assert.Equal("Music library", observation.InitialCaption);
        Assert.Equal("Cached catalog", observation.DisconnectedCaption);
        Assert.Equal("Music library", observation.ReconnectedCaption);
        Assert.Equal<Guid>([Downloaded, Pending], observation.SelectedAfterReconnect);
        Assert.True(observation.SameRows);
        Assert.True(observation.CachedQuery);
    }

    /// <summary>Rejects missing, unrelated, and hidden controls before the Now Playing title is displayed.</summary>
    /// <remarks>2026-12-28: TEST-LIBRARY-002#ac-offline-now-playing-render distinguishes the rendered title from a playback-state transition.</remarks>
    [Fact]
    public async Task RenderedTitleReadinessRejectsIncompleteVisualStates()
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(() =>
        {
            var content = new StackPanel();
            var window = new Window { Content = content };
            window.Show();
            try
            {
                Assert.False(HasVisibleNowPlayingTitle(window));
                var unrelated = new TextBlock { Text = "Harbor Lights" };
                AutomationProperties.SetAutomationId(unrelated, "Library.Status");
                content.Children.Add(unrelated);
                Assert.False(HasVisibleNowPlayingTitle(window));

                var title = new TextBlock { Text = "Harbor Lights", IsVisible = false };
                AutomationProperties.SetAutomationId(title, "Player.NowPlaying.Title");
                content.Children.Add(title);
                Assert.False(HasVisibleNowPlayingTitle(window));
                title.IsVisible = true;
                Assert.True(HasVisibleNowPlayingTitle(window));
                return true;
            }
            finally
            {
                window.Close();
            }
        }, token);
    }

    /// <summary>Opens the normal registered workspace and exercises an actual catalog transport failure and recovery.</summary>
    /// <remarks>2026-11-27: Verify the real SCR08 and SCR12 controls, cached LiteDB catalog, and SoundFlow output for TEST-LIBRARY-002.</remarks>
    /// <remarks>2026-11-27: Check the single downloaded row and mixed-selection paths independently for FR-LIBRARY-001#ac-offline.</remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "Integration")]
    public async Task RegisteredHostOutagePreservesTheGridAndPlaysOnlyDownloadedAudio(bool mixedSelection)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var folder = Directory.CreateTempSubdirectory("beets-offline-library-");
            try { await ExerciseRegisteredWorkspaceAsync(folder, mixedSelection, token); }
            finally { folder.Delete(recursive: true); }
            return true;
        }, token);
    }

    /// <summary>Preloads a confirmed catalog, disconnects the registered transport, and drives playback from the live view.</summary>
    /// <remarks>2026-11-27: Bind both sets of rehearsed assertions to the desktop composition for FR-LIBRARY-001#ac-offline.</remarks>
    private static async Task ExerciseRegisteredWorkspaceAsync(DirectoryInfo folder, bool mixedSelection, CancellationToken token)
    {
        const string downloadedTitle = "Harbor Lights";
        const string downloadedFile = "harbor.wav";
        var storage = JsonBootstrapFile.ResolveDefaults(folder.FullName, folder.CreateSubdirectory("Music").FullName);
        var library = Guid.NewGuid();
        var instance = Guid.NewGuid();
        await using (var configured = new DesktopStartup(storage, [], library, instance, _ => new PluginWorkerIntegrationTests.TestPlaybackOutput()))
            Assert.IsType<Outcome<DesktopStartupState>.Success>(await configured.StartAsync(token));
        SoundFlowSeekIntegrationTests.WriteWave(Path.Combine(storage.MusicRoot, downloadedFile), frequency: 1000);
        var feed = new CatalogFeedPage(library, instance, 0, 1, 1,
            [new(1, Guid.NewGuid(), Guid.NewGuid(), [Track(Downloaded, downloadedTitle, downloadedFile, 1), Track(Pending, "Night Crossing", "pending.wav", 2)])]);
        using (var replica = LiteDbDesktopPlaylistStore.Open(storage.DatabasePath, allowCreate: false))
            Assert.Equal(1, Assert.IsType<Outcome<ReplicationState>.Success>(await replica.ApplyCatalogPageAsync(feed, token)).Value.Cursor);

        using var engine = SoundFlowDecks.CreateEngine();
        var format = AudioFormat.DvdHq;
        using var mixer = new Mixer(engine, format);
        using var decks = new SoundFlowDecks(engine, mixer, format, static () => { });
        var visualization = new SoundFlowVisualizationCapture(format);
        mixer.AddAnalyzer(visualization);
        var host = new CatalogConnection(library, instance);
        using var http = new HttpClient(host);
        await using var startup = new DesktopStartup(storage, [], library, instance,
            catalog => new LiveAudioControlsIntegrationTests.RenderedDesktopAudio(new(catalog, decks), visualization),
            host: new(new("https://test-host.invalid"), http, host),
            presentationScheduler: new AvaloniaUiScheduler());
        var window = new DesktopWindow(startup, DesktopApp.CreateWorkspace) { Width = 1220, Height = 720 };
        await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (remote, headers, _) =>
        {
            await window.StartupReady.WaitAsync(token);
            Assert.IsType<LibraryView>(window.Content);
            var state = Assert.IsType<DesktopStartupState>(startup.ActiveWorkspace);
            var models = Assert.IsType<DesktopPresentation>(state.Presentation);
            await Click("Library.Tracks");
            await WaitUntil(() => models.Library.Page is { Category: CatalogCategory.Tracks, Rows.Length: 2 } && Caption() == "Music library",
                "The registered feed must first confirm the catalog is online.");
            var initial = Caption();
            var grid = Find<DataGrid>("Library.Details");
            var items = Assert.IsAssignableFrom<IEnumerable<LibraryView.LibraryDetail>>(grid.ItemsSource);
            var downloaded = Assert.Single(items, row => row.Catalog.Id == Downloaded);
            var pending = Assert.Single(items, row => row.Catalog.Id == Pending);
            Assert.Equal(TrackAvailability.Downloaded, downloaded.Catalog.Availability);
            Assert.Equal(TrackAvailability.Pending, pending.Catalog.Availability);
            grid.SelectedItems.Add(downloaded);
            grid.SelectedItems.Add(pending);
            if (mixedSelection)
                RemoteControlIntegrationTests.CaptureEvidence(window, "stb13-online-tracks.png");
            host.SetOnline(false);
            await WaitUntil(() => Caption() == "Cached catalog", "The open Tracks view must reflect the failed registered feed.");
            var disconnected = Caption();
            var displayedPage = Assert.IsType<CatalogPage>(models.Library.Page);
            var cache = Assert.IsType<Outcome<CatalogPage>.Success>(await state.Workspace!.QueryAsync(
                new BrowseCatalog(displayedPage.Category, displayedPage.Filter, displayedPage.Sort), new RequestContext(Guid.NewGuid(), instance), token)).Value;
            var sameRowsWhenOffline = ReferenceEquals(items, grid.ItemsSource) && Selected().SequenceEqual([Downloaded, Pending]);
            if (mixedSelection)
                RemoteControlIntegrationTests.CaptureEvidence(window, "stb13-cached-tracks.png");
            grid.SelectedItems.Clear();
            grid.SelectedItems.Add(pending);
            var pendingCanPlay = (await ReadControl("Library.PlaySelection")).IsEnabled;
            grid.SelectedItems.Add(downloaded);
            host.SetOnline(true);
            await WaitUntil(() => Caption() == "Music library", "The same Tracks view must reflect a recovered feed.");
            AssertConnectivity(new(initial, disconnected, Caption(), Selected(),
                sameRowsWhenOffline && ReferenceEquals(items, grid.ItemsSource),
                cache.IsOffline && cache.Revision == displayedPage.Revision &&
                cache.Rows.Select(row => (row.Id, row.Title, row.Availability))
                    .SequenceEqual(displayedPage.Rows.Select(row => (row.Id, row.Title, row.Availability)))));
            if (mixedSelection)
                RemoteControlIntegrationTests.CaptureEvidence(window, "stb13-reconnected-tracks.png");

            host.SetOnline(false);
            await WaitUntil(() => Caption() == "Cached catalog", "Playback must start while the host is unavailable.");
            if (mixedSelection)
                RemoteControlIntegrationTests.CaptureEvidence(window, "stb13-cached-again.png");
            else
            {
                grid.SelectedItems.Remove(downloaded);
                Assert.Equal<Guid>([Pending], Selected());
                Assert.False((await ReadControl("Library.PlaySelection")).IsEnabled);
                RemoteControlIntegrationTests.CaptureEvidence(window, "stb13-pending-track.png");
                grid.SelectedItems.Clear();
                grid.SelectedItems.Add(downloaded);
                Assert.Equal<Guid>([Downloaded], Selected());
                RemoteControlIntegrationTests.CaptureEvidence(window, "stb13-downloaded-selected.png");
            }
            var downloadedCanPlay = (await ReadControl("Library.PlaySelection")).IsEnabled;
            await Click("Library.PlaySelection");
            await WaitUntil(() => models.Shell.State?.Route.Workspace == Workspace.NowPlaying &&
                models.Player.State?.Status == TransportStatus.Playing, "The accepted local playback action must reach Now Playing.");
            await WaitUntil(() => HasVisibleNowPlayingTitle(window), "Now Playing must render the downloaded track title.");
            Assert.Equal(downloadedTitle, Find<TextBlock>("Player.NowPlaying.Title").Text);
            Assert.True((await ReadControl("Player.NowPlaying.Volume")).IsEnabled);
            RemoteControlIntegrationTests.CaptureEvidence(window, mixedSelection ? "stb13-mixed-now-playing.png" : "stb13-downloaded-now-playing.png");
            var buffer = new float[format.SampleRate * format.Channels / 10];
            mixer.Process(buffer, format.Channels);
            var playing = Assert.IsType<PlaybackState>(models.Player.State);
            AssertOffline(new(Caption() == "Cached catalog", pendingCanPlay, downloadedCanPlay,
                [.. playing.Queue.Entries.Select(entry => entry.TrackId)], playing.ActiveTrackId,
                models.Shell.State!.Route.Workspace, buffer.Any(sample => Math.Abs(sample) > 0.0001f)));

            T Find<T>(string id) where T : Control => Assert.Single(window.GetVisualDescendants().OfType<T>(),
                control => AutomationProperties.GetAutomationId(control) == id);
            string Caption() => Find<TextBlock>("Library.Status").Text ?? string.Empty;
            ImmutableArray<Guid> Selected() =>
                [.. grid.SelectedItems.Cast<LibraryView.LibraryDetail>().Select(row => row.Catalog.Id).Order()];

            async Task<TreeNode> ReadControl(string id)
            {
                window.UpdateLayout();
                var tree = await remote.GetSnapshotAsync(new GetSnapshotRequest(), headers, DateTime.UtcNow.AddSeconds(15), token);
                return Assert.Single(tree.Nodes, item => item.AutomationId == id && item.IsVisible);
            }

            async Task Click(string id)
            {
                var node = await ReadControl(id);
                Assert.True(node.IsEnabled);
                var result = await remote.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, DateTime.UtcNow.AddSeconds(15), token);
                Assert.True(result.Succeeded, result.Message);
            }
        }, token);

        static CatalogFeedChange Track(Guid id, string title, string path, int number) => new(CatalogEntityKind.Track,
            CatalogEntityOperation.Upsert, id, new ReplicaTrack(title, path, null, null, title, null, number, null, null, null,
                TimeSpan.FromSeconds(2).Ticks, false, null, false, null));
    }

    /// <summary>Checks whether layout has exposed the actual Now Playing title.</summary>
    /// <remarks>2026-12-28: TEST-LIBRARY-002#ac-offline-now-playing-render observes the visible control after layout.</remarks>
    private static bool HasVisibleNowPlayingTitle(Window window)
    {
        window.UpdateLayout();
        return window.GetVisualDescendants().OfType<TextBlock>().Any(control =>
            control.IsEffectivelyVisible && AutomationProperties.GetAutomationId(control) == "Player.NowPlaying.Title");
    }

    /// <summary>Waits for the production polling loop without invoking it from the test.</summary>
    /// <remarks>2026-11-27: Observe the actual scheduling and retry behavior for FR-LIBRARY-001#ac-offline.</remarks>
    private static async Task WaitUntil(Func<bool> condition, string failure)
    {
        var timer = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(timer.Elapsed < TimeSpan.FromSeconds(8), failure);
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }
    }

    /// <summary>Switches the catalog transport between a verified cursor and connection failure at the HTTP boundary.</summary>
    /// <remarks>2026-11-27: Exercise the existing signed-host adapter and retry loop for TEST-LIBRARY-002 with a disposable endpoint.</remarks>
    private sealed class CatalogConnection(Guid library, Guid instance) : HttpMessageHandler, IRegisteredHostTokenProvider
    {
        private int online = 1;

        /// <summary>Controls the outcome of the next feed request without changing the application or catalog.</summary>
        /// <remarks>2026-11-27: Isolate the connected and disconnected test phases for TEST-LIBRARY-002.</remarks>
        public void SetOnline(bool value) => Volatile.Write(ref online, value ? 1 : 0);

        /// <inheritdoc />
        public ValueTask<string?> GetTokenAsync(Guid libraryId, Guid originInstanceId, CancellationToken cancellationToken) =>
            ValueTask.FromResult<string?>(libraryId == library && originInstanceId == instance ? "catalog-fixture" : null);

        /// <inheritdoc />
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (Volatile.Read(ref online) == 0)
                throw new HttpRequestException("Catalog host disconnected in the fixture.");
            var uri = request.RequestUri!;
            if (uri.PathAndQuery == "/" + CatalogReplicationRoutes.ChangesPath(library, 1, null, CatalogFeedProtocol.MaximumPageSize))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = request, Content = JsonContent.Create(new CatalogFeedPage(library, instance, 1, 1, 1, []))
                });
            if (uri.AbsolutePath == "/" + CatalogReplicationRoutes.AcknowledgePath(library))
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = request, Content = JsonContent.Create(new CatalogAcknowledgementReceipt(library, instance, 1))
                });
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { RequestMessage = request });
        }
    }

    /// <summary>Checks that the real control excludes pending rows and plays the resolved local file.</summary>
    /// <remarks>2026-11-27: Reuse the acceptance assertions across fixtures and real offline media for FR-LIBRARY-001#ac-offline.</remarks>
    private static void AssertOffline(OfflineObservation observation)
    {
        Assert.True(observation.IsCached);
        Assert.False(observation.PendingCanPlay);
        Assert.True(observation.DownloadedCanPlay);
        Assert.Equal(Downloaded, Assert.Single(observation.Queued));
        Assert.Equal(Downloaded, observation.ActiveTrack);
        Assert.Equal(Workspace.NowPlaying, observation.Destination);
        Assert.True(observation.HasAudio);
    }

    /// <summary>Records the visible control and playback result of a disconnected Tracks selection.</summary>
    /// <remarks>2026-11-27: Retain the actual dispatch and mixer evidence for TEST-LIBRARY-002.</remarks>
    private sealed record OfflineObservation(bool IsCached, bool PendingCanPlay, bool DownloadedCanPlay, ImmutableArray<Guid> Queued,
        Guid? ActiveTrack, Workspace Destination, bool HasAudio);

    /// <summary>Retains the caption, selection and independent query observations from one outage.</summary>
    /// <remarks>2026-11-27: Share the fixture and bound observation shape for TEST-LIBRARY-002.</remarks>
    private sealed record ConnectivityObservation(string InitialCaption, string DisconnectedCaption, string ReconnectedCaption,
        ImmutableArray<Guid> SelectedAfterReconnect, bool SameRows, bool CachedQuery);
}
