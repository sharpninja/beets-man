using Xunit;

namespace BeetsMan.Testing;

/// <summary>Checks the observed transport order and owner receipts for one independently checkpointed delivery lane.</summary>
/// <remarks>2026-12-07: FR-LIBRARYREPLICA-001#ac-durable-reconciliation requires exact local ownership before acknowledgment.</remarks>
internal static class CompleteReplicaDeliveryAssertions
{
    internal sealed record Scope(Guid Library, Guid Agreement, Guid Snapshot, Guid Author, Guid Recipient, string Lane);
    internal sealed record Effect(Guid Operation, Guid Entity);
    internal sealed record Receipt(Scope Scope, long Position, Effect Effect, bool OwnerVerifiedBeforeAcknowledgment);
    internal sealed record Observation(long Before, long Through, Receipt[] ReceivedInOrder, Receipt[] AfterRetry);

    /// <summary>Compares actual delivery observations to fixed expected content and order for this lane.</summary>
    /// <param name="observed">The receiver evidence and the readback following retry.</param>
    /// <param name="scope">The expected ownership and transport lane.</param>
    /// <param name="startingPosition">The approved position before this set of writes.</param>
    /// <param name="effects">The independently approved operations in the order this lane promises.</param>
    internal static void Verify(Observation observed, Scope scope, long startingPosition, params Effect[] effects)
    {
        Assert.True(startingPosition == observed.Before && observed.Through == startingPosition + effects.Length, "cursor advanced through the exact accepted positions");
        Assert.True(observed.ReceivedInOrder.Select(row => row.Position).SequenceEqual(Enumerable.Range(1, effects.Length).Select(offset => startingPosition + offset)),
            "delivery positions were contiguous and observed in order");
        VerifyReceipts(observed, scope, effects);
    }

    /// <summary>Checks authored revision positions in a lane whose catalog clock may omit unrelated revisions.</summary>
    internal static void VerifyAuthoredPositions(Observation observed, Scope scope, long startingPosition,
        (long Position, Effect Effect)[] authored)
    {
        Assert.NotEmpty(authored);
        var revisions = authored.Select(entry => entry.Position).ToArray();
        Assert.True(revisions.Zip(revisions.Prepend(startingPosition)).All(pair => pair.First > pair.Second),
            "authored delivery positions strictly advanced through the approved catalog clock");
        Assert.True(observed.Before == startingPosition && observed.Through == revisions[^1],
            "cursor advanced through the exact accepted positions");
        Assert.True(observed.ReceivedInOrder.Select(row => row.Position).SequenceEqual(revisions),
            "delivery positions matched the authored catalog revisions in order");
        VerifyReceipts(observed, scope, authored.Select(entry => entry.Effect).ToArray());
    }

    private static void VerifyReceipts(Observation observed, Scope scope, Effect[] effects)
    {
        Assert.True(observed.ReceivedInOrder.All(row => row.Scope == scope), "every receipt belonged to the exact approved scope");
        Assert.True(observed.ReceivedInOrder.Select(row => row.Effect).SequenceEqual(effects), "each exact author operation reached its approved entity in order");
        Assert.True(effects.Select(effect => effect.Operation).Distinct().Count() == effects.Length, "each expected effect used its own operation identity");
        Assert.True(observed.ReceivedInOrder.All(row => row.OwnerVerifiedBeforeAcknowledgment), "local owning evidence was present before acknowledgment");
        Assert.True(observed.AfterRetry.SequenceEqual(observed.ReceivedInOrder), "retry kept one durable receipt for each effect");
    }
}
