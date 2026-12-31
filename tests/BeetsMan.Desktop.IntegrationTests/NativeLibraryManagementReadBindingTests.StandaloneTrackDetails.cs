using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Host.Contracts.V1;
using Xunit;
using Xunit.Sdk;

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

        await StandaloneTrackDetailsReadContract.VerifyAsync(track, fixture.Context,
            context => fixture.Routes.QueryAsync(query, context, fixture.Token));
    }
}

/// <summary>Checks the standalone tag read and owner fence independently of storage.</summary>
/// <remarks>2026-12-31: Prove the same assertions reject the published failure for TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
public sealed class StandaloneTrackDetailsReadContract
{
    /// <summary>Checks the expected local response and verifies two deliberately wrong responses fail.</summary>
    [Fact]
    public async Task RejectsHostDependencyAndForeignOwnerDisclosure()
    {
        var track = Guid.NewGuid();
        var owner = new RequestContext(Guid.NewGuid(), Guid.NewGuid());
        var response = new Outcome<TrackTagSnapshot>.Success(new(track, 1,
            ImmutableDictionary<string, string>.Empty.Add("title", "Arrival").Add("artist", "Cedar")));
        var denied = new Outcome<TrackTagSnapshot>.Invalid([new("native-standalone-origin-invalid")]);

        await VerifyAsync(track, owner, context => Task.FromResult<Outcome<TrackTagSnapshot>>(context == owner ? response : denied));
        await Assert.ThrowsAnyAsync<XunitException>(() => VerifyAsync(track, owner,
            _ => Task.FromResult<Outcome<TrackTagSnapshot>>(new Outcome<TrackTagSnapshot>.DependencyFailure("library-host-unconfigured", true))));
        await Assert.ThrowsAnyAsync<XunitException>(() => VerifyAsync(track, owner,
            _ => Task.FromResult<Outcome<TrackTagSnapshot>>(response)));
    }

    /// <summary>Verifies the selected recording and ensures a foreign caller receives no catalog tags.</summary>
    internal static async Task VerifyAsync(Guid track, RequestContext owner, Func<RequestContext, Task<Outcome<TrackTagSnapshot>>> read)
    {
        var result = Assert.IsType<Outcome<TrackTagSnapshot>.Success>(await read(owner)).Value;
        Assert.Equal(track, result.TrackId);
        Assert.True(result.CatalogRevision > 0);
        Assert.Equal("Arrival", result.Tags["title"]);
        Assert.Equal("Cedar", result.Tags["artist"]);
        Assert.IsType<Outcome<TrackTagSnapshot>.Invalid>(await read(owner with { OriginInstanceId = Guid.NewGuid() }));
    }
}
