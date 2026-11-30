using Xunit;

namespace BeetsMan.Testing;

/// <summary>Checks confirmation of the initiator's validated certificate before control messages can flow.</summary>
/// <remarks>2026-11-29: Keep mutual verification observable on both TLS stacks for TEST-PEERSYNC-001.</remarks>
internal static class DirectPeerTlsReceiptAssertions
{
    internal sealed record Observations(bool Confirmed, bool WrongDigestRejected, bool MissingDigestRejected, bool AnonymousRejected);

    /// <summary>Requires a receipt for the exact certificate and rejects unauthenticated connections.</summary>
    internal static void Verify(Observations observed)
    {
        Assert.True(observed.Confirmed);
        Assert.True(observed.WrongDigestRejected);
        Assert.True(observed.MissingDigestRejected);
        Assert.True(observed.AnonymousRejected);
    }
}
