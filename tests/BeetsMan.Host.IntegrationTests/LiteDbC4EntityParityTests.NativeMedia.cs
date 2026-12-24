using System.Text.Json;
using Xunit;

namespace BeetsMan.Host.IntegrationTests;

public sealed partial class LiteDbC4EntityParityTests
{
    /// <summary>Checks the optional native media receipt fields against the source writers and approved existing collection shapes.</summary>
    /// <remarks>2026-12-05: TEST-RECORDS-002 and TR-RECORDS-ARCH-001#ac-litedb-c4-entities reconcile native audio admission, prefix and item publication without replacing the legacy mappers.</remarks>
    [Fact]
    public void DirectNativeMediaMappersExtendTheExistingReceiptShapes()
    {
        var sources = ReadProductionSources();
        var writer = sources["Desktop.LiteDbDirectNativeMediaReceipts"];
        const string scopeFields = "LibraryId AgreementId SourceInstanceId SnapshotId LocalCatalogId ConsentDigest SourceManifestDigest MetadataApprovalDigest MediaManifestDigest";
        const string resultFields = "NativeReplica ApprovedRoot FileCount AvailableCount";
        const string transferFields = "Scope FileId StableItemIds ManifestAdmissionId Ordinal";
        const string fileFields = "Scope FileId";

        using var inventory = JsonDocument.Parse(Read(Prefix + "Slice003Inventory"));
        var model = Entities.Matches(Read(Prefix + "Slice003Model")).ToDictionary(match => match.Groups[1].Value, StringComparer.Ordinal);
        var legacy = Entities.Matches(Read(Prefix + "DirectPeerModel")).ToDictionary(match => match.Groups[1].Value, StringComparer.Ordinal);
        CheckNativeMediaShape("directAdmission", "direct_peer_admissions", scopeFields + " " + resultFields);
        CheckNativeMediaShape("directTransfer", "direct_peer_transfers", "NativeReplica " + transferFields);
        CheckNativeMediaShape("directFile", "direct_peer_files", "NativeReplica " + fileFields);

        Assert.Equal(Words(scopeFields), ReadMappedFields(Span(writer, new("private static BsonDocument NativeMediaScopeDocument(", "\n        };"))));
        var admission = Span(writer, new("private static BsonDocument NativeMediaManifestDocument(", "\n    };"));
        Assert.Equal(Words("_id ProposalId RequestKind IntentDigest Result " + resultFields), ReadMappedFields(admission));
        Assert.Contains("[\"_id\"] = NativeMediaManifestId(request, local, command)", admission, StringComparison.Ordinal);

        var transfer = Span(writer, new("private static BsonDocument NativeMediaTransferDocument(", "\n        };"));
        Assert.Equal(Words(transferFields), ReadMappedFields(transfer[transfer.IndexOf("[\"NativeReplica\"]", StringComparison.Ordinal)..])[1..]);
        Assert.Contains("[\"_id\"] = AudioScopeKey(key.AgreementId, transfer)", transfer, StringComparison.Ordinal);
        Assert.Contains("[\"VerifiedPrefixDigest\"] = initial.PrefixSha256", transfer, StringComparison.Ordinal);

        var file = Span(writer, new("private static BsonDocument NativeMediaFileReceipt(", "\n        };"));
        Assert.Equal(Words(fileFields), ReadMappedFields(file[file.IndexOf("[\"NativeReplica\"]", StringComparison.Ordinal)..])[1..]);
        Assert.Contains("[\"_id\"] = AudioScopeKey(key.AgreementId, item)", file, StringComparison.Ordinal);
        Assert.Contains("[\"TransferId\"] = transfer[\"TransferId\"]", file, StringComparison.Ordinal);

        var commits = sources["Desktop.LiteDbDirectNativeMediaTransfers"];
        Assert.Contains("DirectNativeMediaReceiverGrant(repository, baseline, local, source)", commits, StringComparison.Ordinal);
        Assert.Contains("ReadNativeMediaCheckpoint(lease.Transfer, request.Key)", commits, StringComparison.Ordinal);
        Assert.Contains("lease.File.StableItemIds.Select(item => NativeMediaFileReceipt(request, lease.Transfer, lease.File, item))", commits, StringComparison.Ordinal);

        void CheckNativeMediaShape(string symbol, string collection, string fields)
        {
            var document = model[symbol].Groups[4].Value;
            var existing = legacy[symbol].Groups[4].Value;
            var registered = Assert.Single(inventory.RootElement.EnumerateArray(), item => item.GetProperty("symbol").GetString() == symbol);
            Assert.Equal("Desktop", registered.GetProperty("role").GetString());
            Assert.Equal(collection, registered.GetProperty("collection").GetString());
            Assert.Equal(document, registered.GetProperty("documentShape").GetString());
            Assert.StartsWith(existing, document, StringComparison.Ordinal);
            Assert.All(Words(fields), field => Assert.Contains(field, document[existing.Length..], StringComparison.Ordinal));
            Assert.Contains("GetCollection<BsonDocument>(\"" + collection + "\")", writer, StringComparison.Ordinal);
        }
    }
}
