using System.Text.Json;
using System.Text.RegularExpressions;
using LiteDB;
using Xunit;

namespace BeetsMan.Host.Testing;

/// <summary>Shares independent model and raw BSON assertions across unit and integration evidence.</summary>
/// <remarks>2026-12-13: TR-MEDIAWORKFLOW-ARCH-001#ac-contract and TEST-RECORDS-002 verify the owning media job mapping and native import reference.</remarks>
internal static class LiteDbMediaJobParityAssertions
{
    internal static readonly Regex Entities = new("""^\s*(\w+) = element "(Desktop|Host) / ([a-z_]+)" "LiteDB collection" "([^"\r\n]+)" """,
        RegexOptions.Multiline);
    internal static readonly Regex Relationships = new("""^\s*(\w+) -> (\w+) "([^"\r\n]+)"\s*$""", RegexOptions.Multiline);

    private const string MediaJobSymbol = "desktopMediaJob";
    private const string MediaJobCollection = "media_jobs";
    private const string ImportOwnerSymbol = "desktopNativeBinding";
    internal const string MediaJobShape = "_id: JobId (Guid). SchemaVersion: Int32. Revision: Int64. Snapshot: versioned MediaJob JSON. " +
        "The snapshot identifies the reviewed source, optional disc provider and release, selected runtime and encoding, optional owning native import target, " +
        "verified staging, publication admission and verified final files. A pending publication carries a staged path and exact output digest. " +
        "An optional disc transfer records Path and BirthIdentity before publication. " +
        "Linux Path is a logical reservation locator for an anonymous same-volume file published by first link from the verified descriptor. " +
        "Windows Path names the actual same-volume temporary file, and publication renames the verified held handle. " +
        "Legacy named transfers retain their actual scoped temporary path. Older rows omit the optional transfer.";
    internal const string ImportOwnerRelationship = "Optional LibraryId and LocalCatalogId identify the exact proposed native import owner";

    internal static readonly Guid MediaJobId = Guid.Parse("c52c69eb-0f01-4b83-9008-a7b0a813816b");
    internal static readonly Guid MediaLibraryId = Guid.Parse("d2e72e18-fe95-4573-af80-953e6e1a056d");
    internal static readonly Guid MediaCatalogId = Guid.Parse("741426f3-6d88-4afb-8b03-7e36a459f47a");
    internal static readonly string MediaOutputDigest = new('A', 64);
    internal static readonly string MediaPendingDigest = new('B', 64);

    internal static (string Role, string Collection) VerifyMediaJobModel(string c4, string inventory)
    {
        var entities = Entities.Matches(c4);
        var job = Assert.Single(entities, entity => entity.Groups[1].Value == MediaJobSymbol);
        var owner = Assert.Single(entities, entity => entity.Groups[1].Value == ImportOwnerSymbol);
        var document = (job.Groups[2].Value, job.Groups[3].Value);
        Assert.Equal(("Desktop", MediaJobCollection), document);
        Assert.True(string.Equals(MediaJobShape, job.Groups[4].Value, StringComparison.Ordinal),
            "C4 media job document shape must exactly include the optional disc transfer.");
        Assert.Equal(("Desktop", "native_library_bindings"), (owner.Groups[2].Value, owner.Groups[3].Value));

        var edge = Assert.Single(Relationships.Matches(c4), row => row.Groups[1].Value == MediaJobSymbol);
        var relationship = (ImportOwnerSymbol, ImportOwnerRelationship);
        Assert.Equal(relationship, (edge.Groups[2].Value, edge.Groups[3].Value));

        using var specification = JsonDocument.Parse(inventory);
        var row = Assert.Single(specification.RootElement.EnumerateArray(), item =>
            string.Equals(item.GetProperty("symbol").GetString(), MediaJobSymbol, StringComparison.Ordinal));
        Assert.Equal(document, (row.GetProperty("role").GetString(), row.GetProperty("collection").GetString()));
        Assert.True(string.Equals(MediaJobShape, row.GetProperty("documentShape").GetString(), StringComparison.Ordinal),
            "Inventory media job document shape must exactly include the optional disc transfer.");
        var target = Assert.Single(row.GetProperty("relationships").EnumerateArray());
        Assert.Equal(relationship, (target.GetProperty("to").GetString(), target.GetProperty("meaning").GetString()));
        return document;
    }

    internal sealed record TransferEvidence(string Path, string BirthIdentity);

    /// <summary>Checks the exact owning collection envelope and independently observed nested publication evidence.</summary>
    /// <remarks>2026-12-13: TR-MEDIAWORKFLOW-ARCH-001#ac-contract preserves older rows that omit the pending disc transfer.</remarks>
    internal static void VerifyMediaJobBson(BsonDocument row, bool withImport, TransferEvidence? transfer = null)
    {
        Assert.Equal(new[] { "Revision", "SchemaVersion", "Snapshot", "_id" }, row.Keys.Order(StringComparer.Ordinal));
        Assert.True(row["_id"].IsGuid && row["_id"].AsGuid == MediaJobId, "BSON JobId key must match the reviewed job.");
        Assert.True(row["SchemaVersion"].IsInt32 && row["SchemaVersion"].AsInt32 == 1, "SchemaVersion must be BSON Int32 with value 1.");
        Assert.True(row["Revision"].IsInt64 && row["Revision"].AsInt64 == 2L, "Revision must be BSON Int64 at the committed revision.");
        Assert.True(row["Snapshot"].IsString, "Snapshot must be versioned JSON stored as a BSON string.");

        using var snapshot = JsonDocument.Parse(row["Snapshot"].AsString);
        var job = snapshot.RootElement;
        Assert.Equal(MediaJobId, job.GetProperty("JobId").GetGuid());
        Assert.Equal(2L, job.GetProperty("Revision").GetInt64());
        var target = job.GetProperty("ImportTarget");
        if (withImport)
        {
            Assert.True(target.GetProperty("LibraryId").GetGuid() == MediaLibraryId, "Snapshot LibraryId must identify the reviewed native library.");
            Assert.True(target.GetProperty("LocalCatalogId").GetGuid() == MediaCatalogId, "Snapshot LocalCatalogId must identify the reviewed native catalog.");
        }
        else
            Assert.Equal(JsonValueKind.Null, target.ValueKind);

        Assert.Equal("drive0", job.GetProperty("Disc").GetProperty("DeviceId").GetString());
        Assert.Equal("musicbrainz", job.GetProperty("Disc").GetProperty("Metadata").GetProperty("ProviderId").GetString());
        Assert.Equal("release-1", job.GetProperty("Disc").GetProperty("Metadata").GetProperty("CandidateId").GetString());
        Assert.Equal("ffmpeg", job.GetProperty("Runtime").GetProperty("Executable").GetString());
        Assert.Equal("flac", job.GetProperty("Encoding").GetProperty("Encoder").GetString());
        Assert.True(job.GetProperty("DiscPublicationApproved").GetBoolean());
        Assert.Equal(MediaOutputDigest, Assert.Single(job.GetProperty("Published").EnumerateArray()).GetProperty("Sha256").GetString());
        VerifyStaged(job.GetProperty("PendingPublication"), transfer);
        VerifyStaged(Assert.Single(job.GetProperty("StagedDiscFiles").EnumerateArray()), transfer: null);
    }

    private static void VerifyStaged(JsonElement staged, TransferEvidence? transfer)
    {
        Assert.Equal("two.stage", staged.GetProperty("StagedPath").GetString());
        Assert.Equal(MediaPendingDigest, staged.GetProperty("Output").GetProperty("Sha256").GetString());

        var recorded = staged.TryGetProperty("DiscTransfer", out var actual) && actual.ValueKind != JsonValueKind.Null;
        if (transfer is null)
        {
            Assert.False(recorded, "An unreserved stage must omit/null its disc transfer.");
            return;
        }

        Assert.True(recorded && actual.ValueKind == JsonValueKind.Object, "DiscTransfer must be an object for the approved pending publication.");
        Assert.True(actual.TryGetProperty("Path", out var path) && path.ValueKind == JsonValueKind.String,
            "DiscTransfer Path must be a JSON string.");
        Assert.True(actual.TryGetProperty("BirthIdentity", out var identity) && identity.ValueKind == JsonValueKind.String,
            "DiscTransfer BirthIdentity must be a JSON string.");
        Assert.True(string.Equals(transfer.Path, path.GetString(), StringComparison.Ordinal),
            "DiscTransfer Path must match the exact recorded reservation locator.");
        Assert.True(string.Equals(transfer.BirthIdentity, identity.GetString(), StringComparison.Ordinal),
            "DiscTransfer BirthIdentity must match the exact approved file.");
        Assert.Equal(new[] { "BirthIdentity", "Path" }, actual.EnumerateObject().Select(value => value.Name).Order(StringComparer.Ordinal));
    }
}
