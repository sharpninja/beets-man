using System.Text.Json;
using BeetsMan.Desktop.Adapters.Configuration;
using BeetsMan.Desktop.NativeFixture;
using BeetsMan.Host.Contracts.V1;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

[Trait("Category", "NativeDesktop")]
public sealed class NativeMetadataSourcesScreenTests
{
    [Theory]
    [InlineData(false, false, 700, 480)]
    [InlineData(false, false, 1007, 680)]
    [InlineData(false, false, 1008, 680)]
    [InlineData(false, false, 1280, 800)]
    [InlineData(false, true, 700, 480)]
    [InlineData(false, true, 1007, 680)]
    [InlineData(false, true, 1008, 680)]
    [InlineData(false, true, 1280, 800)]
    [InlineData(true, false, 700, 480)]
    [InlineData(true, false, 1007, 680)]
    [InlineData(true, false, 1008, 680)]
    [InlineData(true, false, 1280, 800)]
    [InlineData(true, true, 700, 480)]
    [InlineData(true, true, 1007, 680)]
    [InlineData(true, true, 1008, 680)]
    [InlineData(true, true, 1280, 800)]
    public Task MetadataSourcesRetainsDraftAndLocalOwnerAcrossNativeLayout(bool connected, bool dark, int width, int height) =>
        NativeWhitespaceScreenTests.VerifyMetadataSourcesAsync(new(connected, dark, width, height), TestContext.Current.CancellationToken);
}

public sealed partial class NativeWhitespaceScreenTests
{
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

            var saved = await RunAsync("initial", scenario);
            Assert.Equal(saved, await RunAsync("reopened", scenario with { Expected = saved }));
            host?.VerifyRegisteredOwner(library, instance);

            async Task<MetadataSettingsResult> RunAsync(string phase, MetadataSettingsScenario input)
            {
                MetadataSettingsResult? result = null;
                await RunDesktopAsync(root, profile, phase, async remote =>
                {
                    if (input.Expected is null)
                        await remote.Click("SCR01.C01");
                    await remote.OpenAppearance();
                    var control = Path.Combine(root.FullName, phase);
                    var resultPath = await SendMetadataSourcesRequestAsync(control, input, token);
                    result = JsonSerializer.Deserialize<MetadataSettingsResult>(await File.ReadAllTextAsync(resultPath, token));
                    PreserveMetadataSourceResults(control, input, phase, resultPath);
                }, token, host?.Connection, withMetadataSources: true);
                return Assert.IsType<MetadataSettingsResult>(result);
            }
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
