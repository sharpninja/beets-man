using System.Collections.Immutable;
using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Adapters.Configuration;
using BeetsMan.Desktop.Adapters.Host;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using BeetsMan.Host.Adapters.Persistence;
using BeetsMan.Host.Adapters.Syncthing;
using BeetsMan.Host.Api;
using BeetsMan.Host.Application;
using BeetsMan.Host.Bootstrap;
using BeetsMan.Host.Tests;
using LiteDB;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;
using Xunit.Sdk;
using ImportIntakeRoutes = BeetsMan.Host.Contracts.V1.ImportIntakeRoutes;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Exercises desktop guided import through the authenticated host and its native beets worker.</summary>
/// <remarks>2026-11-27: Connect the visible Keep tags and Skip results in STB08 to TEST-BEETS-002 and FR-BEETS-001#ac-import.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class NativeGuidedImportScreenTests
{
    private const string Album = "Northern Lines";
    private const string CachedTrack = "Harbor Demo";
    private static readonly string[] Titles = ["Harbor Lights", "Night Crossing", "Ridge Line"];

    /// <summary>Rejects a premature job, a blocked Search, or a different reviewed identity.</summary>
    /// <remarks>2026-11-27: Rehearse the STB02 copy, navigation and accepted-job observations for FR-DISPATCH-001#ac-responsive and FR-BEETS-001#ac-import.</remarks>
    [Theory]
    [InlineData(null)]
    [InlineData("wrong progress")]
    [InlineData("premature row")]
    [InlineData("premature host job")]
    [InlineData("blocked search")]
    [InlineData("search finished after upload")]
    [InlineData("unavailable review")]
    [InlineData("wrong job")]
    public void DistinguishesCopyProgressFromAnAcceptedJob(string? defect)
    {
        var admitted = Guid.Parse("67000000-0000-0000-0000-000000000027");
        var observation = new BackgroundImportObservation(defect == "wrong progress" ? "1 of 3 copies received" : "2 of 3 copies received",
            defect == "premature row" ? 1 : 0, defect == "premature host job" ? 1 : 0,
            defect == "blocked search" ? [] : [CachedTrack], defect != "search finished after upload", defect != "unavailable review",
            admitted, defect == "wrong job" ? Guid.Empty : admitted);
        if (defect is null)
            AssertBackgroundImport(observation);
        else
            Assert.ThrowsAny<XunitException>(() => AssertBackgroundImport(observation));
    }

    /// <summary>Checks the actual split between active copying and the job returned by the verified host.</summary>
    /// <remarks>2026-11-27: Apply the same pre-admission and review assertions across fixtures and the native workspace for TEST-DISPATCH-002.</remarks>
    private static void AssertBackgroundImport(BackgroundImportObservation observation)
    {
        Assert.Equal("2 of 3 copies received", observation.Progress);
        Assert.Equal(0, observation.JobsInGridBeforeAcceptance);
        Assert.Equal(0, observation.HostJobsBeforeAcceptance);
        Assert.Equal<string>([CachedTrack], observation.CacheResults);
        Assert.True(observation.SearchRespondedWhileCopyHeld);
        Assert.True(observation.ReviewAvailable);
        Assert.NotEqual(Guid.Empty, observation.AdmittedJob);
        Assert.Equal(observation.AdmittedJob, observation.ReviewedJob);
    }

    /// <summary>Records the independent Jobs, Search, and host observations for the background import.</summary>
    /// <remarks>2026-11-27: Bind UI and host identities for TEST-DISPATCH-002 and TEST-BEETS-002.</remarks>
    private sealed record BackgroundImportObservation(string? Progress, int JobsInGridBeforeAcceptance, int HostJobsBeforeAcceptance,
        string[] CacheResults, bool SearchRespondedWhileCopyHeld, bool ReviewAvailable, Guid AdmittedJob, Guid ReviewedJob);

    /// <summary>Proves each terminal-state assertion rejects a different incorrect file or catalog observation.</summary>
    /// <remarks>2026-11-27: Rehearse actual title, source preservation, and skip outcomes under FR-BEETS-001#ac-import.</remarks>
    [Theory]
    [InlineData(true, null)]
    [InlineData(false, null)]
    [InlineData(true, "wrong album")]
    [InlineData(true, "missing audio")]
    [InlineData(true, "changed source")]
    [InlineData(false, "unexpected track")]
    public void DistinguishesTheNativeOutcomes(bool keep, string? defect)
    {
        var detail = keep ? "Northern Lines\nImported with existing tags.\n3 tracks published · Catalog revision 1" :
            "No catalog records were added.";
        var observed = new ImportObservation(
            defect == "wrong album" ? detail.Replace(Album, "Another album", StringComparison.Ordinal) : detail,
            defect == "unexpected track" ? [Titles[0]] : keep ? [.. Titles] : [],
            keep ? defect == "missing audio" ? 2 : 3 : 0, defect != "changed source", defect != "missing audio");
        if (defect is null)
            AssertImport(keep, observed);
        else
            Assert.ThrowsAny<XunitException>(() => AssertImport(keep, observed));
    }

    /// <summary>Compares the visible outcome and exact catalog and media results to the independent fixture.</summary>
    /// <remarks>2026-11-27: Keep source and published media checks in the STB08 contract for FR-BEETS-001#ac-import.</remarks>
    private static void AssertImport(bool keep, ImportObservation observed)
    {
        Assert.Equal(keep ? "Northern Lines\nImported with existing tags.\n3 tracks published · Catalog revision 1" :
            "No catalog records were added.", observed.Detail);
        Assert.Equal(keep ? Titles : [], observed.Tracks);
        Assert.Equal(keep ? 3 : 0, observed.PublishedFiles);
        Assert.True(observed.SourcesUnchanged);
        Assert.True(observed.PublishedBytesMatch);
    }

    /// <summary>Records visible text and catalog and media readback for FR-BEETS-001#ac-import.</summary>
    /// <remarks>2026-11-27: Reuse the same observations after binding to the native worker.</remarks>
    private sealed record ImportObservation(string Detail, ImmutableArray<string> Tracks, int PublishedFiles, bool SourcesUnchanged,
        bool PublishedBytesMatch);

    /// <summary>Verifies both native outcomes from the actual desktop file-copy and review controls.</summary>
    /// <remarks>2026-11-27: Connect real Avalonia, HTTPS, beets, and LiteDB for the approved STB08 Keep tags and Skip paths.</remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "Integration")]
    [Trait("Platform", "Linux")]
    public async Task TheReviewedChoiceMatchesNativePublication(bool keep)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var root = Directory.CreateTempSubdirectory("beets-native-import-ui-");
            try { await ExerciseAsync(root, keep, token); }
            finally { root.Delete(recursive: true); }
            return true;
        }, token);
    }

    /// <summary>Runs one connected import using disposable catalogs and known FLAC source tags.</summary>
    /// <remarks>2026-11-27: Use the production startup and host endpoints, with only the source picker supplied by the test for FR-BEETS-001#ac-import.</remarks>
    /// <remarks>2026-11-27: Seed a disposable cached track and hold the last copy without invoking a host import job early for FR-DISPATCH-001#ac-responsive.</remarks>
    private static async Task ExerciseAsync(DirectoryInfo root, bool keep, CancellationToken token)
    {
        var beet = Environment.GetEnvironmentVariable("BEETSMAN_TEST_BEETS") ?? "/usr/bin/beet";
        var ffmpeg = Environment.GetEnvironmentVariable("BEETSMAN_TEST_FFMPEG") ?? "/usr/bin/ffmpeg";
        Assert.True(File.Exists(beet) && File.Exists(ffmpeg), "The native beets and FFmpeg fixture tools must be installed.");
        var source = root.CreateSubdirectory("sources");
        var music = root.CreateSubdirectory("music").FullName;
        var toolsProfile = root.CreateSubdirectory("tool-profile").FullName;
        var nativeDatabase = Path.Combine(root.FullName, "native.db");
        var hostDatabase = Path.Combine(root.FullName, "host.db");
        var nativeConfig = Path.Combine(root.FullName, "beets.yaml");
        await File.WriteAllTextAsync(nativeConfig, JsonSerializer.Serialize(new { library = nativeDatabase, directory = music, plugins = Array.Empty<string>() }), token);
        await RunToolAsync(beet, ["-c", nativeConfig, "list"], toolsProfile, token);

        ImmutableArray<string> paths = [.. Titles.Select((title, index) => Path.Combine(source.FullName, $"{index + 1:D2} {title}.flac"))];
        for (var index = 0; index < paths.Length; index++)
            await RunToolAsync(ffmpeg, ["-v", "error", "-f", "lavfi", "-i", $"sine=frequency={440 + index * 80}:duration=0.4",
                "-metadata", $"title={Titles[index]}", "-metadata", $"album={Album}", "-metadata", "artist=Lena Vale",
                "-metadata", "album_artist=Lena Vale", "-metadata", $"track={index + 1}", "-c:a", "flac", paths[index]], toolsProfile, token);
        var original = await ReadDigestsAsync(paths, token);

        var library = Guid.NewGuid();
        var instance = Guid.NewGuid();
        using (LiteDbHostPlaylistStore.Open(hostDatabase, true)) { }
        using (var database = new LiteDatabase(hostDatabase))
            database.GetCollection<BsonDocument>("registered_instances").Insert(new BsonDocument
                { ["_id"] = instance, ["LibraryId"] = library, ["Role"] = "Desktop", ["Status"] = "Active" });
        using var certificate = LoopbackHttpsFixture.CreateCertificate();
        var credentials = new Credentials(library, instance);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(listener => listener.Listen(IPAddress.Loopback, 0, endpoint => endpoint.UseHttps(certificate)));
        var options = new LibraryHostOptions(library, hostDatabase, music, Path.Combine(root.FullName, "stage"),
            Path.Combine(root.FullName, "work"), [], Beets: new(beet, nativeDatabase, ConfigurationPath: nativeConfig));
        string detail;
        await using (var host = LibraryHostStartup.Build(builder, options, credentials, credentials, credentials))
        {
            await host.StartAsync(token);
            var storage = JsonBootstrapFile.ResolveDefaults(root.CreateSubdirectory("desktop").FullName, music);
            if (keep)
            {
                await using (var setup = new DesktopStartup(storage, [], library, instance, _ => new PluginWorkerIntegrationTests.TestPlaybackOutput()))
                    Assert.IsType<Outcome<DesktopStartupState>.Success>(await setup.StartAsync(token));
                using var cache = new LiteDatabase(storage.DatabasePath);
                cache.GetCollection<BsonDocument>("catalog_tracks").Insert(new BsonDocument
                    { ["_id"] = Guid.NewGuid(), ["LibraryId"] = library, ["Title"] = CachedTrack });
            }
            var copying = new FinalCopyGate(library, hold: keep, LoopbackHttpsFixture.CreateClientHandler(certificate));
            using var http = new HttpClient(copying);
            var binding = new DesktopHostBinding(new(host.Urls.Single()), http, credentials, new FixedPicker(paths));
            await using var desktop = new DesktopStartup(storage, [], library, instance,
                _ => new PluginWorkerIntegrationTests.TestPlaybackOutput(), host: binding, presentationScheduler: new AvaloniaUiScheduler());
            var state = Assert.IsType<Outcome<DesktopStartupState>.Success>(await desktop.StartAsync(token)).Value;
            detail = await DriveAsync(state, paths, keep, copying, library, instance, token);
            Assert.IsType<Outcome<PlaybackState?>.Success>(await desktop.StopAsync(token));
            await host.StopAsync(token);
        }
        using var persisted = new LiteDatabase(hostDatabase);
        var tracks = persisted.GetCollection<BsonDocument>("catalog_tracks").FindAll()
            .OrderBy(row => row["TrackNumber"].AsInt32).Select(row => row["Title"].AsString).ToImmutableArray();
        var published = Directory.GetFiles(music, "*.flac", SearchOption.AllDirectories);
        var publishedDigests = await ReadDigestsAsync(published, token);
        var after = await ReadDigestsAsync(paths, token);
        AssertImport(keep, new(detail, tracks, published.Length, original.SequenceEqual(after),
            keep ? original.Order(StringComparer.Ordinal).SequenceEqual(publishedDigests.Order(StringComparer.Ordinal)) : published.Length == 0));
    }

    /// <summary>Opens and drives the approved review and terminal state through action-only RemoteControl.</summary>
    /// <remarks>2026-11-27: Exercise upload and the actual job follow-up without system input for FR-BEETS-001#ac-import.</remarks>
    /// <remarks>2026-11-27: Verify that the SCR38 roster has no new host job while the STB02 upload is still incomplete.</remarks>
    private static async Task<string> DriveAsync(DesktopStartupState state, ImmutableArray<string> sources, bool keep, FinalCopyGate copying,
        Guid library, Guid instance, CancellationToken token)
    {
        var models = Assert.IsType<DesktopPresentation>(state.Presentation);
        var view = new LibraryView(models.Library, models.PlaylistDraft, shell: models.Shell, player: models.Player, queue: models.Queue,
            hasHost: true, importHost: models.HostLibrary, hostName: "fixture-host");
        var window = new Window { Content = view, Width = 1120, Height = 690 };
        string? detail = null;
        await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, _) =>
        {
            T Find<T>(string id) where T : Control => Assert.Single(view.GetVisualDescendants().OfType<T>(),
                candidate => AutomationProperties.GetAutomationId(candidate) == id);
            async Task WaitAsync(Func<bool> ready, string state)
            {
                var wait = Stopwatch.StartNew();
                while (!ready())
                {
                    Assert.True(wait.Elapsed < TimeSpan.FromSeconds(18),
                        $"Expected {state}. Library: {models.HostLibrary.Library}. Job: {models.HostLibrary.Job?.Phase}, {models.HostLibrary.Job?.FailureCode}. Error: {models.HostLibrary.Failure?.Code}.");
                    await Task.Delay(40, token);
                    window.UpdateLayout();
                }
            }
            async Task ClickAsync(string id)
            {
                await WaitAsync(() =>
                {
                    var button = Find<Button>(id);
                    return button.IsEffectivelyVisible && button.IsEffectivelyEnabled;
                }, id);
                var tree = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, DateTime.UtcNow.AddSeconds(8), token);
                var node = Assert.Single(tree.Nodes, item => item.AutomationId == id && item.IsVisible && item.IsEnabled);
                var result = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, DateTime.UtcNow.AddSeconds(8), token);
                Assert.True(result.Succeeded, result.Message);
            }
            await ClickAsync("Library.Import");
            await ClickAsync("Import.BrowseFiles");
            await WaitAsync(() => models.HostLibrary.SourceSelection?.Names.Length == sources.Length, "all source files selected");
            Assert.Equal(sources.Select(path => Path.GetFileName(path)), models.HostLibrary.SourceSelection!.Names);
            await ClickAsync("SCR36.C01");
            if (keep)
            {
                await copying.RequestArrived.WaitAsync(TimeSpan.FromSeconds(12), token);
                string? progress = null;
                var gridCount = -1;
                var hostCount = -1;
                string[] cacheResults = [];
                var copiedInBackground = false;
                try
                {
                    await ClickAsync("Import.Source.Close");
                    await ClickAsync("Library.OpenJobs");
                    await WaitAsync(() => models.HostLibrary.JobHistory is not null && Find<TextBlock>("Library.Jobs.Feedback").IsEffectivelyVisible,
                        "copy feedback and host job history");
                    progress = Find<TextBlock>("Library.Jobs.Feedback").Text;
                    gridCount = Find<DataGrid>("Library.Jobs.List").ItemsSource!.Cast<object>().Count();
                    hostCount = (await ReadHostJobsAsync()).Jobs.Length;
                    RemoteControlIntegrationTests.CaptureEvidence(window, "stb02-native-copy-pending.png");
                    await ClickAsync("Library.Search");
                    await WaitAsync(() => Find<TextBox>("Library.SearchText").IsEffectivelyVisible, "search input");
                    Find<TextBox>("Library.SearchText").Text = "harbor";
                    await ClickAsync("Library.SubmitSearch");
                    await WaitAsync(() => models.Library.Page is { Category: CatalogCategory.Search, Filter.Text: "harbor" }, "a completed catalog search");
                    var results = Find<DataGrid>("Library.Details");
                    Assert.True(results.IsEffectivelyVisible);
                    cacheResults = [.. results.ItemsSource!.Cast<LibraryView.LibraryDetail>().Select(row => row.Title)];
                    copiedInBackground = !copying.IsReleased && models.HostLibrary.IsUploadingCopies;
                    RemoteControlIntegrationTests.CaptureEvidence(window, "stb02-native-search-during-copy.png");
                    await ClickAsync("Library.OpenJobs");
                    await WaitAsync(() => Find<TextBlock>("Library.Jobs.Feedback").IsEffectivelyVisible, "the same copy status on return");
                    Assert.Equal(progress, Find<TextBlock>("Library.Jobs.Feedback").Text);
                    Assert.Equal(gridCount, Find<DataGrid>("Library.Jobs.List").ItemsSource!.Cast<object>().Count());
                    RemoteControlIntegrationTests.CaptureEvidence(window, "stb02-native-copy-returned.png");
                }
                finally { copying.Release(); }
                var reviewButton = Find<Button>("SCR38.C02");
                await WaitAsync(() => reviewButton.IsEffectivelyVisible && reviewButton.IsEffectivelyEnabled &&
                    Find<TextBlock>("Library.Jobs.Phase").Text == "ReviewRequired", "host match review is available");
                var accepted = Assert.Single((await ReadHostJobsAsync()).Jobs).Status;
                Assert.Equal(LibraryJobPhase.ReviewRequired, accepted.Phase);
                Assert.Equal("ReviewRequired", Find<TextBlock>("Library.Jobs.Phase").Text);
                var details = Find<TextBlock>("Library.Jobs.Details").Text!;
                Assert.StartsWith("Job ", details, StringComparison.Ordinal);
                var shown = Guid.Parse(details.AsSpan(4));
                RemoteControlIntegrationTests.CaptureEvidence(window, "stb02-native-job-ready.png");
                await ClickAsync("SCR38.C02");
                await WaitAsync(() => Find<Button>("SCR37.C02").IsEffectivelyVisible, "the selected job's open album review");
                AssertBackgroundImport(new(progress, gridCount, hostCount, cacheResults, copiedInBackground,
                    models.HostLibrary.Job?.Review is not null, accepted.JobId, shown));
            }
            await ClickAsync(keep ? "SCR37.C02" : "SCR37.C03");
            var phase = keep ? LibraryJobPhase.Published : LibraryJobPhase.Skipped;
            await WaitAsync(() => models.HostLibrary.Job?.Phase == phase && Find<TextBlock>("Library.Jobs.Details").IsEffectivelyVisible &&
                Find<TextBlock>("Library.Jobs.Phase").Text == phase.ToString(), phase.ToString());
            var job = Assert.IsType<LibraryJobStatus>(models.HostLibrary.Job);
            var result = Assert.IsType<string>(Find<TextBlock>("Library.Jobs.Details").Text);
            var prefix = $"Job {job.JobId:D}\n";
            Assert.StartsWith(prefix, result, StringComparison.Ordinal);
            detail = result[prefix.Length..];
            RemoteControlIntegrationTests.CaptureEvidence(window, keep ? "stb08-native-keep-tags.png" : "stb08-native-skip.png");

            async Task<LibraryJobsPage> ReadHostJobsAsync() =>
                Assert.IsType<Outcome<LibraryJobsPage>.Success>(await state.Workspace!.QueryAsync(new ListLibraryJobs(library),
                    new RequestContext(Guid.NewGuid(), instance), token)).Value;
        }, token);
        return Assert.IsType<string>(detail);
    }

    /// <summary>Pauses the final authorized copy so the test can navigate while the real host is waiting.</summary>
    /// <remarks>2026-11-27: Leave the first two HTTPS copies, independent roster reads, and host job admission in production for TEST-DISPATCH-002.</remarks>
    private sealed class FinalCopyGate(Guid library, bool hold, HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        private readonly TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Gets the arrival signal for the third file request.</summary>
        public Task RequestArrived => reached.Task;

        /// <summary>Gets whether the third file is allowed to reach the host.</summary>
        public bool IsReleased => release.Task.IsCompleted;

        /// <summary>Resumes the original request and does not start a replacement upload.</summary>
        public void Release() => release.TrySetResult();

        /// <inheritdoc />
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (hold && request.Method == HttpMethod.Put &&
                path.StartsWith("/" + ImportIntakeRoutes.BeginPath(library) + "/", StringComparison.Ordinal) &&
                path.EndsWith("/files/2", StringComparison.Ordinal))
            {
                reached.TrySetResult();
                await release.Task.WaitAsync(token).ConfigureAwait(false);
            }
            return await base.SendAsync(request, token).ConfigureAwait(false);
        }
    }

    /// <summary>Runs one installed native fixture tool with outputs isolated to this case.</summary>
    /// <remarks>2026-11-27: Build three native test tracks and an empty beets catalog for TEST-BEETS-002.</remarks>
    private static async Task RunToolAsync(string executable, string[] arguments, string profile, CancellationToken token)
    {
        var setup = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardError = true };
        setup.Environment["BEETSDIR"] = profile;
        foreach (var argument in arguments)
            setup.ArgumentList.Add(argument);
        using var process = Assert.IsType<Process>(Process.Start(setup));
        var errors = process.StandardError.ReadToEndAsync(token);
        await process.WaitForExitAsync(token);
        Assert.True(process.ExitCode == 0, await errors);
    }

    /// <summary>Hashes the ordered source or published fixture files for TEST-BEETS-002.</summary>
    /// <remarks>2026-11-27: Check the retained and copied media independently of the terminal UI result.</remarks>
    private static async Task<string[]> ReadDigestsAsync(IEnumerable<string> paths, CancellationToken token)
    {
        var digests = new List<string>();
        foreach (var path in paths)
        {
            await using var file = File.OpenRead(path);
            digests.Add(Convert.ToHexString(await SHA256.HashDataAsync(file, token)));
        }
        return [.. digests];
    }

    /// <summary>Supplies a fixed file-picker selection to the real desktop import handlers.</summary>
    /// <remarks>2026-11-27: Drive the native import without typing or opening a system dialog for FR-BEETS-001#ac-import.</remarks>
    private sealed class FixedPicker(ImmutableArray<string> paths) : IImportSourcePicker
    {
        /// <inheritdoc />
        public Task<ImmutableArray<string>> PickFilesAsync(Guid ownerId, CancellationToken token) => Task.FromResult(paths);
    }

    /// <summary>Authenticates the registered fixture operator and supplies no external sender credentials.</summary>
    /// <remarks>2026-11-27: Run the actual authorized upload and job requests for FR-BEETS-001#ac-import.</remarks>
    private sealed class Credentials(Guid library, Guid instance) : IHostAccessTokenVerifier, IRegisteredHostTokenProvider,
        IRegisteredSyncthingTokenProvider, IHostSenderTokenProvider
    {
        private readonly string secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

        /// <inheritdoc />
        public ValueTask<AuthenticatedHostInstance?> VerifyAsync(string bearerToken, CancellationToken cancellationToken) =>
            ValueTask.FromResult<AuthenticatedHostInstance?>(bearerToken == secret ? new(library, instance, CanManageRegistrations: true) : null);

        /// <inheritdoc />
        ValueTask<string?> IRegisteredHostTokenProvider.GetTokenAsync(Guid libraryId, Guid instanceId, CancellationToken cancellationToken) =>
            ValueTask.FromResult(libraryId == library && instanceId == instance ? secret : null);

        /// <inheritdoc />
        ValueTask<string?> IRegisteredSyncthingTokenProvider.GetTokenAsync(Guid libraryId, Guid deviceId, CancellationToken cancellationToken) =>
            ValueTask.FromResult<string?>(null);

        /// <inheritdoc />
        ValueTask<string?> IHostSenderTokenProvider.GetTokenAsync(Guid libraryId, string senderDeviceId, CancellationToken cancellationToken) =>
            ValueTask.FromResult<string?>(null);
    }
}
