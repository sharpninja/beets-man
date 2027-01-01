using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

/// <summary>Checks standalone tag reads and the owner fence independently of storage.</summary>
/// <remarks>2026-12-31: Run the independent mock and negative controls in the Desktop unit project for TEST-PLAYBACKPROFILE-001#ac-mock-then-bind.</remarks>
public sealed class StandaloneTrackDetailsReadTests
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

        await StandaloneTrackDetailsReadAssertions.VerifyAsync(track, owner,
            context => Task.FromResult<Outcome<TrackTagSnapshot>>(context == owner ? response : denied));
        await Assert.ThrowsAnyAsync<XunitException>(() => StandaloneTrackDetailsReadAssertions.VerifyAsync(track, owner,
            _ => Task.FromResult<Outcome<TrackTagSnapshot>>(new Outcome<TrackTagSnapshot>.DependencyFailure("library-host-unconfigured", true))));
        await Assert.ThrowsAnyAsync<XunitException>(() => StandaloneTrackDetailsReadAssertions.VerifyAsync(track, owner,
            _ => Task.FromResult<Outcome<TrackTagSnapshot>>(response)));
    }
}
