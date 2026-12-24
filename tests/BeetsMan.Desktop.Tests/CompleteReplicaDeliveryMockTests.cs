using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.CompleteReplicaDeliveryAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Exercises independently authored receipts and deliberate transport and owning-store errors.</summary>
public sealed class CompleteReplicaDeliveryMockTests
{
    /// <summary>Preserves the native app-record cursor when the author clock contains unrelated revisions.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("delivery positions matched the authored catalog revisions in order")]
    [InlineData("every receipt belonged to the exact approved scope")]
    [InlineData("retry kept one durable receipt for each effect")]
    public void AuthoredCatalogPositionsCanSkipUnrelatedRevisions(string? rejected)
    {
        var scope = new Scope(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "direct-app-records");
        var favorite = new Effect(Guid.NewGuid(), Guid.NewGuid());
        var playlist = new Effect(Guid.NewGuid(), Guid.NewGuid());
        var first = new Receipt(scope, 51, favorite, true);
        var second = new Receipt(scope, 59, playlist, true);
        var original = new Observation(47, 59, [first, second], [first, second]);
        var observed = rejected switch
        {
            "delivery positions matched the authored catalog revisions in order" => original with { ReceivedInOrder = [second, first] },
            "every receipt belonged to the exact approved scope" => original with
                { ReceivedInOrder = [first, second with { Scope = scope with { Snapshot = Guid.NewGuid() } }] },
            "retry kept one durable receipt for each effect" => original with { AfterRetry = [first, second, second] },
            _ => original
        };

        if (rejected is null)
        {
            VerifyAuthoredPositions(observed, scope, 47, [(51, favorite), (59, playlist)]);
            return;
        }

        var error = Assert.ThrowsAny<XunitException>(() => VerifyAuthoredPositions(observed, scope, 47, [(51, favorite), (59, playlist)]));
        Assert.Contains(rejected, error.Message, StringComparison.Ordinal);
    }

    /// <summary>Proves exact per-lane order and ownership on both approved replica routes.</summary>
    /// <param name="lane">The protocol lane whose original order was observed.</param>
    /// <param name="rejected">A fixture defect and the assertion expected to reject it.</param>
    [Theory]
    [InlineData("direct-native-edit", null)]
    [InlineData("registered-host-feed", null)]
    [InlineData("direct-native-edit", "cursor advanced through the exact accepted positions")]
    [InlineData("direct-native-edit", "delivery positions were contiguous and observed in order")]
    [InlineData("registered-host-feed", "every receipt belonged to the exact approved scope")]
    [InlineData("direct-native-edit", "each exact author operation reached its approved entity in order")]
    [InlineData("registered-host-feed", "local owning evidence was present before acknowledgment")]
    [InlineData("direct-native-edit", "retry kept one durable receipt for each effect")]
    public void CompleteCopiesReplayListenerAndCatalogEffectsFromObservedPositions(string lane, string? rejected)
    {
        var scope = new Scope(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), lane);
        var first = new Effect(Guid.NewGuid(), Guid.NewGuid());
        var second = new Effect(Guid.NewGuid(), Guid.NewGuid());
        var receivedFirst = new Receipt(scope, 43, first, true);
        var receivedSecond = new Receipt(scope, 44, second, true);
        var original = new Observation(42, 44, [receivedFirst, receivedSecond], [receivedFirst, receivedSecond]);
        var observed = rejected switch
        {
            "cursor advanced through the exact accepted positions" => original with { Through = 45 },
            "delivery positions were contiguous and observed in order" => original with { ReceivedInOrder = [receivedSecond, receivedFirst] },
            "every receipt belonged to the exact approved scope" => original with
                { ReceivedInOrder = [receivedFirst, receivedSecond with { Scope = scope with { Recipient = Guid.NewGuid() } }] },
            "each exact author operation reached its approved entity in order" => original with
                { ReceivedInOrder = [receivedFirst with { Effect = second }, receivedSecond with { Effect = first }] },
            "local owning evidence was present before acknowledgment" => original with
                { ReceivedInOrder = [receivedFirst, receivedSecond with { OwnerVerifiedBeforeAcknowledgment = false }] },
            "retry kept one durable receipt for each effect" => original with
                { AfterRetry = [receivedFirst, receivedSecond, receivedSecond] },
            _ => original
        };

        if (rejected is null)
        {
            Verify(observed, scope, 42, first, second);
            return;
        }

        var error = Assert.ThrowsAny<XunitException>(() => Verify(observed, scope, 42, first, second));
        Assert.Contains(rejected, error.Message, StringComparison.Ordinal);
    }
}
