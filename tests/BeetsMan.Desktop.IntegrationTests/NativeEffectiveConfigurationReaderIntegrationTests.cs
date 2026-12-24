using System.Security.Cryptography;
using System.Text.Json;
using BeetsMan.Host.Contracts.V1;
using Xunit;
using YamlDotNet.Serialization;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed class NativeEffectiveConfigurationReaderIntegrationTests
{
    private const string UnrelatedValue = "unrelated-provider-value-fixture";

    /// <summary>Reads independent layered profiles through the installed stock worker while preserving actual catalog, configuration and audio bytes.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-effective-config and TEST-NATIVELIBRARY-001#ac-mock-then-bind bind the approved include, owner scope, import and provider observations.</remarks>
    /// <remarks>2026-12-24: FR-NATIVELIBRARY-001#ac-effective-config verifies identical effective settings and read-only behavior for JSON and block YAML profiles.</remarks>
    [Theory]
    [InlineData(false, "ordinary", null, false)]
    [InlineData(true, "ordinary", null, false)]
    [InlineData(false, "shared-descendant", null, false)]
    [InlineData(false, "cycle", "native-config-include-cycle", false)]
    [InlineData(false, "missing", "native-config-include-unavailable", false)]
    [InlineData(false, "malformed", "native-config-include-invalid", false)]
    [InlineData(true, "wrong-root", "native-music-root-does-not-match", false)]
    [InlineData(false, "ordinary", null, true)]
    [InlineData(true, "ordinary", null, true)]
    [InlineData(false, "shared-descendant", null, true)]
    [InlineData(false, "cycle", "native-config-include-cycle", true)]
    [InlineData(false, "missing", "native-config-include-unavailable", true)]
    [InlineData(false, "malformed", "native-config-include-invalid", true)]
    [InlineData(true, "wrong-root", "native-music-root-does-not-match", true)]
    [Trait("Category", "NativeDesktop")]
    public async Task StockReaderClosesNestedSourcesBeforeOpeningTheOwner(bool registeredProfile, string scenario, string? error, bool blockYaml)
    {
        var token = TestContext.Current.CancellationToken;
        var serializer = blockYaml ? new SerializerBuilder().Build() : null;
        var fixture = Directory.CreateTempSubdirectory("beets-effective-config-reader-");
        try
        {
            var profile = fixture.CreateSubdirectory(registeredProfile ? "registered-profile" : "local-profile");
            var music = profile.CreateSubdirectory("music").FullName;
            var native = profile.CreateSubdirectory("native").FullName;
            var main = Path.Combine(profile.FullName, "profile.yaml");
            var operation = new NativeReplicaOperationKey(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            var catalog = Guid.NewGuid();
            var locations = new NativeLibraryLocations(main, NativeReplicaProvisioning.CatalogPath(native, operation, catalog), music);
            await File.WriteAllBytesAsync(Path.Combine(music, "existing.flac"), [11, 21, 31], token);
            await WriteProfileAsync(main, new { directory = music, library = locations.CatalogPath }, serializer, token);
            var original = new NativeEntityRecord(NativeEntityKind.Item, 1, "Existing", "Artist", string.Empty, string.Empty,
                null, "existing.flac", "Jazz", 2025, 1, 1, 30, new string('A', 64), []);
            var intent = new NativeReplicaProvisioningIntent(1, operation, catalog, new string('B', 64), 0, native, locations,
                [new(Guid.NewGuid(), null, original)]);
            var initial = await NativeCatalogRemovalIntegrationTests.RunAsync(new(NativeWorkerOperation.ProvisionReplicaBaseline, locations,
                Baseline: new(intent, NativeReplicaProvisioning.ComputeDigest(intent))), token);
            Assert.True(initial.Status == NativeWorkerStatus.Success, initial.Code);

            var expected = await WriteLayersAsync(profile, locations, registeredProfile, scenario, serializer, token);
            var before = await FingerprintsAsync(profile.FullName, token);
            var inspected = await NativeCatalogRemovalIntegrationTests.RunAsync(new(NativeWorkerOperation.Inspect, locations), token);
            if (error is not null)
            {
                Assert.Null(inspected.Inspection);
                Assert.Equal(error, inspected.Code);
                Assert.Equal(error == "native-music-root-does-not-match" ? NativeWorkerStatus.Invalid : NativeWorkerStatus.Unavailable, inspected.Status);
            }
            else
            {
                Assert.True(inspected.Status == NativeWorkerStatus.Success, inspected.Code);
                var snapshot = Assert.IsType<NativeCatalogInspection>(inspected.Inspection);
                var configured = snapshot.Options;
                Assert.Equal(expected, configured.IncludedConfigurationPaths);
                Assert.Equal(music, configured.MusicRoot);
                Assert.Equal(registeredProfile ? "inplace" : "copy", configured.ImportMode);
                Assert.Equal(registeredProfile ? "embedded" : "discogs,musicbrainz", configured.MetadataProvider);
                Assert.Equal([new NativePathRule("default", scenario == "shared-descendant" ? "deep/$title" : registeredProfile ? "host/$title" : "desktop/$title"),
                    new("singleton", "singles/$title"), new("comp", "compilations/$album/$title")], configured.PathRules);
                Assert.Equal(("existing.flac", "Existing"), (Assert.Single(snapshot.Items).RelativeAudioPath, snapshot.Items[0].Title));
                Assert.DoesNotContain(UnrelatedValue, JsonSerializer.Serialize(inspected, NativeWorkerJson.Default.NativeWorkerReply), StringComparison.Ordinal);
            }
            Assert.Equal(before, await FingerprintsAsync(profile.FullName, token));
        }
        finally { fixture.Delete(recursive: true); }
    }

    /// <summary>Declares relative nested sources plus later siblings whose effective import and provider settings differ by owner.</summary>
    /// <remarks>2026-12-05: TEST-NATIVELIBRARY-001#ac-mock-then-bind retains declared precedence and observes ordinary stock copy-before-link behavior.</remarks>
    private static async Task<string[]> WriteLayersAsync(DirectoryInfo profile, NativeLibraryLocations locations, bool registered, string scenario,
        ISerializer? serializer, CancellationToken token)
    {
        var config = profile.CreateSubdirectory("conf");
        var nested = config.CreateSubdirectory("nested");
        var rootFile = locations.ConfigurationPath;
        var pathsFile = Path.Combine(config.FullName, "paths.yaml");
        var nestedFile = Path.Combine(nested.FullName, "rules.yaml");
        var providerFile = Path.Combine(profile.FullName, "provider.yaml");
        await WriteProfileAsync(rootFile, new
        {
            directory = "music", library = locations.CatalogPath, include = new[] { "conf/paths.yaml", "provider.yaml" },
            paths = new { @default = "root/$title", comp = "compilations/$album/$title" },
            import = new { copy = true, autotag = true }, plugins = new[] { "musicbrainz" }
        }, serializer, token);
        await WriteProfileAsync(pathsFile, new { include = new[] { "nested/rules.yaml" }, paths = new { singleton = "singles/$title" } }, serializer, token);
        object include = scenario switch
        {
            "cycle" => new[] { "../../profile.yaml" },
            "missing" => new[] { "missing.yaml" },
            "malformed" => new[] { 17 },
            _ => Array.Empty<string>()
        };
        await WriteProfileAsync(nestedFile, new { include, paths = new { @default = "deep/$title" } }, serializer, token);
        var provider = new Dictionary<string, object>
        {
            ["paths"] = new { @default = registered ? "host/$title" : "desktop/$title" },
            ["plugins"] = "musicbrainz discogs",
            ["import"] = new { copy = !registered, link = !registered, autotag = !registered },
            ["unrelated"] = new { token = UnrelatedValue }
        };
        if (scenario == "wrong-root")
            provider["directory"] = profile.CreateSubdirectory("wrong-owner").FullName;
        if (scenario == "shared-descendant")
            provider["include"] = new[] { "conf/nested/rules.yaml" };
        await WriteProfileAsync(providerFile, provider, serializer, token);
        return scenario == "shared-descendant" ? [rootFile, pathsFile, nestedFile, providerFile, nestedFile] : [rootFile, pathsFile, nestedFile, providerFile];
    }

    private static Task WriteProfileAsync(string path, object value, ISerializer? serializer, CancellationToken token) =>
        File.WriteAllTextAsync(path, serializer is null ? JsonSerializer.Serialize(value) : serializer.Serialize(value), token);

    /// <summary>Verifies all owning fixture files rather than relying on worker aggregate success.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-native-readonly-open preserves native, profile and media content on each successful or rejected read.</remarks>
    private static async Task<string[]> FingerprintsAsync(string root, CancellationToken token)
    {
        var fingerprints = new List<string>();
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            var digest = SHA256.HashData(await File.ReadAllBytesAsync(file, token));
            fingerprints.Add($"{Path.GetRelativePath(root, file)}:{Convert.ToHexString(digest)}");
        }
        return fingerprints.ToArray();
    }
}
