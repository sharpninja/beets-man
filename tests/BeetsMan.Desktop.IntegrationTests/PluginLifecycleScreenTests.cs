using System.Diagnostics;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Adapters.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Extensions;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Tests;
using BeetsMan.Desktop.Views;
using LiteDB;
using Xunit;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Drives package intake and the contributed panel through one desktop and worker lifecycle.</summary>
/// <remarks>2026-11-27: Exercise all five STB06 states with production controls, package storage and worker protocol for FR-PLUGINS-001#ac-manage, ac-visualize and TEST-PLUGINS-002.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class PluginLifecycleScreenTests
{
    /// <summary>Requires local trust before enabling, then sends only the note for the selected playback context.</summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task InstallsTrustsAndRunsTheListeningNotesPanel()
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch<bool>(async () =>
        {
            var root = Directory.CreateTempSubdirectory("beets-plugin-ui-");
            try { await VerifyWorkflowAsync(root, token); }
            finally { root.Delete(recursive: true); }
            return true;
        }, token);
    }

    /// <summary>Uses the actual picker callback, trust commands, application shell and process negotiation.</summary>
    /// <remarks>2026-11-27: Supply a deterministic local archive in place of the human file-picker selection, and verify the worker's exact recorded context for TEST-PLUGINS-002.</remarks>
    private static async Task VerifyWorkflowAsync(DirectoryInfo root, CancellationToken token)
    {
        const string song = "Harbor Lights";
        const string artist = "Lena Vale";
        const string note = "Check the mix at 1:42";
        const string packageId = "example.visualizer";
        const string version = "1.0.0";
        const string relativeMedia = "Harbor Lights.mp3";
        var music = root.CreateSubdirectory("music");
        await File.WriteAllBytesAsync(Path.Combine(music.FullName, relativeMedia), [1], token);
        var settings = JsonBootstrapFile.ResolveDefaults(root.FullName, music.FullName);
        var libraryId = Guid.NewGuid();
        var origin = Guid.NewGuid();
        var trackId = Guid.NewGuid();
        var artistId = Guid.NewGuid();
        var archive = PluginWorkerIntegrationTests.CreateArchive(root, "panel");
        await using var desktop = new DesktopStartup(settings, [], libraryId, origin, _ => new PluginWorkerIntegrationTests.TestPlaybackOutput(),
            presentationScheduler: new AvaloniaUiScheduler());
        Success(await desktop.StartAsync(token));
        Success(await desktop.StopAsync(token));
        using (var catalog = new LiteDatabase(settings.DatabasePath))
        {
            catalog.GetCollection<BsonDocument>("catalog_artists").Insert(new BsonDocument
                { ["_id"] = artistId, ["LibraryId"] = libraryId, ["Name"] = artist });
            catalog.GetCollection<BsonDocument>("catalog_tracks").Insert(new BsonDocument
            {
                ["_id"] = trackId, ["LibraryId"] = libraryId, ["RelativePath"] = relativeMedia,
                ["Revision"] = 1L, ["Title"] = song, ["ArtistId"] = artistId
            });
        }

        var ready = Success(await desktop.StartAsync(token));
        var bus = Assert.IsAssignableFrom<IRequestDispatcher>(ready.Workspace);
        var models = Assert.IsType<DesktopPresentation>(ready.Presentation);
        var packages = Assert.IsType<LocalPluginPackages>(ready.PluginPackages);
        var request = new RequestContext(Guid.NewGuid(), origin);
        var playbackId = Assert.IsType<Guid>(ready.PlaybackSessionId);
        var play = Success(await bus.SendAsync(new EnqueueTracks(playbackId, [trackId], EnqueueMode.PlayNow), new(request, Guid.NewGuid()), token));
        await models.Player.ReceiveAsync(play);
        var view = new LibraryView(models.Library, models.PlaylistDraft, shell: models.Shell, player: models.Player,
            settings: models.Settings, extensions: models.Extensions,
            pickPluginPackage: _ => Task.FromResult<Guid?>(packages.SelectPackage(archive)));
        await view.OpenAsync();
        var window = new Window { Content = view, Width = 1120, Height = 690 };
        await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
        {
            T Find<T>(string id) where T : Control => Assert.Single(view.GetVisualDescendants().OfType<T>(),
                control => control.IsEffectivelyVisible && AutomationProperties.GetAutomationId(control) == id);

            async Task Click(string id)
            {
                window.UpdateLayout();
                var tree = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                var target = Assert.Single(tree.Nodes, node => node.AutomationId == id && node.IsVisible && node.IsEnabled);
                var response = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = target.Id }, headers, deadline, token);
                Assert.True(response.Succeeded, response.Message);
            }

            Task Finish(Task? task) => Assert.IsAssignableFrom<Task>(task).WaitAsync(token);
            async Task Capture(string fileName)
            {
                await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
                var seek = Find<Slider>("Player.Seek");
                Assert.True(seek.IsEffectivelyEnabled && seek.Bounds.Width > 0);
                Assert.Equal("Pause", AutomationProperties.GetName(Find<Button>("Player.PlayPause")));
                RemoteControlIntegrationTests.CaptureEvidence(window, fileName);
            }

            string WorkerStatus() => Find<TextBlock>("Plugins.Selected.Worker").Text!;
            var workerRoot = Path.Combine(root.FullName, "plugins", "workers");
            void CheckNoWorker()
            {
                Assert.Equal("Disabled", WorkerStatus());
                Assert.True(!Directory.Exists(workerRoot) || !Directory.EnumerateDirectories(workerRoot).Any());
            }

            await Click("Workspace.Settings");
            await Finish(models.Shell.NavigateCommand.ExecutionTask);
            await Click("Settings.Plugins");
            await Finish(models.Shell.NavigateCommand.ExecutionTask);
            await Finish(models.Extensions.LoadCommand.ExecutionTask);
            await Click("SCR22.C01");
            await Finish(models.Extensions.InstallCommand.ExecutionTask);
            Assert.Equal($"Listening Notes · {version}", Find<TextBlock>("Plugins.Selected.Identity").Text);
            Assert.Equal("Awaiting local trust", Find<TextBlock>("Plugins.Selected.Trust").Text);
            Assert.False(Find<Button>("SCR22.C02").IsEffectivelyEnabled);
            CheckNoWorker();
            await Capture("stb06-01-untrusted-package.png");

            await Click("Plugins.ReviewTrust");
            Assert.Equal($"{packageId} · Version {version}", Find<TextBlock>("Plugins.Trust.Identity").Text);
            Assert.Equal("Compatible · v1", Find<TextBlock>("Plugins.Trust.Protocol").Text);
            Assert.Contains("on this desktop", Find<TextBlock>("Plugins.Trust.Scope").Text, StringComparison.Ordinal);
            await Capture("stb06-02-local-trust-review.png");
            await Click("SCR23.C02");
            Assert.Equal("Awaiting local trust", Find<TextBlock>("Plugins.Selected.Trust").Text);
            Assert.False(Find<Button>("SCR22.C02").IsEffectivelyEnabled);
            CheckNoWorker();

            await Click("Plugins.ReviewTrust");
            await Click("SCR23.C01");
            await Finish(models.Extensions.TrustLocallyCommand.ExecutionTask);
            Assert.Equal("Trusted", Find<TextBlock>("Plugins.Selected.Trust").Text);
            CheckNoWorker();
            await Click("SCR22.C02");
            await Finish(models.Extensions.EnableCommand.ExecutionTask);
            var started = Stopwatch.StartNew();
            while (WorkerStatus() != "Running" && started.Elapsed < TimeSpan.FromSeconds(6))
                await Task.Delay(25, token);
            Assert.Equal("Running", WorkerStatus());
            var worker = Assert.Single(models.Extensions.State!.Plugins);
            Assert.Equal(PluginWorkerStatus.Ready, worker.Worker);
            Assert.NotNull(worker.ActivationId);
            var marker = Path.Combine(Assert.Single(Directory.EnumerateDirectories(workerRoot)), "panel-arguments.json");
            await Capture("stb06-03-worker-running.png");

            await Click("Settings.Back");
            await Finish(models.Shell.NavigateCommand.ExecutionTask);
            await Click("Workspace.NowPlaying");
            await Finish(models.Shell.NavigateCommand.ExecutionTask);
            await Click("Player.NowPlaying.Extensions");
            await Finish(models.Extensions.LoadCommand.ExecutionTask);
            await Click($"Player.Extensions.{packageId}.{version}.listening-notes");
            await Finish(models.Extensions.OpenPanelCommand.ExecutionTask);
            var panel = Assert.IsType<PluginPanelSnapshot>(models.Extensions.Panel);
            Assert.Equal(trackId, panel.Reference.TrackId);
            Assert.Equal(worker.ActivationId, panel.Reference.ActivationId);
            Assert.Equal($"{song} · {artist}", Find<TextBlock>("Player.Extensions.Field.track").Text);
            Assert.False(Find<Button>("SCR26.C01").IsEffectivelyEnabled);
            Assert.False(File.Exists(marker));
            Find<TextBox>("Player.Extensions.Field.note").Text = note;
            await Capture("stb06-04-pinned-panel.png");

            await Click("SCR26.C01");
            await Finish(models.Extensions.SubmitPanelCommand.ExecutionTask);
            Assert.Equal("Listening note saved", Find<TextBlock>("Player.Extensions.Result").Text);
            var input = JsonSerializer.Deserialize<Dictionary<string, string>>(await File.ReadAllTextAsync(marker, token));
            PluginPanelAssertions.VerifyInput(Assert.IsType<Dictionary<string, string>>(input), trackId, note);
            Assert.Equal((play.ActiveQueueEntryId, TransportStatus.Playing), (models.Playback.State!.ActiveQueueEntryId, models.Playback.State.Status));
            await Capture("stb06-05-note-saved.png");
        }, token);
    }

    private static T Success<T>(Outcome<T> result) => Assert.IsType<Outcome<T>.Success>(result).Value;
}
