using System.Security.Cryptography;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;
using Xunit;
using JsonSerializer = System.Text.Json.JsonSerializer;
using static BeetsMan.Testing.NativeConfigurationRepairAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class NativeCatalogRepairIntegrationTests
{
    /// <summary>Binds the candidate source proof and its final activation fence to stock beets and the existing repository.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-startup-experience uses exact bytes of included configuration files even when parsed options do not change.</remarks>
    [Fact]
    public async Task SameOwnerConfigurationChoicePreservesBindingAndFencesChangedActivation()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new Fixture();
        await fixture.SeedAsync(retired: false, token, brokenConfiguration: true);
        var candidate = await fixture.ConfigurationCandidateAsync(token);
        var before = fixture.ObserveConfigurationRepair(fixture.Original, open: false);
        using var store = LiteDbDesktopPlaylistStore.Open(fixture.AppStore, false);
        using var configuration = fixture.Configure(store, out var reader);
        var originalBytes = await File.ReadAllBytesAsync(fixture.Original.ConfigPath, token);
        var initial = Assert.IsType<Outcome<NativeLibraryActivation>.DependencyFailure>(await configuration.OpenAsync(token));
        Assert.Equal("native-config-invalid", initial.Code);
        var routes = Routes(configuration);
        var preview = Accepted(await routes.SendAsync(new PreviewNativeConfigurationRepair(candidate.Configuration), fixture.Command(), token));
        Assert.Equal(NativeCatalogRepairTarget.Configuration, preview.Target);
        Assert.Equal((fixture.Original.CatalogPath, fixture.Original.MusicRoot), (preview.Locations.CatalogPath, preview.Locations.MusicRoot));
        Assert.Equal([candidate.Configuration, candidate.Include], preview.Settings.ConfigurationSources);
        Assert.True(NativeReplicaEnrollmentProtocol.IsScopeDigest(preview.ConfigurationFingerprint));
        KeepsOwner(before, fixture.ObserveConfigurationRepair(await fixture.ReadBindingAsync(store, token), open: false));

        var accepted = Accepted(await routes.SendAsync(new CommitNativeCatalogRepair(preview.ReviewId), fixture.Command(), token));
        Assert.Equal(accepted, Accepted(await routes.SendAsync(new CommitNativeCatalogRepair(preview.ReviewId), fixture.Command(), token)));
        Assert.Equal(fixture.Original with { ConfigPath = candidate.Configuration, Revision = fixture.Original.Revision + 1 }, accepted);
        await File.AppendAllTextAsync(candidate.Include, "\n# Changed after approval", token);
        var incomplete = Assert.IsType<Outcome<NativeLibraryActivation>.Conflict>(await routes.SendAsync(
            new RefreshNativeLibraryCatalog(preview.ConfigurationFingerprint), fixture.Command(), token));
        Assert.Equal("native-configuration-repair-stale", incomplete.Code);
        Assert.Null(reader.ActiveNativeLocalCatalogId);

        await File.WriteAllTextAsync(candidate.Include, candidate.IncludeText, token);
        var active = Accepted(await routes.SendAsync(new RefreshNativeLibraryCatalog(preview.ConfigurationFingerprint), fixture.Command(), token));
        Assert.True(active.Active);
        Assert.False(active.RequiresMigration);
        Assert.Equal(accepted, active.Binding);
        Assert.Equal(fixture.Original.LocalCatalogId, reader.ActiveNativeLocalCatalogId);
        Repaired(before, fixture.ObserveConfigurationRepair(accepted, active.Active), candidate.Configuration);
        Assert.Equal(originalBytes, await File.ReadAllBytesAsync(fixture.Original.ConfigPath, token));
        var historic = Assert.IsType<NativeReferenceMigrationReceipt>(Accepted(
            await store.ReadNativeReferenceMigrationReceiptAsync(accepted.ProfileId, accepted.MigrationReviewId!.Value, token)));
        Assert.Equal((fixture.Migration.ReviewDigest, fixture.Migration.BindingRevision), (historic.ReviewDigest, historic.BindingRevision));
    }

    /// <summary>Refuses a changed configuration source or the return of the original configuration while the replacement is under review.</summary>
    [Theory]
    [InlineData(false, "native-catalog-repair-stale")]
    [InlineData(true, "native-configuration-repair-original-available")]
    public async Task ConfigurationCommitRechecksIncludeBytesAndOriginalFailure(bool originalReturns, string reason)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new Fixture();
        await fixture.SeedAsync(retired: false, token, brokenConfiguration: true);
        var candidate = await fixture.ConfigurationCandidateAsync(token);
        var before = fixture.ObserveConfigurationRepair(fixture.Original, open: false);
        using var store = LiteDbDesktopPlaylistStore.Open(fixture.AppStore, false);
        using var configuration = fixture.Configure(store, out var reader);
        var routes = Routes(configuration);
        var preview = Accepted(await routes.SendAsync(new PreviewNativeConfigurationRepair(candidate.Configuration), fixture.Command(), token));
        if (originalReturns)
            await File.WriteAllTextAsync(fixture.Original.ConfigPath, JsonSerializer.Serialize(new
                { directory = fixture.Original.MusicRoot, library = fixture.Original.CatalogPath, plugins = Array.Empty<string>() }), token);
        else
            await File.AppendAllTextAsync(candidate.Include, "\n# Changed before approval", token);
        var rejected = Assert.IsType<Outcome<NativeLibraryBinding>.Conflict>(await routes.SendAsync(
            new CommitNativeCatalogRepair(preview.ReviewId), fixture.Command(), token));
        Assert.Equal(reason, rejected.Code);
        Assert.Null(reader.ActiveNativeLocalCatalogId);
        KeepsOwner(before, fixture.ObserveConfigurationRepair(await fixture.ReadBindingAsync(store, token), open: false));
    }

    /// <summary>Refuses a candidate whose effective included configuration designates a different native catalog.</summary>
    [Fact]
    public async Task ConfigurationChoiceCannotPointToAnotherCatalogThroughAnInclude()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new Fixture();
        await fixture.SeedAsync(retired: false, token, brokenConfiguration: true);
        var candidate = await fixture.ConfigurationCandidateAsync(token);
        await File.WriteAllTextAsync(candidate.Include, JsonSerializer.Serialize(new
            { library = Path.Combine(Path.GetDirectoryName(candidate.Include)!, "unrelated.db") }), token);
        var before = fixture.ObserveConfigurationRepair(fixture.Original, open: false);
        using var store = LiteDbDesktopPlaylistStore.Open(fixture.AppStore, false);
        using var configuration = fixture.Configure(store, out var reader);
        var denied = Assert.IsType<Outcome<NativeCatalogRepairReview>.DependencyFailure>(await Routes(configuration).SendAsync(
            new PreviewNativeConfigurationRepair(candidate.Configuration), fixture.Command(), token));
        Assert.Equal("native-config-catalog-does-not-match", denied.Code);
        Assert.Null(reader.ActiveNativeLocalCatalogId);
        KeepsOwner(before, fixture.ObserveConfigurationRepair(await fixture.ReadBindingAsync(store, token), open: false));
    }

    private sealed partial class Fixture
    {
        internal async Task<(string Configuration, string Include, string IncludeText)> ConfigurationCandidateAsync(CancellationToken token)
        {
            var stage = scratch.CreateSubdirectory("configuration-repair");
            var candidate = Path.Combine(stage.FullName, "chosen.yaml");
            var include = Path.Combine(stage.FullName, "settings.yaml");
            const string includeText = "paths:\n  default: 'approved/$track'\n";
            await File.WriteAllTextAsync(include, includeText, token);
            await File.WriteAllTextAsync(candidate, JsonSerializer.Serialize(new
            {
                directory = Original.MusicRoot, library = Original.CatalogPath, plugins = Array.Empty<string>(), include = new[] { "settings.yaml" }
            }), token);
            return (candidate, include, includeText);
        }

        internal State ObserveConfigurationRepair(NativeLibraryBinding binding, bool open) =>
            new(new(binding.ProfileId, binding.LibraryId, binding.LocalCatalogId, binding.ConfigPath, binding.CatalogPath,
                    binding.MusicRoot, binding.MigrationReviewId, binding.Revision),
                Hash(binding.CatalogPath),
                [.. Directory.EnumerateFiles(binding.MusicRoot).Order(StringComparer.Ordinal).Select(Hash)],
                repairNativeWrites, checked((int)(binding.Revision - Original.Revision)), open);

        private static string Hash(string file) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file)));
    }
}
