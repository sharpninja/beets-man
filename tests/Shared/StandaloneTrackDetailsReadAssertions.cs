using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using Xunit;

namespace BeetsMan.Desktop.Tests;

/// <summary>Checks the exact catalog response and origin fence for standalone Track Details.</summary>
/// <remarks>2026-12-31: Share one assertion path between the unit oracle and native binding for TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
internal static class StandaloneTrackDetailsReadAssertions
{
    /// <summary>Verifies the selected recording and ensures a foreign caller receives no catalog tags.</summary>
    internal static async Task VerifyAsync(Guid track, RequestContext owner, Func<RequestContext, Task<Outcome<TrackTagSnapshot>>> read)
    {
        var result = Assert.IsType<Outcome<TrackTagSnapshot>.Success>(await read(owner).ConfigureAwait(false)).Value;
        Assert.Equal(track, result.TrackId);
        Assert.True(result.CatalogRevision > 0);
        Assert.Equal("Arrival", result.Tags["title"]);
        Assert.Equal("Cedar", result.Tags["artist"]);
        Assert.IsType<Outcome<TrackTagSnapshot>.Invalid>(
            await read(owner with { OriginInstanceId = Guid.NewGuid() }).ConfigureAwait(false));
    }
}
