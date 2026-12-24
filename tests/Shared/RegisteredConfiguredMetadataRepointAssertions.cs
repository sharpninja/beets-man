using Xunit;

namespace BeetsMan.Testing;

/// <summary>Checks independent native owner observations for a configured Registered metadata transfer.</summary>
/// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-effective-config and FR-LIBRARYREPLICA-001#ac-durable-reconciliation share these assertions across detached mocks and real bindings.</remarks>
internal static class RegisteredConfiguredMetadataRepointAssertions
{
    internal sealed record Item(Guid StableItem, Guid StableAlbum, long NativeKey, string NativeIdentity, string Title, string Path);
    internal sealed record Position(long AuthorAcknowledged, long HostPublication, long RecipientCursor);
    internal sealed record Owner(Item Item, int Writes, int ConfigurationEvaluations, string[] MediaHashes);
    internal sealed record Proof(Guid Operation, string AuthorApproval, Item Accepted);

    internal static void PreservesOwner(Owner before, Owner after)
    {
        Assert.Equal(before.Item, after.Item);
        Assert.Equal(before.Writes, after.Writes);
        Assert.Equal(before.ConfigurationEvaluations, after.ConfigurationEvaluations);
        Assert.Equal(before.MediaHashes, after.MediaHashes);
    }

    internal static void PreservesPositions(Position before, Position after) => Assert.Equal(before, after);

    internal static void ReplicatesOnce(Proof original, Proof host, Proof recipient, Owner hostBefore, Owner hostAfter,
        Owner recipientBefore, Owner recipientAfter, Position position, Position expected)
    {
        Assert.Equal(expected, position);
        Replicated(original, host, hostBefore, hostAfter);
        Replicated(original, recipient, recipientBefore, recipientAfter);
        Assert.NotEqual(host.Accepted.NativeKey, recipient.Accepted.NativeKey);
    }

    private static void Replicated(Proof original, Proof transferred, Owner before, Owner after)
    {
        Assert.Equal((original.Operation, original.AuthorApproval), (transferred.Operation, transferred.AuthorApproval));
        var accepted = original.Accepted;
        Assert.Equal((accepted.StableItem, accepted.StableAlbum, accepted.Title, accepted.Path),
            (transferred.Accepted.StableItem, transferred.Accepted.StableAlbum, transferred.Accepted.Title, transferred.Accepted.Path));
        Assert.Equal((before.Item.NativeKey, before.Item.NativeIdentity), (after.Item.NativeKey, after.Item.NativeIdentity));
        Assert.Equal(transferred.Accepted, after.Item);
        Assert.Equal(before.Writes + 1, after.Writes);
        Assert.Equal(before.ConfigurationEvaluations, after.ConfigurationEvaluations);
        Assert.Equal(before.MediaHashes, after.MediaHashes);
    }
}
