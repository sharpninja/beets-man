using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using BeetsMan.Desktop.Adapters.Configuration;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Desktop.NativeFixture;
using BeetsMan.Host.Adapters.Persistence;
using BeetsMan.Host.Api;
using BeetsMan.Host.Bootstrap;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Host.Tests;
using LiteDB;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;
using JsonSerializer = System.Text.Json.JsonSerializer;
using SettingsFixture = BeetsMan.Desktop.NativeFixture.Program;

namespace BeetsMan.Desktop.IntegrationTests;

[Trait("Category", "NativeDesktop")]
public sealed class NativeSettingsOwnershipScreenTests
{
    /// <summary>Groups Library import and Metadata Sources ownership checks in one native app per workspace.</summary>
    /// <remarks>2026-12-30: Keep the full layout and restart checks headless for TEST-SETTINGS-002#ac-headless-layout-matrix.</remarks>
    [Theory]
    [InlineData(false, false, 700, 480)]
    [InlineData(true, true, 1280, 800)]
    public Task NativeOwnershipSettingsShareDesktopProcess(bool connected, bool dark, int width, int height) =>
        NativeWhitespaceScreenTests.VerifyLibraryOverrideAsync(connected, dark, width, height, TestContext.Current.CancellationToken);
}

public sealed partial class NativeWhitespaceScreenTests
{
    internal static async Task VerifyLibraryOverrideAsync(bool connected, bool dark, int width, int height, CancellationToken token, bool headless = false)
    {
        var root = Directory.CreateTempSubdirectory("beets-native-import-live-");
        try
        {
            var profile = root.CreateSubdirectory("profile");
            var music = profile.CreateSubdirectory("Music").FullName;
            var storage = JsonBootstrapFile.ResolveDefaults(profile.FullName, music);
            var profilePath = OperatingSystem.IsWindows() ? storage.SettingsPath.ToUpperInvariant() : storage.SettingsPath;
            var library = connected ? Guid.NewGuid() : new Guid(SHA256.HashData(Encoding.UTF8.GetBytes($"Beets Man local library/{profilePath}")).AsSpan(0, 16));
            var instance = Guid.NewGuid();
            var owned = await CreateNativeLocationAsync(root.CreateSubdirectory("owned"), music, library, token);
            var other = await CreateNativeLocationAsync(root.CreateSubdirectory("unrelated"), root.CreateSubdirectory("other-music").FullName, Guid.NewGuid(), token);
            var file = new JsonBootstrapFile(storage);
            var defaults = await file.ReadAsync(token);
            _ = ImportOverrideAccepted(await file.WriteAsync(storage, defaults.Stamp, token));
            Guid profileId;
            using (var store = LiteDbDesktopPlaylistStore.Open(storage.DatabasePath, true))
            {
                profileId = store.StoreId;
                var bindings = (INativeLibraryBindingStore)store;
                _ = await SaveNativeOwnerAsync(bindings, profileId, library, owned, token);
            }

            await using var host = connected ? await StartImportOverrideHostAsync(root, storage, library, instance, other.Location, token) : null;
            var protectedPaths = new[] { owned.Location.ConfigurationPath, owned.Location.CatalogPath,
                Path.Combine(owned.Location.MusicRoot, "retained-cover.jpg"), Path.Combine(owned.Location.MusicRoot, "retained.flac"),
                other.Location.ConfigurationPath, other.Location.CatalogPath,
                Path.Combine(other.Location.MusicRoot, "retained-cover.jpg"), Path.Combine(other.Location.MusicRoot, "retained.flac") };
            var before = protectedPaths.Select(FileDigest).ToArray();

            var scenario = new NativeImportOverrideScenario(profileId, library, owned.CatalogId, owned.Location.CatalogPath,
                connected, dark, width, height, Expected: null);
            if (headless)
            {
                var applied = await RunHeadlessAsync(scenario);
                Assert.Equal(1, applied.Stamp.OverrideRevision);
                Assert.Equal(applied, await RunHeadlessAsync(scenario with { Expected = applied }));
            }
            else
            {
                var metadata = new MetadataSettingsScenario(connected, dark, width, height);
                await RunDesktopAsync(root, profile, "ownership", async remote =>
                {
                    await remote.OpenAppearance();
                    var control = Path.Combine(root.FullName, "ownership");
                    var applied = await VerifyNativeImportAsync(control);
                    Assert.Equal(1, applied.Stamp.OverrideRevision);
                    await remote.Click("Settings.Back");
                    await remote.OpenAppearance();
                    var metadataReceipt = await SendMetadataSourcesRequestAsync(control, metadata, token);
                    var metadataState = Assert.IsType<MetadataSettingsResult>(
                        JsonSerializer.Deserialize<MetadataSettingsResult>(await File.ReadAllTextAsync(metadataReceipt, token)));
                    PreserveMetadataSourceResults(control, metadata, "initial", metadataReceipt);
                    var evidence = Environment.GetEnvironmentVariable(RemoteControlTestApp.FramesDirectoryVariable);
                    if (!string.IsNullOrWhiteSpace(evidence))
                    {
                        Directory.CreateDirectory(evidence);
                        var role = connected ? "operator" : "standalone";
                        await File.WriteAllTextAsync(Path.Combine(evidence, $"settings-ownership-session-{role}.json"),
                            JsonSerializer.Serialize(new { remote.ProcessId, Connected = connected, Width = width, Height = height,
                                LibraryOverrideRevision = applied.Stamp.OverrideRevision, MetadataSourcesRevision = metadataState.Revision,
                                Checks = new[] { "Library.ImportOverride", "MetadataSources" } }), token);
                    }
                }, token, host?.Connection, withMetadataSources: true);
            }
            Assert.Equal(before, protectedPaths.Select(FileDigest));
            host?.VerifyRegisteredOwner(library, instance);

            Task<NativeImportOverrideState> RunHeadlessAsync(NativeImportOverrideScenario input) =>
                RunSettingsHeadlessAsync(storage, host, library, instance,
                    (window, client, headers) => SettingsFixture.ObserveNativeImportOverrideAsync(window, input, client, headers, token),
                    token);

            async Task<NativeImportOverrideState> VerifyNativeImportAsync(string control)
            {
                await File.WriteAllTextAsync(Path.Combine(control, "native-import-override.json"), JsonSerializer.Serialize(scenario), token);
                await File.WriteAllTextAsync(Path.Combine(control, "verify-native-import-override"), string.Empty, token);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromMinutes(3));
                while (!File.Exists(Path.Combine(control, "native-import-override-verified")))
                    await Task.Delay(50, deadline.Token);
                var error = Path.Combine(control, "native-import-override-error.txt");
                if (File.Exists(error))
                    Assert.Fail(await File.ReadAllTextAsync(error, token));
                var raw = await File.ReadAllTextAsync(Path.Combine(control, "native-import-override-result.json"), token);
                return Assert.IsType<NativeImportOverrideState>(JsonSerializer.Deserialize<NativeImportOverrideState>(raw));
            }
        }
        finally { await DeleteFixtureAsync(root); }
    }

    private static async Task<NativeImportFixtureOwner> CreateNativeLocationAsync(DirectoryInfo root, string music, Guid library, CancellationToken token)
    {
        var catalog = Guid.NewGuid();
        var key = new NativeReplicaOperationKey(library, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var locations = new NativeLibraryLocations(Path.Combine(root.FullName, "beets.yaml"),
            NativeReplicaProvisioning.CatalogPath(root.FullName, key, catalog), music);
        await File.WriteAllTextAsync(locations.ConfigurationPath, JsonSerializer.Serialize(new
        {
            directory = music,
            library = locations.CatalogPath,
            plugins = Array.Empty<string>(),
            art_filename = "retained-cover",
            @import = new { copy = true, write = false }
        }), token);
        await File.WriteAllBytesAsync(Path.Combine(music, "retained-cover.jpg"), [0xff, 0xd8, 0xff, 0xd9], token);
        await File.WriteAllBytesAsync(Path.Combine(music, "retained.flac"), "fLaC"u8.ToArray(), token);
        var track = new NativeReplicaBaselineEntry(Guid.NewGuid(), null, new(NativeEntityKind.Item, 1, "Existing", "Owner",
            "", "", null, "retained.flac", "Rock", 2024, 1, 1, 90, new string('B', 64), []));
        var intent = new NativeReplicaProvisioningIntent(1, key, catalog, new string('A', 64), 0, root.FullName, locations, [track]);
        var prepared = await NativeCatalogRemovalIntegrationTests.RunAsync(new(NativeWorkerOperation.ProvisionReplicaBaseline, locations,
            Baseline: new(intent, NativeReplicaProvisioning.ComputeDigest(intent))), token);
        Assert.True(prepared.Status == NativeWorkerStatus.Success, prepared.Code);
        var observed = await NativeCatalogRemovalIntegrationTests.RunAsync(new(NativeWorkerOperation.Inspect, locations), token);
        Assert.True(observed.Status == NativeWorkerStatus.Success, observed.Code);
        return new(catalog, locations, Assert.IsType<NativeCatalogInspection>(observed.Inspection).Capabilities.CapabilityDigest,
            Assert.IsType<NativeReplicaBaselineReadback>(prepared.Baseline).Records.Single());
    }

    private static async Task<NativeLibraryBinding> SaveNativeOwnerAsync(INativeLibraryBindingStore store, Guid profileId, Guid library,
        NativeImportFixtureOwner fixture, CancellationToken token)
    {
        var location = fixture.Location;
        var owner = ImportOverrideAccepted(await store.SaveNativeLibraryBindingAsync(new(profileId, library, fixture.CatalogId,
            location.ConfigurationPath, location.CatalogPath, location.MusicRoot, fixture.Capability, null, 0), 0, token));
        var item = fixture.Track;
        _ = ImportOverrideAccepted(await store.SaveNativeEntityKeysAsync(profileId, owner.Revision,
            [new(new(library, item.Kind, item.StableEntityId, fixture.CatalogId, item.NativeKey, 1, item.IdentityDigest), null)], token));
        return owner;
    }

    private static async Task<NativeImportHost> StartImportOverrideHostAsync(DirectoryInfo root, BootstrapSettings storage, Guid library,
        Guid instance, NativeLibraryLocations other, CancellationToken token)
    {
        var hostDatabase = Path.Combine(root.FullName, "host.db");
        using (LiteDbHostPlaylistStore.Open(hostDatabase, true)) { }
        using (var catalog = new LiteDatabase(hostDatabase))
            catalog.GetCollection<BsonDocument>("registered_instances").Insert(new BsonDocument
                { ["_id"] = instance, ["LibraryId"] = library, ["Role"] = "Desktop", ["Status"] = "Active" });
        var certificate = LoopbackHttpsFixture.CreateCertificate();
        var certificatePath = Path.Combine(root.FullName, "native-override-host.cer");
        await File.WriteAllBytesAsync(certificatePath, certificate.Export(X509ContentType.Cert), token);
        var credential = new NativeHostCredential(library, instance);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(listener => listener.Listen(IPAddress.Loopback, 0,
            endpoint => endpoint.UseHttps(certificate)));
        var beet = Environment.GetEnvironmentVariable("BEETSMAN_TEST_BEETS") ?? "/usr/bin/beet";
        var options = new LibraryHostOptions(library, hostDatabase, other.MusicRoot, Path.Combine(root.FullName, "stage"),
            Path.Combine(root.FullName, "work"), [], Beets: new(beet, other.CatalogPath, ConfigurationPath: other.ConfigurationPath));
        var host = LibraryHostStartup.Build(builder, options, credential, credential, credential);
        try
        {
            await host.StartAsync(token);
            var registered = new DesktopHostProfile(new Uri(host.Urls.Single()), library, instance, "beets-test/native-import-override", []);
            await File.WriteAllTextAsync(Path.Combine(Path.GetDirectoryName(storage.SettingsPath)!, DesktopHostProfile.FileName),
                JsonSerializer.Serialize(registered, new JsonSerializerOptions(JsonSerializerDefaults.Web)), token);
            return new(host, certificate, certificatePath, credential.TokenValue, hostDatabase);
        }
        catch
        {
            await host.DisposeAsync();
            certificate.Dispose();
            throw;
        }
    }

    private static string FileDigest(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static T ImportOverrideAccepted<T>(Outcome<T> outcome) => Assert.IsType<Outcome<T>.Success>(outcome).Value;

    private sealed record NativeImportFixtureOwner(Guid CatalogId, NativeLibraryLocations Location, string Capability,
        NativeReplicaBaselineMapping Track);

    private sealed class NativeImportHost(WebApplication app, X509Certificate2 certificate, string certificatePath, string token, string database) : IAsyncDisposable
    {
        internal NativeHostConnection Connection { get; } = new(certificatePath, token);

        /// <summary>Uses the same disposable host and authenticated registration for the headless layout fixture.</summary>
        /// <remarks>2026-12-29: Keep owner checks identical for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
        internal DesktopHostBinding Bind(Guid library, Guid instance) =>
            new(new Uri(app.Urls.Single()), new HttpClient(LoopbackHttpsFixture.CreateClientHandler(certificate)),
                new SettingsHostCredential(library, instance, token));

        internal void VerifyRegisteredOwner(Guid library, Guid instance)
        {
            using var readback = new LiteDatabase(new ConnectionString { Filename = database, Connection = ConnectionType.Shared, ReadOnly = true });
            var owner = Assert.Single(readback.GetCollection<BsonDocument>("registered_instances").FindAll());
            Assert.Equal(instance, owner["_id"].AsGuid);
            Assert.Equal(library, owner["LibraryId"].AsGuid);
            Assert.Equal("Active", owner["Status"].AsString);
        }

        public async ValueTask DisposeAsync()
        {
            await app.DisposeAsync();
            certificate.Dispose();
        }
    }
}
