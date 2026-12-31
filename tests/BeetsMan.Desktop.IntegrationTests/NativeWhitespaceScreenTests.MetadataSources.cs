using System.Text.Json;
using BeetsMan.Desktop.Adapters.Configuration;
using BeetsMan.Desktop.NativeFixture;
using BeetsMan.Host.Contracts.V1;
using Xunit;
using SettingsFixture = BeetsMan.Desktop.NativeFixture.Program;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class NativeWhitespaceScreenTests
{
    /// <summary>Checks Settings ownership and saved state across fresh workspace startups in the shared headless application.</summary>
    /// <remarks>2026-12-30: Keep the Metadata Sources restart check headless for TEST-SETTINGS-002#ac-headless-layout-matrix.</remarks>
    internal static async Task VerifyMetadataSourcesAsync(MetadataSettingsScenario scenario, CancellationToken token)
    {
        var root = Directory.CreateTempSubdirectory("beets-native-metadata-settings-");
        try
        {
            var profile = root.CreateSubdirectory("profile");
            var music = profile.CreateSubdirectory("Music").FullName;
            var storage = JsonBootstrapFile.ResolveDefaults(profile.FullName, music);
            var library = Guid.NewGuid();
            var instance = Guid.NewGuid();
            var registeredMusic = root.CreateSubdirectory("registered-music").FullName;
            var locations = new NativeLibraryLocations(Path.Combine(root.FullName, "registered.yaml"), Path.Combine(root.FullName, "registered.db"),
                registeredMusic);
            if (scenario.Connected)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(storage.SettingsPath)!);
                await File.WriteAllTextAsync(locations.ConfigurationPath, JsonSerializer.Serialize(new
                    { directory = locations.MusicRoot, library = locations.CatalogPath, plugins = Array.Empty<string>() }), token);
            }
            await using var host = scenario.Connected
                ? await StartImportOverrideHostAsync(root, storage, library, instance, locations, token) : null;

            var saved = await RunAsync(scenario);
            Assert.Equal(saved, await RunAsync(scenario with { Expected = saved }));
            host?.VerifyRegisteredOwner(library, instance);

            Task<MetadataSettingsResult> RunAsync(MetadataSettingsScenario input) =>
                RunSettingsHeadlessAsync(storage, host, library, instance,
                    (window, client, headers) => SettingsFixture.ObserveMetadataSettingsAsync(window, input, client, headers, token),
                    token, [SettingsFixture.CreateSettingsMetadataProvider()]);
        }
        finally { await DeleteFixtureAsync(root); }
    }

    private static async Task<string> SendMetadataSourcesRequestAsync(string control, MetadataSettingsScenario input, CancellationToken token)
    {
        await File.WriteAllTextAsync(Path.Combine(control, "metadata-sources.json"), JsonSerializer.Serialize(input), token);
        await File.WriteAllTextAsync(Path.Combine(control, "verify-metadata-sources"), "", token);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromMinutes(3));
        while (!File.Exists(Path.Combine(control, "metadata-sources-verified")))
            await Task.Delay(50, deadline.Token);
        var error = Path.Combine(control, "metadata-sources-error.txt");
        if (File.Exists(error))
            Assert.Fail(await File.ReadAllTextAsync(error, token));
        return Path.Combine(control, "metadata-sources-result.json");
    }

    private static void PreserveMetadataSourceResults(string control, MetadataSettingsScenario input, string phase, string receipt)
    {
        var frameDirectory = Environment.GetEnvironmentVariable(RemoteControlTestApp.FramesDirectoryVariable);
        if (string.IsNullOrWhiteSpace(frameDirectory))
            return;
        var owner = input.Connected ? "connected" : "standalone";
        var theme = input.Dark ? "dark" : "light";
        var path = Path.Combine(frameDirectory, FormattableString.Invariant($"metadata-sources-{owner}-{theme}-{input.Width}x{input.Height}"), phase);
        Directory.CreateDirectory(path);
        foreach (var frame in Directory.EnumerateFiles(control, "metadata-*.png"))
            File.Copy(frame, Path.Combine(path, Path.GetFileName(frame)), overwrite: true);
        File.Copy(receipt, Path.Combine(path, Path.GetFileName(receipt)), overwrite: true);
    }
}
