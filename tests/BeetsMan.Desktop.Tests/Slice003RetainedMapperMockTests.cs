using LiteDB;
using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.Slice003RetainedMapperAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Proves that retained repository witnesses distinguish bad persisted values from target substitution.</summary>
public sealed class Slice003RetainedMapperMockTests
{
    /// <summary>Rejects faults independently introduced into one observed row or edge.</summary>
    /// <param name="fault">An independently varied mock observation.</param>
    /// <param name="rejection">The expected failure, or null for the accepted case.</param>
    [Theory]
    [InlineData("none", null)]
    [InlineData("role", "exact mapper role and collection")]
    [InlineData("collection", "exact mapper role and collection")]
    [InlineData("key", "exact typed document key")]
    [InlineData("key order", "exact typed document key")]
    [InlineData("revision type", "exact scoped BSON field: AppliedRevision")]
    [InlineData("version omitted", "exact scoped BSON field: Envelope")]
    [InlineData("version type", "exact scoped BSON field: Envelope")]
    [InlineData("lost context", "exact scoped BSON field: Entries")]
    [InlineData("legacy context invented", "exact scoped BSON field: Entries")]
    [InlineData("wrong edge", "exact outbound target: desktopApply")]
    [InlineData("wrong edge identity", "exact outbound target: desktopApply")]
    [InlineData("additional edge", "exact outbound target count")]
    public void RejectsMismatchedStoredValuesAndResolvedTargets(string fault, string? rejection)
    {
        var library = Guid.Parse("259020ce-eab8-4a5f-a7b4-137d7e5c65d4");
        var owner = Guid.Parse("4e6eee35-d962-43cf-a2f7-8b5bb4ec8d80");
        var other = Guid.Parse("79c2a6c3-df24-4db5-8ab7-1253b9fbb267");
        var expected = new Witness("Desktop", "sync_checkpoints", new()
        {
            ["_id"] = new BsonDocument { ["LibraryId"] = library, ["OwnerId"] = owner },
            ["AppliedRevision"] = 43L,
            ["Envelope"] = new BsonDocument { ["Version"] = 1, ["Digest"] = "approved" },
            ["Entries"] = new BsonArray { new BsonDocument { ["AlbumContextId"] = owner }, new BsonDocument() }
        }, [new("desktopApply", owner)]);
        var observedKey = fault switch
        {
            "key" => new BsonDocument { ["LibraryId"] = other, ["OwnerId"] = owner },
            "key order" => new BsonDocument { ["OwnerId"] = owner, ["LibraryId"] = library },
            _ => new BsonDocument { ["LibraryId"] = library, ["OwnerId"] = owner }
        };
        var actual = new Witness(fault == "role" ? "Host" : "Desktop", fault == "collection" ? "native_apply_journal" : "sync_checkpoints", new()
        {
            ["_id"] = observedKey,
            ["AppliedRevision"] = fault == "revision type" ? new BsonValue(43) : new BsonValue(43L),
            ["Envelope"] = fault switch
            {
                "version omitted" => new BsonDocument { ["Digest"] = "approved" },
                "version type" => new BsonDocument { ["Version"] = 1L, ["Digest"] = "approved" },
                _ => new BsonDocument { ["Version"] = 1, ["Digest"] = "approved" }
            },
            ["Entries"] = new BsonArray
            {
                fault == "lost context" ? new BsonDocument() : new BsonDocument { ["AlbumContextId"] = owner },
                fault == "legacy context invented" ? new BsonDocument { ["AlbumContextId"] = other } : new BsonDocument()
            }
        }, fault switch
        {
            "wrong edge" => [new("desktopPlaylist", owner)],
            "wrong edge identity" => [new("desktopApply", other)],
            "additional edge" => [new("desktopApply", owner), new("desktopPlaylist", owner)],
            _ => [new("desktopApply", owner)]
        });

        if (rejection is null)
        {
            Verify(expected, actual);
            return;
        }

        Assert.Contains(rejection, Assert.ThrowsAny<XunitException>(() => Verify(expected, actual)).Message, StringComparison.Ordinal);
    }
}
