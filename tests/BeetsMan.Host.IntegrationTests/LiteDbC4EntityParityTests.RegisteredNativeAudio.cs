using System.Text.Json;
using Xunit;

namespace BeetsMan.Host.IntegrationTests;

public sealed partial class LiteDbC4EntityParityTests
{
    private static readonly (string Symbol, string Role, string Collection)[] RegisteredAudioCollections =
    [
        ("desktopRegisteredAudioAdmission", "Desktop", "registered_native_media_admissions"),
        ("desktopRegisteredAudioTransfer", "Desktop", "registered_native_media_transfers"),
        ("desktopRegisteredAudioFile", "Desktop", "registered_native_media_files"),
        ("hostRegisteredAudioSource", "Host", "registered_native_media_sources")
    ];

    private static IEnumerable<(string Role, string Collection)> ReadRegisteredAudioInventory() =>
        RegisteredAudioCollections.Select(owner => (owner.Role, owner.Collection));

    /// <summary>Checks registered source and receiver media ownership against C4 and the production BSON writers.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities and TEST-RECORDS-002 keep audio receipts independent of metadata checkpoints and Direct transport.</remarks>
    [Fact]
    public void RegisteredNativeAudioScopesAndCheckpointsMatchC4()
    {
        var sources = ReadProductionSources();
        var receiver = sources["Desktop.LiteDbRegisteredNativeAudio"];
        var host = sources["Host.LiteDbRegisteredNativeReplicaAudio"];
        var c4 = Read(Prefix + "Slice003Model");
        var model = Entities.Matches(c4).ToDictionary(entity => entity.Groups[1].Value, StringComparer.Ordinal);
        var relationships = Relationships.Matches(c4).ToLookup(edge => edge.Groups[1].Value, StringComparer.Ordinal);
        using var specifications = JsonDocument.Parse(Read(Prefix + "Slice003Inventory"));
        foreach (var (symbol, role, collection) in RegisteredAudioCollections)
        {
            var specification = Assert.Single(specifications.RootElement.EnumerateArray(), row =>
                string.Equals(row.GetProperty("symbol").GetString(), symbol, StringComparison.Ordinal));
            var document = model[symbol];
            Assert.Equal(role, document.Groups[2].Value);
            Assert.Equal(collection, document.Groups[3].Value);
            Assert.Equal(role, specification.GetProperty("role").GetString());
            Assert.Equal(collection, specification.GetProperty("collection").GetString());
            Assert.Equal(document.Groups[4].Value, specification.GetProperty("documentShape").GetString());
            Assert.Equal(specification.GetProperty("relationships").EnumerateArray().Select(edge =>
                    (edge.GetProperty("to").GetString()!, edge.GetProperty("meaning").GetString()!)).OrderBy(edge => edge.Item1, StringComparer.Ordinal),
                relationships[symbol].Select(edge => (edge.Groups[2].Value, edge.Groups[3].Value)).OrderBy(edge => edge.Item1, StringComparer.Ordinal));
            Assert.Contains($"\"{collection}\"", string.Equals(role, "Host", StringComparison.Ordinal) ? host : receiver,
                StringComparison.Ordinal);
        }

        Fields(receiver, "private static BsonDocument RegisteredAudioOwnerKey(", "\n    }",
            "LibraryId AgreementId SnapshotId DesktopInstanceId LocalCatalogId");
        Fields(receiver, "private static BsonDocument RegisteredAudioAdmissionDocument(", "\n    };",
            "_id Version SourceInstanceId AgreementRevision ScopeDigest SourceManifestDigest MetadataApprovalDigest ReceivingRootId MusicRoot ManifestDigest FileCount");
        Fields(receiver, "private static BsonDocument RegisteredAudioTransferKey(", ";", "Owner FileId");
        Fields(receiver, "private static BsonDocument RegisteredAudioTransferIdentity(", "\n    };",
            "Owner ManifestDigest FileId Ordinal RelativePath Length Sha256 StableItemIds");
        Fields(receiver, "transfers.Insert(new BsonDocument", "});", "_id Identity State VerifiedBytes VerifiedPrefixDigest");
        Fields(receiver, "private static BsonDocument RegisteredAudioFileKey(", ";", "LibraryId LocalCatalogId StableItemId");
        Fields(receiver, "private static BsonDocument RegisteredAudioFileReceipt(", "\n    };",
            "_id Owner FileId ManifestDigest RelativePath Length Sha256 ReceivingRootId");
        Fields(host, "private static BsonDocument RegisteredAudioSourceScope(", "\n    }",
            "LibraryId AgreementId SnapshotId RecipientInstanceId ManifestDigest");
        Fields(host, "private static BsonDocument RegisteredAudioSourceKey(", ";", "Owner FileId");
        var sourceRow = Span(host, new("var row = new BsonDocument", "table.Insert(row);"));
        Fields(sourceRow, "var row = new BsonDocument", "\n            };", "_id Owner Ordinal FileId RelativePath Length Sha256 StableItemIds RangeDigests");
        Assert.Equal(Words("EditedSource Reference FileIdentity"),
            ReadMappedFields(Span(host, new("if (captured.Edited is { } edited)", "table.Insert(row);"))));
        Assert.Contains("if (row[\"EditedSource\"].IsNull)", host, StringComparison.Ordinal);
        Assert.Contains("RegisteredNativeEditMediaJson.Default.RegisteredNativeEditMediaReference", sourceRow, StringComparison.Ordinal);

        static void Fields(string source, string start, string end, string expected) =>
            Assert.Equal(Words(expected), ReadMappedFields(Span(source, new(start, end))));
    }

    /// <summary>Verifies registered audio grants, source ranges and locally available file receipts by their scoped addresses.</summary>
    /// <remarks>2026-12-31: Bind the modeled admission, transfer, file, and enrolled-source links to production mappers for TEST-RECORDS-002.</remarks>
    [Fact]
    public void RegisteredNativeAudioRelationshipsUseVerifiedScopeAndFileIdentity()
    {
        var sources = ReadProductionSources();
        var receiver = sources["Desktop.LiteDbRegisteredNativeAudio"];
        var host = sources["Host.LiteDbRegisteredNativeReplicaAudio"];
        var grant = Span(receiver, new("private RegisteredNativeAudioGrant? ReadRegisteredNativeAudioGrant(",
            "private RegisteredAudioLease? ReadRegisteredAudioLease("));
        Assert.Contains("NativeReplicaEnrollmentId(terms.LibraryId, terms.AgreementId)", grant, StringComparison.Ordinal);
        Assert.Contains("!NativeBaselineGuid(binding[\"LocalCatalogId\"], command.LocalCatalogId)", grant, StringComparison.Ordinal);
        Assert.Contains("!RegisteredRevocationText(binding, \"State\", \"Active\")", grant, StringComparison.Ordinal);
        Assert.Contains("OperationId(new(terms.DesktopInstanceId, command.SnapshotId))", grant, StringComparison.Ordinal);
        Assert.Contains("ReadRegisteredBaselineReceipt(saved, job)", grant, StringComparison.Ordinal);
        Assert.Contains("receipt.ManifestDigest, receipt.ApprovalDigest", grant, StringComparison.Ordinal);
        Assert.Contains("AudioRoots().FindById(payload[\"ReceivingRootId\"].AsGuid)", grant, StringComparison.Ordinal);
        Assert.Contains("!SameAudioRoot(root.AbsolutePath, local.MusicRoot)", grant, StringComparison.Ordinal);

        var lease = Span(receiver, new("private RegisteredAudioLease? ReadRegisteredAudioLease(",
            "private static NativeReplicaMediaCheckpoint? ReadRegisteredAudioCheckpoint("));
        Assert.Contains("GetCollection<BsonDocument>(RegisteredAudioAdmissions).FindById(owner)", lease, StringComparison.Ordinal);
        Assert.Contains("RegisteredAudioAdmissionDocument(grant, key.ApprovedManifestDigest", lease, StringComparison.Ordinal);
        Assert.Contains("RegisteredAudioTransferKey(owner, file.FileId)", lease, StringComparison.Ordinal);
        Assert.Contains("file.StableItemIds.All(id => MediaTrackOwned(key.Scope, id))", lease, StringComparison.Ordinal);
        var mediaOwner = sources["Desktop.LiteDbDirectNativeMediaTransfers"];
        Assert.Contains("NativeEntityKeyId(scope.Baseline.LibraryId, NativeEntityKind.Item, trackId)", mediaOwner, StringComparison.Ordinal);
        Assert.Contains("owner.LocalCatalogId == scope.LocalCatalogId", mediaOwner, StringComparison.Ordinal);

        var commit = Span(receiver, new("internal Task<Outcome<NativeReplicaMediaReadback>> CommitRegisteredNativeAudioAsync(",
            "private RegisteredNativeAudioGrant? ReadRegisteredNativeAudioGrant("));
        Assert.Contains("ReadRegisteredAudioLease(grant, expected.File, file, ordinal)", commit, StringComparison.Ordinal);
        Assert.Contains("var result = observe(grant.MusicRoot)", commit, StringComparison.Ordinal);
        Assert.Contains("result.File != expected.File", commit, StringComparison.Ordinal);
        Assert.Contains("!string.Equals(result.Sha256, file.Sha256, StringComparison.Ordinal)", commit, StringComparison.Ordinal);
        var availability = sources["Desktop.LiteDbRegisteredNativeMediaAvailability"];
        Assert.Contains("RegisteredAudioFileKey(binding.LibraryId,", availability, StringComparison.Ordinal);
        Assert.Contains("binding.LocalCatalogId, track)", availability, StringComparison.Ordinal);

        var range = Span(host, new("private HostOutcome<RegisteredNativeAudioSourceRange> ReadRegisteredAudioRange(",
            "        var index ="));
        Assert.Contains("ReadRegisteredAudioPin(request, caller)", range, StringComparison.Ordinal);
        Assert.Contains("RegisteredAudioSourceScope(request, caller.InstanceId, approval.Digest)", range, StringComparison.Ordinal);
        Assert.Contains("ReadNativeBaselinePin(access, baseline.OperationId, caller)", host, StringComparison.Ordinal);
    }

    /// <summary>Verifies the reviewed import generation and its Registered Host transfer reference at the owning persistence boundaries.</summary>
    /// <remarks>2026-12-13: TR-RECORDS-ARCH-001#ac-litedb-c4-entities and TEST-RECORDS-002 retain the exact author, stable Item and original Host position.</remarks>
    [Fact]
    public void RegisteredImportAudioGenerationRelationshipsMatchC4AndOwningMappers()
    {
        var c4 = Read(Prefix + "Slice003Model");
        using var inventory = JsonDocument.Parse(Read(Prefix + "Slice003Inventory"));
        var entities = inventory.RootElement.EnumerateArray().ToDictionary(row => row.GetProperty("symbol").GetString()!, StringComparer.Ordinal);
        var relationships = Relationships.Matches(c4).ToLookup(edge => edge.Groups[1].Value, StringComparer.Ordinal);
        foreach (var (from, to, meaning) in new (string From, string To, string Meaning)[]
        {
            ("desktopOperation", "desktopNativeOutbox", "Registered import upload follows the exact acknowledged author position"),
            ("desktopOperation", "desktopNativeKey", "Native import audio generation identifies the accepted stable Item"),
            ("hostReceipt", "hostChange", "Registered import media pins the exact original published Host position"),
            ("hostRegisteredAudioSource", "hostReceipt", "Exact authenticated metadata acknowledgment or sealed edited media receipt")
        })
        {
            var recorded = entities[from].GetProperty("relationships").EnumerateArray().Select(edge =>
                (To: edge.GetProperty("to").GetString()!, Meaning: edge.GetProperty("meaning").GetString()!)).ToArray();
            var modeled = relationships[from].Select(edge => (To: edge.Groups[2].Value, Meaning: edge.Groups[3].Value)).ToArray();
            Assert.Single(recorded, edge => edge == (to, meaning));
            Assert.Equal(recorded.OrderBy(edge => edge.To, StringComparer.Ordinal).ThenBy(edge => edge.Meaning, StringComparer.Ordinal),
                modeled.OrderBy(edge => edge.To, StringComparer.Ordinal).ThenBy(edge => edge.Meaning, StringComparer.Ordinal));
        }

        var sources = ReadProductionSources();
        var outgoing = sources["Desktop.LiteDbRegisteredNativeEditScope"];
        var acknowledgment = Span(outgoing, new("var saved = AcknowledgeNativeDelivery(new NativeEditDeliveryAcknowledgment(", "    }\n}"));
        Assert.Contains("author.Position, author.Approval.ApprovedIntentDigest, receipt.HostNativeRevision", acknowledgment, StringComparison.Ordinal);
        Assert.Contains("RecordRegisteredEditMediaUpload(authority, author, receipt)", acknowledgment, StringComparison.Ordinal);
        var desktopWork = sources["Desktop.LiteDbRegisteredNativeEditMedia"];
        Assert.Equal(Words("_id CommandType State LibraryId LocalCatalogId OriginInstanceId AgreementId SnapshotId Reference"),
            ReadMappedFields(Span(desktopWork, new("table.Insert(new BsonDocument", "});"))));
        var incoming = sources["Desktop.LiteDbRegisteredNativeEditApply"];
        Assert.Contains("RecordNativeImportAudioGeneration(admission.Authority.Binding, intent, media, RegisteredImportAudio, page.ThroughPosition)", incoming, StringComparison.Ordinal);
        var generation = sources["Desktop.LiteDbNativeImportAudioGenerations"];
        Assert.Contains("NativeImportAudioGenerationId(binding.LocalCatalogId, operation.LibraryId, item.StableEntityId)", generation, StringComparison.Ordinal);
        Assert.Equal(Words("_id CommandType State LibraryId LocalCatalogId StableEntityId AgreementId OriginInstanceId OperationId Route Position MusicRoot Media"),
            ReadMappedFields(Span(generation, new("var saved = new BsonDocument", "\n        };"))));

        var host = sources["Host.LiteDbRegisteredNativeEditMedia"];
        Assert.Contains("GetCollection<BsonDocument>(\"operation_receipts\")", host, StringComparison.Ordinal);
        Assert.Equal(Words("_id LibraryId AgreementId OriginInstanceId OperationId IntentFingerprint Receipt Type Version FileIdentity RangeDigests Progress"),
            ReadMappedFields(Span(host, new("table.Upsert(new BsonDocument", "});"))));
        Assert.Contains("ReadRegisteredNativeEditReceipt(receipt, source, observed) is not { } committed || committed.HostPosition > checkpoint", host, StringComparison.Ordinal);
        Assert.Contains("receipt.HostPosition <= access.StartingCheckpoint", host, StringComparison.Ordinal);
    }
}
