using BeetsMan.Testing;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

/// <summary>Exercises the receipt confirmation assertions independently of any TLS implementation.</summary>
/// <remarks>2026-11-29: Establish a mock gate for the TEST-PEERSYNC-001 client-certificate confirmation.</remarks>
public sealed class DirectPeerTlsReceiptMockTests
{
    /// <summary>Accepts the scripted confirmation and rejected cases.</summary>
    [Fact]
    public void ReceiptConfirmationMatchesContract() => DirectPeerTlsReceiptAssertions.Verify(Observe());

    /// <summary>Shows that every missing rejection or confirmation fails the assertion.</summary>
    [Theory]
    [InlineData("confirmed")]
    [InlineData("wrong digest")]
    [InlineData("missing digest")]
    [InlineData("anonymous")]
    public void ReceiptConfirmationRejectsWrongObservations(string defect)
    {
        var expected = Observe();
        var rejected = defect switch
        {
            "confirmed" => expected with { Confirmed = false },
            "wrong digest" => expected with { WrongDigestRejected = false },
            "missing digest" => expected with { MissingDigestRejected = false },
            "anonymous" => expected with { AnonymousRejected = false },
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };
        Assert.ThrowsAny<XunitException>(() => DirectPeerTlsReceiptAssertions.Verify(rejected));
    }

    private static DirectPeerTlsReceiptAssertions.Observations Observe()
    {
        var script = new Queue<string>(["open", "digest-mismatch", "no-receipt", "no-client-key"]);
        return new(string.Equals(script.Dequeue(), "open", StringComparison.Ordinal),
            string.Equals(script.Dequeue(), "digest-mismatch", StringComparison.Ordinal),
            string.Equals(script.Dequeue(), "no-receipt", StringComparison.Ordinal),
            string.Equals(script.Dequeue(), "no-client-key", StringComparison.Ordinal));
    }
}
