using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

/// <summary>Verifies acceptance assertions against scripted identity and key-store responses.</summary>
/// <remarks>2026-11-29: Run the TEST-PEERSYNC-001 identity-lifetime mock gate before production binding.</remarks>
public sealed class DirectPeerIdentityMockTests
{
    /// <summary>Checks the expected responses to provision, reopen, missing-key, and replaced-key commands.</summary>
    [Fact]
    public void IdentityLifetime_MatchesContract() => DirectPeerIdentityAssertions.Verify(Observe());

    /// <summary>Rejects each invalid identity and key-store observation.</summary>
    [Theory]
    [InlineData("ephemeral key")]
    [InlineData("new identity on reopen")]
    [InlineData("key missing opens session")]
    [InlineData("replacement key opens session")]
    [InlineData("saved pin overwritten")]
    [InlineData("silently recreates key")]
    public void IdentityAssertionsRejectInvalidObservations(string defect)
    {
        var expected = Observe();
        var changed = defect switch
        {
            "ephemeral key" => expected with { FirstKeyPersisted = false },
            "new identity on reopen" => expected with { SameIdentityAfterReopen = false },
            "key missing opens session" => expected with { MissingKeyFailsClosed = false },
            "replacement key opens session" => expected with { ChangedKeyFailsClosed = false },
            "saved pin overwritten" => expected with { KeepsSavedPin = false },
            "silently recreates key" => expected with { MissingOrChangedNeverCreatesKey = false },
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };
        Assert.ThrowsAny<XunitException>(() => DirectPeerIdentityAssertions.Verify(changed));
    }

    private static DirectPeerIdentityAssertions.Observations Observe()
    {
        var script = new Queue<(string Command, string Identity, int CreateAttempts)>(new[]
        {
            ("provision", "desktop:1/key:1", 1), ("restart", "desktop:1/key:1", 0), ("missing", "unavailable", 0),
            ("changed", "identity-mismatch", 0), ("read saved pin", "desktop:1/key:1", 0)
        });
        var created = script.Dequeue();
        var reopened = script.Dequeue();
        var missing = script.Dequeue();
        var changed = script.Dequeue();
        var after = script.Dequeue();
        return new(created == ("provision", "desktop:1/key:1", 1), reopened == ("restart", created.Identity, 0),
            missing == ("missing", "unavailable", 0), changed == ("changed", "identity-mismatch", 0), after == ("read saved pin", created.Identity, 0),
            missing.CreateAttempts == 0 && changed.CreateAttempts == 0);
    }
}
