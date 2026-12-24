using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.NativeManagement;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Desktop.Tests;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Native;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static BeetsMan.Testing.NativeUpdateWriteAssertions;
using static BeetsMan.Desktop.Tests.NativeUpdateWriteEncodedMedia;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class NativeUpdateWriteBindingTests
{
    /// <summary>Owns the installed native SQLite catalog, the exact accepted media signals and real local management dispatcher.</summary>
    /// <remarks>2026-12-13: TEST-NATIVELIBRARY-001#ac-mock-then-bind independently observes stock SQLite data, scoped LiteDB revisions, embedded tags and decoded PCM.</remarks>
    private sealed partial class TagFixture : IDisposable
    {
        private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("beets-native-tag-transfer-");
        private readonly NativeLibraryProcessClient worker = new(NativeCatalogRemovalIntegrationTests.CreateStockWorkerStartInfo);
        private readonly Guid profile = Guid.NewGuid();
        private readonly Guid library = Guid.NewGuid();
        private readonly Guid catalog = Guid.NewGuid();
        private readonly NativeUpdateWriteEncodedMedia files;
        private LiteDbDesktopPlaylistStore? store;
        private NativeCatalogActivation? activation;
        private RequestDispatcher routes = null!;
        private NativeLibraryBinding binding = null!;
        private readonly RequestContext caller = new(Guid.NewGuid(), Guid.NewGuid());
        private Dictionary<Target, Guid> ids = null!;
        private NativeReadSetup Files { get; }

        internal TagFixture()
        {
            var music = root.CreateSubdirectory("music");
            files = new(music);
            Files = new(Path.Combine(root.FullName, "selected.yaml"), Path.Combine(root.FullName, "stock.db"), music.FullName);
        }

        internal CancellationToken Token => TestContext.Current.CancellationToken;

        internal async Task SeedAsync()
        {
            await File.WriteAllTextAsync(Files.Config, JsonSerializer.Serialize(new
            {
                directory = Files.Music, library = Files.Catalog, plugins = Array.Empty<string>()
            }), Token);
            await StockAsync("beet", "-c", Files.Config, "-l", Files.Catalog, "list");
            await StockAsync("sqlite3", Files.Catalog, SeedRows);
            SeedFiles();
            var inspected = await worker.ExecuteAsync(new(NativeWorkerOperation.Inspect, new(Files.Config, Files.Catalog, Files.Music)), Token);
            Assert.Equal(NativeWorkerStatus.Success, inspected.Status);
            var stock = Assert.IsType<NativeCatalogInspection>(inspected.Inspection);
            store = LiteDbDesktopPlaylistStore.Open(Path.Combine(root.FullName, "desktop.db"), true);
            var bindings = (INativeLibraryBindingStore)store;
            binding = Accepted(await bindings.SaveNativeLibraryBindingAsync(new(profile, library, catalog,
                Files.Config, Files.Catalog, Files.Music, stock.Capabilities.CapabilityDigest, null, 0), 0, Token));

            var origin = caller.OriginInstanceId!.Value;
            var reader = new LiteDbCatalogReader(store, library, Files.Music, () => false, batchScope: new(library, origin));
            var workspace = new NativeWorkspaceCatalog(bindings, worker);
            activation = new(new(profile, library, profile, Files.Music), bindings, store, workspace, reader,
                ct => Task.FromResult<Outcome<SelectedRegisteredNativeReplica?>>(new Outcome<SelectedRegisteredNativeReplica?>.Success(null)));
            var activated = Accepted(await activation.RefreshAsync(Token));
            Assert.True(activated.Active);
            binding = Assert.IsType<NativeLibraryBinding>(activated.Binding);

            var handler = new NativeTagEffectHandlers(reader, bindings, worker, store,
                new DesktopNativeTagEffectFiles(NullLogger.Instance));
            routes = new NativeLibraryReadHandlers(worker, reader, reader).Register(handler.Register(new RequestDispatcher.Builder()))
                .RegisterCommand<RefreshNativeLibraryCatalog, NativeLibraryActivation>(activation)
                .RegisterQuery<OpenMusicGrid, MusicGridResult>(reader)
                .RegisterQuery<ReadMusicGridRange, MusicGridRange>(reader)
                .Build();

            var mappings = Accepted(await bindings.ReadNativeEntityKeysAsync(library, catalog, Token));
            ids = mappings.ToDictionary(key => new Target(key.EntityKind, key.NativeKey), key => key.StableEntityId);
            Assert.Equal(new[] { AlbumKey, ReadTrack, WriteTrack, MissingTrack, OtherTrack }, ids.Keys
                .OrderBy(target => target.Kind == NativeEntityKind.Item).ThenBy(target => target.Key));
        }

        internal DecodedAudio Decode(string path) => files.DecodeFile(path);

        public void Dispose()
        {
            activation?.Dispose();
            store?.Dispose();
            files.Dispose();
            root.Delete(recursive: true);
        }

        private async Task<string> StockAsync(string command, params string[] arguments)
        {
            var start = new ProcessStartInfo(command)
            {
                UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
            };
            start.Environment["BEETSDIR"] = root.FullName;
            foreach (var argument in arguments)
                start.ArgumentList.Add(argument);
            using var process = new Process { StartInfo = start };
            Assert.True(process.Start());
            try
            {
                var output = process.StandardOutput.ReadToEndAsync(Token);
                var diagnostic = process.StandardError.ReadToEndAsync(Token);
                await process.WaitForExitAsync(Token);
                Assert.True(process.ExitCode == 0, await diagnostic);
                return await output;
            }
            finally
            {
                if (!process.HasExited)
                {
                    process.Kill(entireProcessTree: true);
                    await process.WaitForExitAsync(CancellationToken.None);
                }
            }
        }

        private sealed record NativeReadSetup(string Config, string Catalog, string Music);
    }

    private static T Accepted<T>(Outcome<T> result)
    {
        Assert.True(result is Outcome<T>.Success, result.ToString());
        return ((Outcome<T>.Success)result).Value;
    }
}
