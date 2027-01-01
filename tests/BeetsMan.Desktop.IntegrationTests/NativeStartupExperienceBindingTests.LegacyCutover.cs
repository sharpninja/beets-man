using System.Security.Cryptography;
using Avalonia.Controls;
using Avalonia.Headless;
using BeetsMan.Desktop.Adapters.Configuration;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class NativeStartupExperienceBindingTests
{
    private const string IndexedTrackPath = "recording.wav";
    private const string UnmatchedTrackPath = "unmatched.wav";
    private const string StockTrackTitle = "Exact stock recording";

    /// <summary>Observes the folder index handoff through the visible review and verifies the reopened stock owner.</summary>
    /// <remarks>2026-12-07: FR-NATIVELIBRARY-001#ac-legacy-selection exercises cancellation, changed binding revision, accepted and retained references.</remarks>
    /// <remarks>2026-12-31: Link the accepted migrated rating to subsequent set, stale revision rejection, restart, and clear for FR-MUSICGRID-001#ac-rating-batch.</remarks>
    [Fact]
    [Trait("Category", "NativeDesktop")]
    public async Task LegacyFolderIndexRoutesToSelectionAndMigratesOnlyApprovedReferences()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = await LegacyFolderStartupFixture.SeedAsync(token);
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        var selected = await session.Dispatch(async () =>
        {
            var scheduler = new StartupScheduler();
            scheduler.Release();
            await using var startup = fixture.Start(scheduler);
            var window = new DesktopWindow(startup, presentation => DesktopApp.CreateWorkspace(presentation,
                startup.ActiveWorkspace?.PluginPackages, startup.ActiveWorkspace?.Bootstrap.Effective, hostName: null))
            {
                Width = 1150, Height = 850
            };
            NativeLibraryBinding? completed = null;
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, _) =>
            {
                await window.StartupReady.WaitAsync(token);
                var active = Assert.IsType<DesktopStartupState>(startup.ActiveWorkspace);
                Assert.True(active.NeedsNativeSelection);
                var presentation = Assert.IsType<DesktopPresentation>(active.Presentation);
                var settings = presentation.Settings;
                Assert.Equal(Workspace.LibrarySettings, presentation.Shell.State?.Route.Workspace);
                Assert.Null(Accepted(active.NativeLibrary!).Binding);
                var routes = Assert.IsAssignableFrom<IRequestDispatcher>(active.Workspace);
                var request = new RequestContext(Guid.NewGuid(), fixture.Origin);
                await AssertLegacyRowsAsync(routes, request);

                await Until(() => Exists<TextBox>(window, NativeSetup + "Configuration"), window, token);
                Visible<TextBox>(window, NativeSetup + "Configuration").Text = fixture.Locations.ConfigurationPath;
                Visible<TextBox>(window, NativeSetup + "Catalog").Text = fixture.Locations.CatalogPath;
                Visible<TextBox>(window, NativeSetup + "Music").Text = fixture.Locations.MusicRoot;
                await Invoke("Selection.Preview");
                await settings.PreviewNativeCatalogSelectionCommand.ExecutionTask!.WaitAsync(token);
                await Layout();
                var selectedPaths = Visible<TextBlock>(window, NativeSetup + "Selection.Paths").Text;
                Assert.Contains(fixture.Locations.ConfigurationPath, selectedPaths, StringComparison.Ordinal);
                Assert.Contains(fixture.Locations.CatalogPath, selectedPaths, StringComparison.Ordinal);
                await Invoke("Selection.Confirm");
                await settings.ConfirmNativeCatalogSelectionCommand.ExecutionTask!.WaitAsync(token);
                Assert.IsType<NativeLibraryActivation>(settings.NativeSetupActivation);
                Assert.True(settings.NativeSetupActivation!.RequiresMigration);
                Assert.False(settings.NativeSetupActivation.Active);
                Assert.False(Exists<Button>(window, NativeSetup + "OpenLibrary"));

                var first = await ReadDisplayedReviewAsync();
                await Invoke("Migration.Back");
                await Invoke("Migration.Cancel");
                await settings.CancelNativeCatalogMigrationCommand.ExecutionTask!.WaitAsync(token);
                Assert.Equal("native-migration-review-stale", Assert.IsType<Outcome<NativeReferenceMigrationReceipt>.Conflict>(
                    await routes.SendAsync(new ApproveNativeReferenceMigration(first.ReviewId, first.ComputeDigest()), Command(), token)).Code);
                await AssertStillLegacyAsync(routes, request);

                var stale = await ReadDisplayedReviewAsync();
                var renewed = await fixture.RepairConfigurationAsync(routes, request, token);
                Assert.Equal(stale.LocalCatalogId, renewed.LocalCatalogId);
                Assert.True(renewed.Revision > stale.BindingRevision);
                await Invoke("Migration.Approve");
                await settings.ApproveNativeCatalogMigrationCommand.ExecutionTask!.WaitAsync(token);
                Assert.Equal("native-migration-evidence-changed", settings.Failure?.Code);
                await AssertStillLegacyAsync(routes, request);

                await Invoke("Migration.Back");
                await Invoke("Migration.Cancel");
                await settings.CancelNativeCatalogMigrationCommand.ExecutionTask!.WaitAsync(token);
                await settings.LoadNativeCatalogSetupCommand.ExecuteAsync(null).WaitAsync(token);
                await Invoke("Retry");
                await settings.CheckNativeCatalogSetupCommand.ExecutionTask!.WaitAsync(token);

                var approved = await ReadDisplayedReviewAsync();
                Assert.NotEqual(stale.ReviewId, approved.ReviewId);
                Assert.Equal(renewed.Revision, approved.BindingRevision);
                await Invoke("Migration.Approve");
                await settings.ApproveNativeCatalogMigrationCommand.ExecutionTask!.WaitAsync(token);
                var receipt = Assert.IsType<NativeReferenceMigrationReceipt>(settings.NativeMigrationReceipt);
                Assert.Equal((approved.ReviewId, approved.ComputeDigest(), 3, 0, 1),
                    (receipt.Review.ReviewId, receipt.ReviewDigest, receipt.Moved, receipt.Reused, receipt.Retained));
                await Invoke("OpenLibrary");
                await settings.OpenNativeSetupLibraryCommand.ExecutionTask!.WaitAsync(token);
                await Until(() => presentation.Shell.State?.Route.Workspace == Workspace.Library, window, token);
                completed = Assert.IsType<NativeLibraryBinding>(settings.NativeSetupActivation?.Binding);
                Assert.Equal((fixture.RepairConfig, fixture.Locations.CatalogPath, approved.ReviewId),
                    (completed.ConfigPath, completed.CatalogPath, completed.MigrationReviewId!.Value));
                await AssertNativeRowsAsync(routes, request, Destination(approved));

                async Task Invoke(string action)
                {
                    var id = NativeSetup + action;
                    await Until(() => Exists<Button>(window, id) && Visible<Button>(window, id).IsEffectivelyEnabled, window, token);
                    await Click(client, headers, id, token);
                }

                async Task<NativeReferenceMigrationReview> ReadDisplayedReviewAsync()
                {
                    await Invoke("Migration.Preview");
                    await settings.PreviewNativeCatalogMigrationCommand.ExecutionTask!.WaitAsync(token);
                    await Layout();
                    var proposal = Assert.IsType<NativeReferenceMigrationReview>(settings.NativeMigrationReview);
                    var summary = Visible<TextBlock>(window, NativeSetup + "Migration.Summary").Text;
                    Assert.Contains(fixture.Locations.CatalogPath, summary, StringComparison.Ordinal);
                    Assert.Contains("3 verified matches; 1 retained", summary, StringComparison.Ordinal);
                    Assert.False(Exists<Button>(window, NativeSetup + "Migration.Approve"));
                    await Invoke("Migration.Details");
                    await Layout();
                    var grid = Visible<DataGrid>(window, NativeSetup + "Migration.Mappings");
                    var rows = Assert.IsAssignableFrom<IEnumerable<NativeReferenceMigrationEntry>>(grid.ItemsSource).ToArray();
                    Assert.Equal(proposal.Entries.ToArray(), rows);
                    Assert.Equal(new[] { NativeLegacyReferenceKind.Rating, NativeLegacyReferenceKind.Playlist, NativeLegacyReferenceKind.History },
                        rows.Where(row => row.CanApply).Select(row => row.Source.Kind));
                    Assert.All(rows.Where(row => row.CanApply), row =>
                    {
                        Assert.Equal(fixture.LegacyMatched, row.Source.TrackId);
                        Assert.Equal(IndexedTrackPath, row.Source.RelativePath);
                        Assert.NotEqual(fixture.LegacyMatched, row.Item!.StableEntityId);
                        Assert.Equal((fixture.Stock.NativeKey, fixture.Stock.IdentityDigest), (row.Item.NativeKey, row.Item.NativeIdentityDigest));
                        Assert.Equal(proposal.LocalCatalogId, row.Item.LocalCatalogId);
                    });
                    var retained = Assert.Single(rows, row => !row.CanApply);
                    Assert.Equal((fixture.LegacyUnmatched, UnmatchedTrackPath, NativeReferenceMigrationDisposition.Missing),
                        (retained.Source.TrackId, retained.Source.RelativePath, retained.Disposition));
                    Assert.Null(retained.Item);
                    return proposal;
                }

                CommandContext Command() => new(request, Guid.NewGuid());
            }, token);
            return Assert.IsType<NativeLibraryBinding>(completed);
        }, token);

        NativeReferenceMigrationReview reviewed;
        await using (var reopened = fixture.Start())
        {
            var active = Accepted(await reopened.StartAsync(token));
            Assert.Equal(selected, Accepted(active.NativeLibrary!).Binding);
            Assert.True(Accepted(active.NativeLibrary!).Active);
            Assert.False(active.NeedsNativeSelection);
            var routes = Assert.IsAssignableFrom<IRequestDispatcher>(active.Workspace);
            var request = new RequestContext(Guid.NewGuid(), fixture.Origin);
            var status = Accepted(await routes.QueryAsync(new GetNativeReferenceMigrationStatus(), request, token));
            Assert.False(status.RequiresReview);
            reviewed = Assert.IsType<NativeReferenceMigrationReceipt>(status.Receipt).Review;
            await AssertNativeRowsAsync(routes, request, Destination(reviewed));
        }

        var nativeTrack = Destination(reviewed);
        fixture.AssertRetainedData(reviewed, nativeTrack);
        var ratingRequest = new RequestContext(Guid.NewGuid(), fixture.Origin);
        long ratingRevision;
        await using (var reopened = fixture.Start())
        {
            var routes = Assert.IsAssignableFrom<IRequestDispatcher>(Accepted(await reopened.StartAsync(token)).Workspace);
            var migrated = Accepted(await routes.QueryAsync(new GetTrackRating(nativeTrack), ratingRequest, token));
            Assert.Equal((nativeTrack, 4), (migrated.TrackId, migrated.Rating));
            var edit = Accepted(await routes.SendAsync(new SetTrackRating(nativeTrack, migrated.TrackRevision, 2),
                new(ratingRequest, Guid.NewGuid()), token));
            Assert.Equal((nativeTrack, 2), (edit.TrackId, edit.Rating));
            Assert.True(edit.TrackRevision > migrated.TrackRevision);
            Assert.IsType<Outcome<TrackRatingState>.Conflict>(await routes.SendAsync(
                new SetTrackRating(nativeTrack, migrated.TrackRevision, 5), new(ratingRequest, Guid.NewGuid()), token));
            ratingRevision = edit.TrackRevision;
        }
        await using (var reopened = fixture.Start())
        {
            var routes = Assert.IsAssignableFrom<IRequestDispatcher>(Accepted(await reopened.StartAsync(token)).Workspace);
            var accepted = Accepted(await routes.QueryAsync(new GetTrackRating(nativeTrack), ratingRequest, token));
            Assert.Equal((nativeTrack, 2, ratingRevision), (accepted.TrackId, accepted.Rating, accepted.TrackRevision));
            Assert.Null(Accepted(await routes.SendAsync(new SetTrackRating(nativeTrack, ratingRevision, null),
                new(ratingRequest, Guid.NewGuid()), token)).Rating);
            Assert.Null(Accepted(await routes.QueryAsync(new GetTrackRating(nativeTrack), ratingRequest, token)).Rating);
        }
        var stock = AcceptedStock(await NativeCatalogRemovalIntegrationTests.RunAsync(new(NativeWorkerOperation.Inspect,
            fixture.Locations with { ConfigurationPath = fixture.RepairConfig }), token));
        var stockRow = Assert.Single(stock.Items);
        Assert.Equal(fixture.Stock with { Fields = [] }, stockRow with { Fields = [] });
        Assert.Equal<NativeField>(fixture.Stock.Fields, stockRow.Fields);
        Assert.Equal(fixture.StockBefore, fixture.StockFingerprints());

        async Task AssertStillLegacyAsync(IRequestDispatcher routes, RequestContext request)
        {
            var status = Accepted(await routes.QueryAsync(new GetNativeReferenceMigrationStatus(), request, token));
            Assert.True(status.RequiresReview);
            Assert.Null(status.Receipt);
            await AssertLegacyRowsAsync(routes, request);
        }

        async Task AssertLegacyRowsAsync(IRequestDispatcher routes, RequestContext request)
        {
            var rows = Accepted(await routes.QueryAsync(new BrowseCatalog(CatalogCategory.Tracks, new(), new(CatalogSortKey.Title)),
                request, token)).Rows;
            Assert.Equal(new[] { fixture.LegacyMatched, fixture.LegacyUnmatched }, rows.Select(row => row.Id));
            Assert.Equal(4, rows[0].Rating);
        }

        async Task AssertNativeRowsAsync(IRequestDispatcher routes, RequestContext request, Guid expected)
        {
            var row = Assert.Single(Accepted(await routes.QueryAsync(new BrowseCatalog(CatalogCategory.Tracks, new(), new(CatalogSortKey.Title)),
                request, token)).Rows);
            Assert.Equal((expected, StockTrackTitle, IndexedTrackPath, 4), (row.Id, row.Title, row.RelativePath, row.Rating));
        }

        static Guid Destination(NativeReferenceMigrationReview review) => Assert.Single(
            review.Entries.Where(row => row.CanApply).Select(row => row.Item!.StableEntityId).Distinct());
    }

    private static NativeCatalogInspection AcceptedStock(NativeWorkerReply reply)
    {
        Assert.Equal(NativeWorkerStatus.Success, reply.Status);
        return Assert.IsType<NativeCatalogInspection>(reply.Inspection);
    }

    private sealed class LegacyFolderStartupFixture : IDisposable
    {
        private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("beets-legacy-folder-entry-");
        private readonly Guid playlist = Guid.NewGuid();
        private readonly Guid playlistEntry = Guid.NewGuid();
        private readonly Guid matchedHistory = Guid.NewGuid();
        private readonly Guid unmatchedHistory = Guid.NewGuid();
        private Dictionary<Guid, byte[]> originals = null!;
        private BootstrapSettings settings = null!;

        internal Guid Origin { get; } = Guid.NewGuid();
        internal NativeLibraryLocations Locations { get; private set; } = null!;
        internal NativeEntityRecord Stock { get; private set; } = null!;
        internal string RepairConfig { get; private set; } = null!;
        internal Guid LegacyMatched { get; private set; }
        internal Guid LegacyUnmatched { get; private set; }
        internal string[] StockBefore { get; private set; } = null!;

        internal static async Task<LegacyFolderStartupFixture> SeedAsync(CancellationToken token)
        {
            var fixture = new LegacyFolderStartupFixture();
            try
            {
                await fixture.SeedFolderIndexAsync(token);
                await fixture.SeedStockCatalogAsync(token);
                fixture.StockBefore = fixture.StockFingerprints();
                return fixture;
            }
            catch
            {
                fixture.Dispose();
                throw;
            }
        }

        internal DesktopStartup Start(IUiScheduler? scheduler = null) => new(settings, [], Primary.Library, Origin,
            _ => new PluginWorkerIntegrationTests.TestPlaybackOutput(), presentationScheduler: scheduler, indexStandaloneMusic: true,
            nativeWorker: new StockWorker());

        private async Task SeedFolderIndexAsync(CancellationToken token)
        {
            var music = root.CreateSubdirectory("Music").FullName;
            settings = JsonBootstrapFile.ResolveDefaults(root.FullName, music);
            var bootstrap = new JsonBootstrapFile(settings);
            var read = await bootstrap.ReadAsync(token);
            Accepted(await bootstrap.WriteAsync(settings, read.Stamp, token));
            SoundFlowSeekIntegrationTests.WriteWave(Path.Combine(music, IndexedTrackPath));
            SoundFlowSeekIntegrationTests.WriteWave(Path.Combine(music, UnmatchedTrackPath));
            using (var store = LiteDbDesktopPlaylistStore.Open(settings.DatabasePath, true))
                await StandaloneMusicIndex.RefreshAsync(store, new(Primary.Library, Origin), music, NullLogger.Instance, token);
            using var database = new LiteDatabase(settings.DatabasePath);
            Assert.Equal(0, database.GetCollection<BsonDocument>("native_library_bindings").Count());
            Assert.Equal(0, database.GetCollection<BsonDocument>("native_entity_keys").Count());
            var tracks = database.GetCollection<BsonDocument>("catalog_tracks");
            var matched = tracks.FindOne(Query.EQ("RelativePath", IndexedTrackPath));
            LegacyMatched = matched["_id"].AsGuid;
            LegacyUnmatched = tracks.FindOne(Query.EQ("RelativePath", UnmatchedTrackPath))["_id"].AsGuid;
            matched["Rating"] = 4;
            Assert.True(tracks.Update(matched));
            var saved = new BsonDocument
            {
                ["_id"] = playlist, ["LibraryId"] = Primary.Library, ["Name"] = "Retained folder playlist",
                ["Entries"] = new BsonArray { new BsonDocument { ["EntryId"] = playlistEntry, ["TrackId"] = LegacyMatched } }
            };
            var history = new[] { Play(matchedHistory, LegacyMatched), Play(unmatchedHistory, LegacyUnmatched) };
            database.GetCollection<BsonDocument>("catalog_playlists").Insert(saved);
            database.GetCollection<BsonDocument>("listening_records").InsertBulk(history);
            originals = new[] { matched, saved }.Concat(history).ToDictionary(row => row["_id"].AsGuid, row => BsonSerializer.Serialize(row));

            static BsonDocument Play(Guid id, Guid track) => new()
            {
                ["_id"] = id, ["LibraryId"] = Primary.Library, ["Kind"] = "Play", ["TrackId"] = track, ["PlayedAtUtcTicks"] = 620L
            };
        }

        private async Task SeedStockCatalogAsync(CancellationToken token)
        {
            var stage = root.CreateSubdirectory("native").FullName;
            var key = new NativeReplicaOperationKey(Primary.Library, Guid.NewGuid(), Origin, Guid.NewGuid());
            Locations = new(Path.Combine(stage, "beets.yaml"), NativeReplicaProvisioning.CatalogPath(stage, key, Primary.LocalCatalog),
                settings.MusicRoot);
            RepairConfig = Path.Combine(stage, "replacement.yaml");
            await File.WriteAllTextAsync(Locations.ConfigurationPath, System.Text.Json.JsonSerializer.Serialize(new
            {
                directory = Locations.MusicRoot, library = Locations.CatalogPath, plugins = Array.Empty<string>()
            }), token);
            File.Copy(Locations.ConfigurationPath, RepairConfig);
            var row = new NativeEntityRecord(NativeEntityKind.Item, 31, StockTrackTitle, "Stock artist", "", "", null, IndexedTrackPath,
                "Rock", 2026, 1, 1, 12, new string('B', 64), []);
            var intent = new NativeReplicaProvisioningIntent(1, key, Primary.LocalCatalog, new string('A', 64), 0, stage, Locations,
                [new(Guid.NewGuid(), null, row)]);
            var provisioned = await NativeCatalogRemovalIntegrationTests.RunAsync(new(NativeWorkerOperation.ProvisionReplicaBaseline, Locations,
                Baseline: new(intent, NativeReplicaProvisioning.ComputeDigest(intent))), token);
            Assert.Equal(NativeWorkerStatus.Success, provisioned.Status);
            Stock = Assert.Single(AcceptedStock(await NativeCatalogRemovalIntegrationTests.RunAsync(new(NativeWorkerOperation.Inspect, Locations), token)).Items);
        }

        internal async Task<NativeLibraryBinding> RepairConfigurationAsync(IRequestDispatcher routes, RequestContext request, CancellationToken token)
        {
            var held = Locations.ConfigurationPath + ".held";
            File.Move(Locations.ConfigurationPath, held);
            try
            {
                var repair = Accepted(await routes.SendAsync(new PreviewNativeConfigurationRepair(RepairConfig), new(request, Guid.NewGuid()), token));
                Assert.Equal(Locations.CatalogPath, repair.Locations.CatalogPath);
                return Accepted(await routes.SendAsync(new CommitNativeCatalogRepair(repair.ReviewId), new(request, Guid.NewGuid()), token));
            }
            finally { File.Move(held, Locations.ConfigurationPath); }
        }

        internal void AssertRetainedData(NativeReferenceMigrationReview review, Guid destination)
        {
            using var database = new LiteDatabase(settings.DatabasePath);
            var legacy = database.GetCollection<BsonDocument>("catalog_tracks").FindById(LegacyMatched);
            Assert.Equal(originals[LegacyMatched], BsonSerializer.Serialize(legacy));
            var history = database.GetCollection<BsonDocument>("listening_records");
            Assert.Equal(originals[unmatchedHistory], BsonSerializer.Serialize(history.FindById(unmatchedHistory)));
            Assert.Equal(destination, history.FindById(matchedHistory)["TrackId"].AsGuid);
            var saved = database.GetCollection<BsonDocument>("catalog_playlists").FindById(playlist);
            Assert.Equal(destination, saved["Entries"].AsArray[0].AsDocument["TrackId"].AsGuid);
            Assert.Equal(playlistEntry, saved["Entries"].AsArray[0].AsDocument["EntryId"].AsGuid);
            var related = database.GetCollection<BsonDocument>("pending_operations").Find(Query.EQ("CommandType", "ApproveNativeReferenceMigration"));
            var archived = related.Where(row => row["State"].AsString == "MigrationOriginal")
                .ToDictionary(row => row["Owner"].AsGuid, row => row["Original"].AsBinary);
            Assert.Equal(3, archived.Count);
            foreach (var owner in new[] { LegacyMatched, playlist, matchedHistory })
                Assert.Equal(originals[owner], archived[owner]);
            Assert.Single(related, row => row["_id"].AsString.EndsWith("/" + review.ReviewId.ToString("N"), StringComparison.Ordinal) &&
                row["State"].AsString != "MigrationOriginal");
        }

        internal string[] StockFingerprints() =>
            [.. new[] { Locations.ConfigurationPath, Locations.CatalogPath, RepairConfig,
                Path.Combine(Locations.MusicRoot, IndexedTrackPath), Path.Combine(Locations.MusicRoot, UnmatchedTrackPath) }
                .Select(path => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))))];

        public void Dispose() => root.Delete(recursive: true);
    }
}

