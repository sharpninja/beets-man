using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Native;
using Xunit;
using static BeetsMan.Testing.NativeLibraryManagementReadAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class NativeLibraryManagementReadBindingTests
{
    /// <summary>Owns an independently seeded beets catalog, its raw worker receipts and the live native grid projection.</summary>
    /// <remarks>2026-12-13: TEST-NATIVELIBRARY-001#ac-mock-then-bind uses installed beets and separate stock CLI observations for Task 3.</remarks>
    private sealed class StockFixture : IDisposable
    {
        private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("beets-native-read-binding-");
        private readonly CapturedWorker worker = new();
        private readonly Guid profile = Guid.NewGuid();
        private readonly Guid library = Guid.NewGuid();
        private readonly Guid catalog = Guid.NewGuid();
        private readonly string stockSnapshot;
        private LiteDbDesktopPlaylistStore? store;
        private NativeCatalogActivation? activation;

        internal StockFixture()
        {
            var configuration = folder.CreateSubdirectory("configuration").FullName;
            var stage = folder.CreateSubdirectory("catalog").FullName;
            var music = folder.CreateSubdirectory("music").FullName;
            Locations = new(Path.Combine(configuration, "beets.yaml"), Path.Combine(stage, "library.db"), music);
            Include = Path.Combine(configuration, "shared.yaml");
            MissingInclude = Path.Combine(configuration, "missing.yaml");
            Candidate = Path.Combine(configuration, "reviewed.yaml");
            stockSnapshot = Path.Combine(folder.CreateSubdirectory("independent").FullName, "stock.db");
        }

        internal NativeLibraryLocations Locations { get; }
        internal string Include { get; }
        internal string MissingInclude { get; }
        internal string Candidate { get; }
        internal NativeReadLocations ProofLocations => new(Locations.CatalogPath, Locations.ConfigurationPath, [Include], Locations.MusicRoot);
        internal RequestContext Context { get; } = new(Guid.NewGuid(), Guid.NewGuid());
        internal RequestDispatcher Routes { get; private set; } = null!;
        internal NativeLibraryBinding Binding { get; private set; } = null!;
        internal NativeCatalogScope Scope => NativeCatalogScope.FromBinding(Binding);
        internal Owner ExpectedOwner => new(Scope.LibraryId, Scope.LocalCatalogId, Scope.BindingRevision);
        internal IReadOnlyList<(NativeWorkerRequest Request, NativeWorkerReply Reply)> Calls => worker.Calls;
        internal IReadOnlyDictionary<Guid, NativeEntityKey> Mappings { get; private set; } = null!;
        internal CancellationToken Token => TestContext.Current.CancellationToken;

        internal async Task SeedAsync(bool enableRefresh = false)
        {
            await File.WriteAllTextAsync(Include, JsonSerializer.Serialize(new { import = new { autotag = false } }), Token);
            await File.WriteAllTextAsync(Locations.ConfigurationPath, ConfigurationFor(Include), Token);
            await File.WriteAllTextAsync(Candidate, ConfigurationFor(Include), Token);
            await File.WriteAllBytesAsync(Path.Combine(Locations.MusicRoot, "independent-untouched.flac"), [1, 3, 4, 9], Token);
            var available = Directory.CreateDirectory(Path.Combine(Locations.MusicRoot, "Cedar"));
            await File.WriteAllBytesAsync(Path.Combine(available.FullName, "Arrival.flac"), [4, 8, 2], Token);

            await RunCheckedAsync("beet", ["-c", Locations.ConfigurationPath, "-l", Locations.CatalogPath, "list"], Token);
            await RunCheckedAsync("sqlite3", [Locations.CatalogPath, SeedRows], Token);
            File.Copy(Locations.CatalogPath, stockSnapshot);
            store = LiteDbDesktopPlaylistStore.Open(Path.Combine(folder.FullName, "desktop.db"), true);
            var bindings = (INativeLibraryBindingStore)store;
            var checkedStock = Assert.IsType<NativeCatalogInspection>((await worker.ExecuteAsync(
                new(NativeWorkerOperation.Inspect, Locations), Token)).Inspection);
            Binding = Accepted(await bindings.SaveNativeLibraryBindingAsync(new(profile, library, catalog,
                Locations.ConfigurationPath, Locations.CatalogPath, Locations.MusicRoot, checkedStock.Capabilities.CapabilityDigest, null, 0), 0, Token));
            var workspace = new NativeWorkspaceCatalog(bindings, worker);
            var reader = new LiteDbCatalogReader(store, Binding.LibraryId, Locations.MusicRoot, () => false,
                batchScope: new(Binding.LibraryId, Context.OriginInstanceId!.Value));
            if (enableRefresh)
            {
                activation = new(new(profile, library, store.StoreId, Locations.MusicRoot), bindings, store, workspace, reader,
                    _ => Task.FromResult<Outcome<SelectedRegisteredNativeReplica?>>(new Outcome<SelectedRegisteredNativeReplica?>.Success(null)));
                var activated = Accepted(await activation.RefreshAsync(Token));
                Assert.True(activated.Active);
                Binding = Assert.IsType<NativeLibraryBinding>(activated.Binding);
            }
            else
            {
                var rows = Accepted(await workspace.ReadAsync(Binding, Token));
                reader.ActivateNativeCatalog(rows);
            }
            Mappings = Accepted(await bindings.ReadNativeEntityKeysAsync(library, catalog, Token))
                .ToDictionary(row => row.StableEntityId);
            Assert.Equal(9, Mappings.Count);

            var routes = new NativeLibraryReadHandlers(worker, reader, reader, media: reader).Register(new RequestDispatcher.Builder())
                .RegisterQuery<OpenMusicGrid, MusicGridResult>(reader)
                .RegisterQuery<ReadMusicGridRange, MusicGridRange>(reader)
                .RegisterQuery<ResolveMusicGridSelection, MusicGridSelection>(reader);
            if (activation is not null)
            {
                routes.RegisterCommand<RefreshNativeLibraryCatalog, NativeLibraryActivation>(activation);
                var scope = new LibraryBatchScope(Binding.LibraryId, Context.OriginInstanceId!.Value);
                var publication = new StandaloneLibraryBatchPublisher(store);
                var batches = new LibraryBatchHandlers(scope, store, publication,
                    nativePublisher: new NativeLocalBatchPublisher(store, worker, publication));
                batches.Register(routes);
                new RegisteredNativeTrackCommands(store, reader, worker, scope, batches).RegisterLocalOnly(routes);
                new TrackRatingHandlers(scope, store, store, batches,
                    native: new SelectedNativeTrackRatings(store, reader, scope)).Register(routes);
            }
            Routes = routes.Build();
            worker.Clear();
        }

        internal string ConfigurationFor(string include) => JsonSerializer.Serialize(new
        {
            directory = Locations.MusicRoot, library = Locations.CatalogPath, plugins = Array.Empty<string>(), include = new[] { include }
        });

        internal Task<int[]> StockIdsAsync(bool albums, params string[] terms)
        {
            var mode = albums ? new[] { "-a" } : [];
            return StockIdsAsync(mode, terms, Token);
        }

        private async Task<int[]> StockIdsAsync(string[] mode, string[] terms, CancellationToken token)
        {
            var lines = await RunCheckedAsync("beet",
                ["-c", Candidate, "-l", stockSnapshot, "list", "-f", "$id", .. mode, .. terms], token);
            return [.. lines.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(line => int.Parse(line, NumberStyles.None, CultureInfo.InvariantCulture))];
        }

        /// <summary>Edits one stock beets catalog record without touching its original media file.</summary>
        /// <remarks>2026-12-24: FR-NATIVELIBRARY-001#ac-native-update-write uses an external process to verify independently changed catalog data.</remarks>
        internal async Task<int[]> EditStockTitleAsync(int nativeItem, string title, string[] terms)
        {
            var selector = FormattableString.Invariant($"id:{nativeItem}");
            await RunCheckedAsync("beet", ["-c", Locations.ConfigurationPath, "-l", Locations.CatalogPath,
                "modify", "-M", "-W", "-y", selector, $"title={title}"], Token).ConfigureAwait(false);
            var confirmed = await RunCheckedAsync("beet", ["-c", Locations.ConfigurationPath, "-l", Locations.CatalogPath,
                "list", "-f", "$title", selector], Token).ConfigureAwait(false);
            Assert.Equal(title, confirmed.Trim());
            var rowIds = await RunCheckedAsync("beet", ["-c", Locations.ConfigurationPath, "-l", Locations.CatalogPath,
                "list", "-f", "$id", .. terms], Token).ConfigureAwait(false);
            return [.. rowIds.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(row => int.Parse(row, NumberStyles.None, CultureInfo.InvariantCulture))];
        }

        internal async Task<Statistics> StockStatisticsAsync()
        {
            var count = (await StockIdsAsync(false)).Length;
            var albums = (await StockIdsAsync(true)).Length;
            var projection = await RunCheckedAsync("sqlite3",
                ["-separator", "|", stockSnapshot, "SELECT COUNT(*) FILTER (WHERE album_id IS NULL), SUM(length) FROM items;"], Token);
            var parts = projection.Trim().Split('|');
            return new(count, albums, int.Parse(parts[0], CultureInfo.InvariantCulture),
                (int)double.Parse(parts[1], CultureInfo.InvariantCulture));
        }

        internal static string StockModule()
        {
            var runtime = Assert.IsType<NativeRuntimePaths>(NativeRuntimePaths.Resolve());
            return Assert.Single(runtime.Packages.Select(root => Path.Combine(root, "beets", "library", "__init__.py")), File.Exists);
        }

        internal async Task<Process> AcquireReadBlockerAsync()
        {
            var init = Path.Combine(folder.FullName, "sqlite-read-blocker.sql");
            var ready = Path.Combine(folder.FullName, "sqlite-read-blocker.ready");
            await File.WriteAllTextAsync(init, """
                .bail on
                .timeout 4000
                PRAGMA journal_mode=DELETE;
                BEGIN EXCLUSIVE;
                .once sqlite-read-blocker.ready
                SELECT 'held';

                """, Token);
            var start = StartInfo("sqlite3", ["-batch", "-init", init, Locations.CatalogPath]);
            start.WorkingDirectory = folder.FullName;
            start.RedirectStandardInput = true;
            var blocker = new Process { StartInfo = start };
            Assert.True(blocker.Start());
            try
            {
                (int Exit, string Output, string Error) witness = default;
                for (var observation = 0; observation < 100; observation++)
                {
                    if (blocker.HasExited)
                        break;
                    if (File.Exists(ready) && (await File.ReadAllTextAsync(ready, Token)).Trim() == "held")
                    {
                        witness = await RunAsync(
                            StartInfo("sqlite3", [Locations.CatalogPath, "SELECT COUNT(*) FROM items;"]), Token);
                        if (witness.Exit != 0 && witness.Error.Contains("database is locked", StringComparison.OrdinalIgnoreCase))
                            return blocker;
                    }
                    await Task.Delay(TimeSpan.FromMilliseconds(50), Token);
                }
                if (!blocker.HasExited)
                    blocker.StandardInput.Close();
                await blocker.WaitForExitAsync(Token);
                throw new InvalidOperationException(
                    $"The independent SQLite read probe did not observe the lock (exit {witness.Exit}, output {witness.Output}, error {witness.Error}). " +
                    $"Owner exit {blocker.ExitCode}, output {await blocker.StandardOutput.ReadToEndAsync(Token)}, error {await blocker.StandardError.ReadToEndAsync(Token)}.");
            }
            catch
            {
                await StopAsync(blocker);
                blocker.Dispose();
                throw;
            }
        }

        internal async Task ReleaseReadBlockerAsync(Process blocker)
        {
            await blocker.StandardInput.WriteLineAsync("COMMIT;");
            blocker.StandardInput.Close();
            await blocker.WaitForExitAsync(Token);
            Assert.Equal(0, blocker.ExitCode);
        }

        private async Task<string> RunCheckedAsync(string executable, string[] arguments, CancellationToken token)
        {
            var (exit, output, diagnostic) = await RunAsync(StartInfo(executable, arguments), token);
            Assert.True(exit == 0, diagnostic);
            return output;
        }

        private ProcessStartInfo StartInfo(string executable, string[] arguments)
        {
            var start = new ProcessStartInfo(executable)
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
            };
            start.Environment["BEETSDIR"] = folder.FullName;
            foreach (var argument in arguments)
                start.ArgumentList.Add(argument);
            return start;
        }

        private static async Task<(int Exit, string Output, string Error)> RunAsync(ProcessStartInfo start, CancellationToken token)
        {
            using var process = new Process { StartInfo = start };
            Assert.True(process.Start());
            try
            {
                var output = process.StandardOutput.ReadToEndAsync(token);
                var diagnostic = process.StandardError.ReadToEndAsync(token);
                await process.WaitForExitAsync(token);
                return (process.ExitCode, await output, await diagnostic);
            }
            finally { await StopAsync(process); }
        }

        internal static async Task StopAsync(Process process)
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }

        public void Dispose()
        {
            activation?.Dispose();
            store?.Dispose();
            folder.Delete(recursive: true);
        }

        private const string SeedRows = """
            INSERT INTO albums (id,album,albumartist,genres,year,added) VALUES
                (10,'Cedar Passage','Cedar','Rock',2021,40),
                (20,'Juniper Passage','Juniper','Jazz',2023,40),
                (30,'Birch Fields','Birch','Folk',2019,40);
            INSERT INTO items (id,album_id,path,title,artist,album,albumartist,genres,year,track,disc,length,added) VALUES
                (101,10,CAST('Cedar/Arrival.flac' AS BLOB),'Arrival','Cedar','Cedar Passage','Cedar','Rock',2021,1,1,210,40),
                (102,10,CAST('Cedar/Atlantic.flac' AS BLOB),'Atlantic','Cedar','Cedar Passage','Cedar','Rock',2021,2,1,200,40),
                (201,20,CAST('Juniper/Arrival.flac' AS BLOB),'Arrival','Juniper','Juniper Passage','Juniper','Jazz',2023,1,1,220,40),
                (202,20,CAST('Juniper/Aurora.flac' AS BLOB),'Aurora','Juniper','Juniper Passage','Juniper','Jazz',2023,2,1,240,40),
                (301,30,CAST('Birch/Larch.flac' AS BLOB),'Larch','Birch','Birch Fields','Birch','Folk',2019,1,1,215,40),
                (401,NULL,CAST('Night Arrival.flac' AS BLOB),'Night Arrival','Cedar','','','Folk',2020,1,1,180,40);
            """;
    }

    /// <summary>Records only real isolated worker requests and their independently returned wire values.</summary>
    private sealed class CapturedWorker : INativeLibraryWorker
    {
        private readonly NativeLibraryProcessClient worker = new(NativeCatalogRemovalIntegrationTests.CreateStockWorkerStartInfo);
        private readonly List<(NativeWorkerRequest Request, NativeWorkerReply Reply)> calls = [];

        internal IReadOnlyList<(NativeWorkerRequest Request, NativeWorkerReply Reply)> Calls => calls;

        internal void Clear() => calls.Clear();

        public async Task<NativeWorkerReply> ExecuteAsync(NativeWorkerRequest request, CancellationToken cancellationToken)
        {
            var reply = await worker.ExecuteAsync(request, cancellationToken);
            calls.Add((request, reply));
            return reply;
        }
    }

    private static T Accepted<T>(Outcome<T> outcome) => Assert.IsType<Outcome<T>.Success>(outcome).Value;
}
