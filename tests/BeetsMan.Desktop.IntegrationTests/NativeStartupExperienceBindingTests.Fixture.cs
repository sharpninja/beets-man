using System.Security.Cryptography;
using System.Text.Json;
using Avalonia.Styling;
using BeetsMan.Desktop.Adapters.Configuration;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Host.Contracts.V1;
using Xunit;
using static BeetsMan.Testing.NativeLibraryEntryAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class NativeStartupExperienceBindingTests
{
    /// <summary>Stages private native data and supplies independently verified live owner identities.</summary>
    private sealed class StartupFixture : IDisposable
    {
        private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("beets-retained-native-startup-");
        private static readonly Guid Track = Guid.Parse("00000000-0000-0000-0000-000000000031");
        private NativeEntityRecord native = null!;
        internal Guid Origin { get; } = Guid.NewGuid();
        internal StockWorker Worker { get; } = new();
        internal BootstrapSettings Storage { get; private set; } = null!;
        internal NativeLibraryLocations Target { get; private set; } = null!;
        internal NativeLibraryLocations Original { get; private set; } = null!;
        internal NativeLibraryLocations MissingCandidate { get; private set; } = null!;
        internal NativeLibraryLocations MalformedCandidate { get; private set; } = null!;
        private string Media => Path.Combine(Target.MusicRoot, "recording.flac");

        /// <summary>Creates real stock rows and exact archived setting/mapping state before measuring startup effects.</summary>
        /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-startup-experience keeps the old and candidate paths independently observable.</remarks>
        internal async Task SeedAsync(string route, string? recovery, CancellationToken token)
        {
            var music = root.CreateSubdirectory("Music").FullName;
            Storage = JsonBootstrapFile.ResolveDefaults(root.FullName, music);
            var stage = root.CreateSubdirectory("native").FullName;
            var key = new NativeReplicaOperationKey(Primary.Library, Guid.NewGuid(), Origin, Guid.NewGuid());
            Target = new(Path.Combine(stage, "beets.yaml"), NativeReplicaProvisioning.CatalogPath(stage, key, Primary.LocalCatalog), music);
            MissingCandidate = Target with { CatalogPath = Path.Combine(stage, "second-missing.db") };
            MalformedCandidate = Target with { ConfigurationPath = Path.Combine(stage, "invalid-other.yaml") };
            Original = recovery switch
            {
                InvalidConfiguration => Target with { ConfigurationPath = Path.Combine(stage, "invalid.yaml") },
                Unavailable => Target with { CatalogPath = Path.Combine(stage, "missing.db") },
                _ => Target
            };
            await File.WriteAllTextAsync(Target.ConfigurationPath, JsonSerializer.Serialize(new
            {
                directory = music, library = Target.CatalogPath, plugins = Array.Empty<string>()
            }), token);
            await File.WriteAllBytesAsync(Media, [1, 3, 5, 7], token);
            if (recovery == InvalidConfiguration)
            {
                await File.WriteAllTextAsync(MalformedCandidate.ConfigurationPath, "not-valid: [", token);
                await File.WriteAllTextAsync(Original.ConfigurationPath, JsonSerializer.Serialize(new
                {
                    directory = music, library = Target.CatalogPath, include = "missing-configuration.yaml", plugins = Array.Empty<string>()
                }), token);
            }

            var record = new NativeEntityRecord(NativeEntityKind.Item, 31, "Retained startup recording", "Cedar", "", "",
                null, "recording.flac", "Rock", 2026, 1, 1, 12, new string('B', 64), []);
            var baseline = new NativeReplicaProvisioningIntent(1, key, Primary.LocalCatalog, new string('A', 64), 0, stage, Target,
                [new(Track, null, record)]);
            var staged = await NativeCatalogRemovalIntegrationTests.RunAsync(new(NativeWorkerOperation.ProvisionReplicaBaseline, Target,
                Baseline: new(baseline, NativeReplicaProvisioning.ComputeDigest(baseline))), token);
            Assert.True(staged.Status == NativeWorkerStatus.Success, staged.Code);
            var inspected = await NativeCatalogRemovalIntegrationTests.RunAsync(new(NativeWorkerOperation.Inspect, Target), token);
            Assert.True(inspected.Status == NativeWorkerStatus.Success, inspected.Code);
            var snapshot = Assert.IsType<NativeCatalogInspection>(inspected.Inspection);
            native = Assert.Single(snapshot.Items);
            if (route == "setup")
                return;

            var bootstrap = new JsonBootstrapFile(Storage);
            var read = await bootstrap.ReadAsync(token);
            _ = Accepted(await bootstrap.WriteAsync(Storage, read.Stamp, token));
            using var owner = LiteDbDesktopPlaylistStore.Open(Storage.DatabasePath, true);
            var bindings = (INativeLibraryBindingStore)owner;
            var selected = Accepted(await bindings.SaveNativeLibraryBindingAsync(new(owner.StoreId, Primary.Library,
                Primary.LocalCatalog, Original.ConfigurationPath, Original.CatalogPath, music, snapshot.Capabilities.CapabilityDigest, null, 0),
                0, token));
            _ = Accepted(await bindings.SaveNativeEntityKeysAsync(owner.StoreId, selected.Revision, [new(new(Primary.Library,
                NativeEntityKind.Item, Track, Primary.LocalCatalog, native.NativeKey, 1, native.IdentityDigest), null)], token));
            _ = Accepted(await owner.CompleteEmptyNativeReferenceMigrationAsync(new(owner.StoreId, Primary.Library, owner.StoreId, music), token));
        }

        /// <summary>Uses a new store lifetime to verify the active catalog against the stock creation identity and original scope.</summary>
        /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories records the UI's active result against independent persisted evidence.</remarks>
        internal async Task<NativeLibraryBinding> ReadActivatedOwnerAsync(CancellationToken token)
        {
            using var store = LiteDbDesktopPlaylistStore.Open(Storage.DatabasePath, false);
            var bindings = (INativeLibraryBindingStore)store;
            var selected = Assert.IsType<NativeLibraryBinding>(Accepted(await bindings.ReadNativeLibraryBindingAsync(store.StoreId, token)));
            Assert.Equal(Primary.Library, selected.LibraryId);
            Assert.NotEqual(Guid.Empty, selected.LocalCatalogId);
            var map = Assert.Single(Accepted(await bindings.ReadNativeEntityKeysAsync(selected.LibraryId, selected.LocalCatalogId, token)));
            Assert.Equal((native.NativeKey, native.IdentityDigest), (map.NativeKey, map.NativeIdentityDigest));
            return selected;
        }

        internal string[] Fingerprints() => [.. new[]
        {
            Target.CatalogPath, Target.ConfigurationPath, Original.ConfigurationPath, Original.CatalogPath, MalformedCandidate.ConfigurationPath, Media
        }.Distinct(StringComparer.Ordinal).Select(path => File.Exists(path)
            ? Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))) : "absent")];

        public void Dispose() => root.Delete(recursive: true);
    }

    /// <summary>Presents one effective system theme, including when the production window chooses Follow system.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-startup-experience exercises both real Fluent theme variants.</remarks>
    private sealed class FixtureTheme : IDisposable
    {
        private readonly RemoteControlTestApp application = Assert.IsType<RemoteControlTestApp>(Avalonia.Application.Current);
        private readonly ThemeVariant? previous;

        internal FixtureTheme(ThemeVariant requested)
        {
            previous = application.RequestedThemeVariant;
            application.RequestedThemeVariant = requested;
        }

        public void Dispose() => application.RequestedThemeVariant = previous;
    }

    /// <summary>Records the actual operating-system browser and picker requests at the terminal desktop boundary.</summary>
    private sealed class DesktopTerminal
    {
        internal List<Uri> Browser { get; } = [];
        internal string? SelectedFile { get; set; }
        internal TaskCompletionSource LinkClicked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal Task<bool> LaunchUriAsync(Uri uri)
        {
            Browser.Add(uri);
            LinkClicked.TrySetResult();
            return Task.FromResult(true);
        }

        internal Task<string?> PickFileAsync(string title)
        {
            Assert.Contains(title, new[] { "Locate your beets catalog", "Choose configuration" });
            var chosen = Assert.IsType<string>(SelectedFile);
            SelectedFile = null;
            return Task.FromResult<string?>(chosen);
        }
    }
}
