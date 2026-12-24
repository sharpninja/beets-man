using BeetsMan.Host.Contracts.V1;
using Xunit;
using Xunit.Sdk;
using Oracle = BeetsMan.Testing.NativeImportReplicaMediaAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Discriminates imported media from existing catalog-only revisions before binding to the local author.</summary>
/// <remarks>2026-12-13: TEST-LIBRARYREPLICA-001#ac-mock-then-bind exercises ordering, sticky recording identity, and current file generations.</remarks>
public sealed class NativeImportReplicaMediaMockTests
{
    private static readonly Guid Item = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid Album = Guid.Parse("20000000-0000-0000-0000-000000000002");
    private static readonly Guid ItemOperation = Guid.Parse("30000000-0000-0000-0000-000000000003");
    private static readonly Guid AlbumOperation = Guid.Parse("40000000-0000-0000-0000-000000000004");
    private static readonly string CurrentHash = new('A', 64);
    private static readonly string PriorHash = new('B', 64);
    private static readonly string SourceDigest = new('C', 64);

    /// <summary>Preserves source order and distinguishes file arrival, replacement, and a catalog-only retag.</summary>
    [Theory]
    [InlineData("copy")]
    [InlineData("move")]
    [InlineData("in-place")]
    [InlineData("keep-both")]
    [InlineData("replace")]
    [InlineData("retag")]
    public void PinnedAudioMatchesOnlyTheApprovedItem(string operation) =>
        Oracle.Verify(Expected(operation), Dispatch(operation));

    /// <summary>Rejects independent mistakes in the delivery and the file-generation proof.</summary>
    [Theory]
    [InlineData("old-bytes")]
    [InlineData("old-length")]
    [InlineData("no-prior-fence")]
    [InlineData("wrong-path")]
    [InlineData("foreign-item")]
    [InlineData("foreign-operation")]
    [InlineData("foreign-owner-readback")]
    [InlineData("missing-media")]
    [InlineData("album-media")]
    [InlineData("retag-media")]
    [InlineData("reordered")]
    public void RejectsBrokenMediaAttribution(string fault)
    {
        var action = fault == "retag-media" ? "retag" : "replace";
        var actual = Dispatch(action);
        var effect = actual[1];
        var media = effect.Published;
        actual[1] = fault switch
        {
            "old-bytes" => effect with { Published = media! with { Hash = PriorHash } },
            "old-length" => effect with { Published = media! with { Length = 342 } },
            "no-prior-fence" => effect with { Published = media! with { PreviousHash = null } },
            "wrong-path" => effect with { Published = media! with { Path = "Cedar/other.flac" } },
            "foreign-item" => effect with { StableItem = Album },
            "foreign-operation" => effect with { Operation = AlbumOperation },
            "foreign-owner-readback" => effect with { ApprovalDigest = PriorHash },
            "missing-media" => effect with { Published = null },
            "retag-media" => effect with { Published = new("Cedar/First.flac", 343, CurrentHash, null) },
            _ => effect
        };
        if (fault == "album-media")
            actual[0] = actual[0] with { Published = media };
        if (fault == "reordered")
            Array.Reverse(actual);
        Assert.ThrowsAny<XunitException>(() => Oracle.Verify(Expected(action), actual));
    }

    private static Oracle.Effect[] Expected(string operation) =>
    [
        new(Album, AlbumOperation, SourceDigest, NativeEntityKind.Album, null),
        new(Item, ItemOperation, SourceDigest, NativeEntityKind.Item, operation switch
        {
            "retag" => null,
            "replace" => new("Cedar/First.flac", 343, CurrentHash, PriorHash),
            "keep-both" => new("Cedar/First (2).flac", 343, CurrentHash, null),
            _ => new("Cedar/First.flac", 343, CurrentHash, null)
        })
    ];

    private static Oracle.Effect[] Dispatch(string operation)
    {
        var replaces = operation == "replace";
        var chosenPath = operation == "keep-both" ? "Cedar/First (2).flac" : "Cedar/First.flac";
        var itemMedia = operation == "retag" ? null : new Oracle.Media(chosenPath, 343, CurrentHash, replaces ? PriorHash : null);
        return [new(Album, AlbumOperation, SourceDigest, NativeEntityKind.Album, null),
            new(Item, ItemOperation, SourceDigest, NativeEntityKind.Item, itemMedia)];
    }
}
