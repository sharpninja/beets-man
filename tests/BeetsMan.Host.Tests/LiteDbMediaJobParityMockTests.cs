using LiteDB;
using Xunit;
using Xunit.Sdk;
using static BeetsMan.Host.Testing.LiteDbMediaJobParityAssertions;

namespace BeetsMan.Host.Tests;

/// <summary>Rejects media job model and BSON drift without opening a database.</summary>
/// <remarks>2026-12-13: TR-MEDIAWORKFLOW-ARCH-001#ac-contract and TEST-RECORDS-002 verify the owning media job mapping and native import reference.</remarks>
public sealed class LiteDbMediaJobParityMockTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExactMediaJobKeyAndOptionalOwnerPass(bool withImport) => VerifyMediaJobBson(Record(withImport), withImport);

    [Theory]
    [InlineData("job-key", "BSON JobId key")]
    [InlineData("schema-type", "SchemaVersion must be BSON Int32")]
    [InlineData("revision-type", "Revision must be BSON Int64")]
    [InlineData("library-key", "Snapshot LibraryId")]
    [InlineData("catalog-key", "Snapshot LocalCatalogId")]
    public void MediaJobBsonRejectsSpecificKeyOrTypeDrift(string fault, string explanation)
    {
        var row = Record(withImport: true);
        switch (fault)
        {
            case "job-key": row["_id"] = MediaLibraryId; break;
            case "schema-type": row["SchemaVersion"] = 1L; break;
            case "revision-type": row["Revision"] = 2; break;
            case "library-key": row["Snapshot"] = row["Snapshot"].AsString.Replace(MediaLibraryId.ToString("D"), MediaCatalogId.ToString("D"), StringComparison.Ordinal); break;
            case "catalog-key": row["Snapshot"] = row["Snapshot"].AsString.Replace(MediaCatalogId.ToString("D"), MediaLibraryId.ToString("D"), StringComparison.Ordinal); break;
        }
        var error = Assert.ThrowsAny<XunitException>(() => VerifyMediaJobBson(row, withImport: true));
        Assert.Contains(explanation, error.Message, StringComparison.Ordinal);
    }

    private const string ExactTransferJson =
        """{"Path":"published/two.part","BirthIdentity":"linux:00000000:0000002A:00000000000000A1:00000000000000B2:000000C3"}""";

    /// <summary>Admits both absent legacy metadata and exact independently supplied approved optical ownership.</summary>
    /// <remarks>2026-12-13: TR-MEDIAWORKFLOW-ARCH-001#ac-contract and TEST-RECORDS-002 keep the optional current shape and old readers.</remarks>
    [Theory]
    [InlineData(null)]
    [InlineData("null")]
    [InlineData(ExactTransferJson)]
    public void MediaJobBsonMatchesLegacyAndApprovedOpticalTransfer(string? rawTransfer)
    {
        var expected = string.Equals(rawTransfer, ExactTransferJson, StringComparison.Ordinal) ? ExpectedTransfer() : null;
        VerifyMediaJobBson(Record(withImport: true, rawTransfer), withImport: true, expected);
    }

    /// <summary>Rejects drift at the exact raw JSON property rather than silently passing the owner.</summary>
    [Theory]
    [InlineData(null, "DiscTransfer must be an object")]
    [InlineData("false", "DiscTransfer must be an object")]
    [InlineData("""{"Path":42,"BirthIdentity":"identity"}""", "Path must be a JSON string")]
    [InlineData("""{"Path":"published/two.part"}""", "BirthIdentity must be a JSON string")]
    [InlineData("""{"Path":"published/two.part","BirthIdentity":42}""", "BirthIdentity must be a JSON string")]
    [InlineData("""{"Path":"published/other.part","BirthIdentity":"linux:00000000:0000002A:00000000000000A1:00000000000000B2:000000C3"}""", "Path must match")]
    [InlineData("""{"Path":"published/two.part","BirthIdentity":"different-file"}""", "BirthIdentity must match")]
    public void MediaJobBsonRejectsWrongApprovedOpticalTransfer(string? rawTransfer, string explanation)
    {
        var error = Assert.ThrowsAny<XunitException>(() =>
            VerifyMediaJobBson(Record(withImport: true, rawTransfer), withImport: true, ExpectedTransfer()));
        Assert.Contains(explanation, error.Message, StringComparison.Ordinal);
    }

    /// <summary>Rejects a correctly formed transfer attached to the still-unapproved staged list.</summary>
    [Fact]
    public void MediaJobBsonRejectsOpticalTransferOnUnreservedStage()
    {
        var row = Record(withImport: true, ExactTransferJson, ExactTransferJson);
        var error = Assert.ThrowsAny<XunitException>(() => VerifyMediaJobBson(row, withImport: true, ExpectedTransfer()));
        Assert.Contains("unreserved stage must omit/null", error.Message, StringComparison.Ordinal);
    }

    private static TransferEvidence ExpectedTransfer() =>
        new("published/two.part", "linux:00000000:0000002A:00000000000000A1:00000000000000B2:000000C3");

    /// <summary>Checks both current reservation meanings at the unchanged raw JSON fields.</summary>
    /// <remarks>2026-12-13: TR-MEDIAWORKFLOW-ARCH-001#ac-contract and TR-RECORDS-ARCH-001#ac-litedb-c4-entities and TEST-RECORDS-002 keep exact logical and actual paths plus independently observed birth identity.</remarks>
    [Theory]
    [InlineData("published/.beetsman-publication-c52c69eb0f014b839008a7b0a813816b-11111111111111111111111111111111.part",
        "linux:00000000:0000002A:00000000000000A1:00000000000000B2:000000C3")]
    [InlineData("published/.beetsman-publication-c52c69eb0f014b839008a7b0a813816b-22222222222222222222222222222222.part",
        "win:0000002A:00000000000000A1:00000000000000B2")]
    public void MediaJobBsonPreservesLogicalAndNamedReservations(string locator, string birth)
    {
        var raw = $$"""{"Path":"{{locator}}","BirthIdentity":"{{birth}}"}""";
        var observed = new TransferEvidence(locator, birth);
        VerifyMediaJobBson(Record(withImport: true, raw), withImport: true, observed);
        var wrongLocator = observed with { Path = "published/foreign.part" };
        var rejection = Assert.ThrowsAny<XunitException>(() =>
            VerifyMediaJobBson(Record(withImport: true, raw), withImport: true, wrongLocator));
        Assert.Contains("Path must match", rejection.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void MediaJobModelAndInventoryRejectIndependentReferenceDrift()
    {
        var model = $$"""
            desktopMediaJob = element "Desktop / media_jobs" "LiteDB collection" "{{MediaJobShape}}" "Desktop LiteDB Entity"
            desktopNativeBinding = element "Desktop / native_library_bindings" "LiteDB collection" "_id: ProfileId (Guid)." "Desktop LiteDB Entity"
            desktopMediaJob -> desktopNativeBinding "{{ImportOwnerRelationship}}"
            """;
        var inventory = $$"""
            [{"symbol":"desktopMediaJob","role":"Desktop","collection":"media_jobs","documentShape":"{{MediaJobShape}}",
             "relationships":[{"to":"desktopNativeBinding","meaning":"{{ImportOwnerRelationship}}"}]}]
            """;
        Assert.Equal(("Desktop", "media_jobs"), VerifyMediaJobModel(model, inventory));
        var wrongEdge = model.Replace("-> desktopNativeBinding", "-> otherOwner", StringComparison.Ordinal);
        Assert.Contains("otherOwner", Assert.ThrowsAny<XunitException>(() => VerifyMediaJobModel(wrongEdge, inventory)).Message, StringComparison.Ordinal);
        var oldShape = MediaJobShape[..MediaJobShape.IndexOf(" An optional disc transfer", StringComparison.Ordinal)];
        var staleModel = model.Replace(MediaJobShape, oldShape, StringComparison.Ordinal);
        var staleInventory = inventory.Replace(MediaJobShape, oldShape, StringComparison.Ordinal);
        Assert.Contains("optional disc transfer", Assert.ThrowsAny<XunitException>(() => VerifyMediaJobModel(staleModel, inventory)).Message,
            StringComparison.Ordinal);
        Assert.Contains("optional disc transfer", Assert.ThrowsAny<XunitException>(() => VerifyMediaJobModel(model, staleInventory)).Message,
            StringComparison.Ordinal);
        var wrongCollection = inventory.Replace("media_jobs", "shared_media_jobs", StringComparison.Ordinal);
        Assert.Contains("shared_media_jobs", Assert.ThrowsAny<XunitException>(() => VerifyMediaJobModel(model, wrongCollection)).Message, StringComparison.Ordinal);
    }

    private static BsonDocument Record(bool withImport, string? pendingTransfer = null, string? stagedTransfer = null)
    {
        var target = withImport ? $$"""{"LibraryId":"{{MediaLibraryId:D}}","LocalCatalogId":"{{MediaCatalogId:D}}"}""" : "null";
        var pending = Stage(pendingTransfer);
        var staged = Stage(stagedTransfer);
        return new BsonDocument
        {
            ["_id"] = MediaJobId,
            ["SchemaVersion"] = 1,
            ["Revision"] = 2L,
            ["Snapshot"] = $$"""
                {"JobId":"{{MediaJobId:D}}","Revision":2,"Disc":{"DeviceId":"drive0","Metadata":{"ProviderId":"musicbrainz","CandidateId":"release-1"} },
                 "Runtime":{"Executable":"ffmpeg"},"Encoding":{"Encoder":"flac"},"ImportTarget":{{target}},"Published":[{"Sha256":"{{MediaOutputDigest}}"}],
                 "DiscPublicationApproved":true,"PendingPublication":{{pending}},"StagedDiscFiles":[{{staged}}]}
                """
        };
    }

    private static string Stage(string? transfer)
    {
        var optional = transfer is null ? "" : $$""","DiscTransfer":{{transfer}}""";
        return $$"""{"StagedPath":"two.stage","Output":{"Sha256":"{{MediaPendingDigest}}" }{{optional}}}""";
    }
}
