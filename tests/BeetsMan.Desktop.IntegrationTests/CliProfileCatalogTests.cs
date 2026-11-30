using System.Collections.Immutable;
using BeetsMan.Desktop.Adapters.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Playback;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Verifies that Playback Settings can rediscover local CLI profiles after a restart.</summary>
/// <remarks>2026-11-26: Cover the saved profile selection in SCR19 for FR-CLI-001#ac-profiles and ac-switch.</remarks>
public sealed class CliProfileCatalogTests
{
    private static readonly Guid Studio = new("d6150000-0000-0000-0000-000000000001");
    private static readonly Guid Legacy = new("d6150000-0000-0000-0000-000000000002");

    /// <summary>Lists stable identities, acknowledges a stored name, and falls back for legacy profiles.</summary>
    /// <remarks>2026-11-26: Reject an omitted profile or an invented legacy name.</remarks>
    [Theory]
    [InlineData("correct", null)]
    [InlineData("omit saved", "retain all readable profiles")]
    [InlineData("wrong legacy name", "derive the name from the legacy executable")]
    [InlineData("production", null)]
    [Trait("Category", "Integration")]
    public async Task CatalogRecoversOldAndNewProfiles(string fixture, string? rejected)
    {
        async Task Check()
        {
            var view = fixture == "production" ? await ReadSavedProfilesAsync() :
                new Observation(fixture == "omit saved" ? [(Legacy, 1, "legacy-player")] :
                    [(Legacy, 1, fixture == "wrong legacy name" ? "Generic CLI" : "legacy-player"), (Studio, 2, "Studio CLI")], 1);
            Assert.True(view.Profiles.Select(profile => profile.Id).SequenceEqual([Legacy, Studio]), "The catalog must retain all readable profiles.");
            Assert.True(view.Profiles[0].Name == "legacy-player", "The catalog must derive the name from the legacy executable.");
            Assert.Equal((Studio, 2L, "Studio CLI"), view.Profiles[1]);
            Assert.Equal(1, view.Unreadable);
        }

        if (rejected is null)
            await Check();
        else
            Assert.Contains(rejected, (await Assert.ThrowsAnyAsync<XunitException>(Check)).Message, StringComparison.Ordinal);
    }

    /// <summary>Reopens actual saved and legacy profile documents through the registered query.</summary>
    /// <remarks>2026-11-26: Bind the FR-CLI-001#ac-profiles catalog assertions to bounded YAML storage.</remarks>
    private static async Task<Observation> ReadSavedProfilesAsync()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("beets-cli-catalog-");
        try
        {
            var settings = Path.Combine(root.FullName, "appsettings.json");
            var writer = new YamlCliProfileStore(settings);
            CliProfileDraft Draft(Guid id, string executable) => new(id, 0, 1, CliInvocationMode.Session,
                Path.Combine(root.FullName, executable), [], PlaybackCapabilities.Transport, TimeSpan.FromSeconds(2),
                [new(CliPlaybackAction.Play, [], "play"), new(CliPlaybackAction.Pause, [], "pause"), new(CliPlaybackAction.Stop, [], "stop")],
                new("state", ImmutableDictionary<string, TransportStatus>.Empty.Add("playing", TransportStatus.Playing)
                    .Add("paused", TransportStatus.Paused).Add("stopped", TransportStatus.Stopped)));
            Assert.IsType<Outcome<CliProfileReceipt>.Success>(await writer.SaveAsync(Draft(Legacy, "legacy-player"), 0, token));
            var studio = Draft(Studio, "studio-player");
            Assert.IsType<Outcome<CliProfileReceipt>.Success>(await writer.SaveAsync(studio, 0, token));
            Assert.IsType<Outcome<CliProfileReceipt>.Success>(
                await writer.SaveAsync(studio with { Revision = 1, DisplayName = "Studio CLI" }, 1, token));
            var profiles = Path.Combine(root.FullName, "playback-profiles");
            await File.WriteAllTextAsync(Path.Combine(profiles, "d6150000-0000-0000-0000-000000000003.yaml"), ":", token);
            await File.WriteAllTextAsync(Path.Combine(profiles, "notes.yaml"), ":", token);
            var dispatcher = new CliProfileHandlers(new YamlCliProfileStore(settings)).Register(new RequestDispatcher.Builder()).Build();
            var outcome = await dispatcher.QueryAsync(new ListCliProfiles(), new(Guid.NewGuid(), null), token);
            var catalog = Assert.IsType<Outcome<CliProfileCatalog>.Success>(outcome).Value;
            return new([.. catalog.Profiles.Select(profile => (profile.ProfileId, profile.Revision, profile.DisplayName))], catalog.UnreadableCount);
        }
        finally { root.Delete(recursive: true); }
    }

    private sealed record Observation(ImmutableArray<(Guid Id, long Revision, string Name)> Profiles, int Unreadable);
}
