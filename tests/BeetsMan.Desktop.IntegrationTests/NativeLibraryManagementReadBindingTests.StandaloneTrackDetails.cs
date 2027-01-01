using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Tests;
using BeetsMan.Host.Contracts.V1;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class NativeLibraryManagementReadBindingTests
{
    /// <summary>Reads the exact stock track's tags through the route used by standalone Track Details.</summary>
    /// <remarks>2026-12-31: FR-PLAYBACKPROFILE-001#ac-track-details and FR-MEDIAWORKFLOW-001#ac-explicit-provider require a local track to open without a registered Host.</remarks>
    [Fact]
    [Trait("Category", "NativeDesktop")]
    public async Task StandaloneTrackDetailsReadsItsCatalogTagsWithoutHost()
    {
        using var fixture = new StockFixture();
        await fixture.SeedAsync(enableRefresh: true);
        var track = Assert.Single(fixture.Mappings.Values, key => key.EntityKind == NativeEntityKind.Item && key.NativeKey == 101).StableEntityId;
        var query = new GetTrackTags(track);

        await StandaloneTrackDetailsReadAssertions.VerifyAsync(track, fixture.Context,
            context => fixture.Routes.QueryAsync(query, context, fixture.Token));
    }
}
