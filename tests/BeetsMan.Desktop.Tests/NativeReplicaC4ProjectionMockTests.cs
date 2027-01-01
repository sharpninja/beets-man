using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using JsonSerializer = System.Text.Json.JsonSerializer;
using System.Text.RegularExpressions;
using LiteDB;
using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.NativeReplicaMappingAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Compares the planned Slice 003 mapper scope to the approved C4 collection inventory.</summary>
/// <remarks>2026-12-05: Exercise TR-RECORDS-ARCH-001#ac-litedb-c4-entities and TEST-RECORDS-002 against the pinned native C4 mapper inventory.</remarks>
public sealed class NativeReplicaC4ProjectionMockTests
{
    // Selected fields represent the scoped native writes and reads introduced by this slice.
    private const string FakeProjection = """
        desktopNativeBinding|Desktop|native_library_bindings|ProfileId (Guid)|LibraryId LocalCatalogId ConfigPath CatalogPath MusicRoot CapabilityDigest MigrationReviewId Revision|
        desktopNativeKey|Desktop|native_entity_keys|(LibraryId, EntityKind, StableEntityId)|LibraryId EntityKind StableEntityId LocalCatalogId NativeKey LastObservedRevision NativeIdentityDigest|desktopNativeBinding
        desktopNativeAgreement|Desktop|native_replica_bindings|(LibraryId, AgreementId)|LibraryId AgreementId LocalCatalogId PeerInstanceId Transport ApprovedScopeDigest ApprovalRevision State|desktopNativeBinding directAgreement
        desktopApply|Desktop|native_apply_journal|(LibraryId, AgreementId, OriginInstanceId, OperationId)|LibraryId AgreementId OriginInstanceId OperationId TargetKind StableEntityId ApprovedIntentVersion ApprovedIntent ApprovedIntentDigest State VerifiedOutcome|desktopNativeAgreement desktopNativeKey
        desktopNativeOutbox|Desktop|native_edit_outbox|(LibraryId, OriginInstanceId, OperationId)|LibraryId OriginInstanceId OperationId StableEntityId ReviewId BatchId ApprovedBaselineRevision Intent DeliveryState|desktopBatchReceipt desktopNativeKey
        desktopNativeConflict|Desktop|native_edit_conflicts|(LibraryId, AgreementId, ConflictId)|LibraryId AgreementId ConflictId StableEntityId CompetingOperations BothNativeRevisions BothValues ResolutionOperationId State|desktopApply
        desktopRating|Desktop|accepted_track_ratings|(LibraryId, StableTrackId)|LibraryId StableTrackId Rating AcceptedTrackRevision|desktopNativeKey desktopOperation
        desktopOperation|Desktop|pending_operations|(OriginInstanceId, OperationId)|OriginInstanceId OperationId DirectAgreementId LibraryId Payload.Entries.EntryId Payload.Entries.TrackId Payload.Entries.AlbumContextId RatingIntent RatingReceipt|desktopDraft desktopPlayback desktopCheckpoint desktopNativeOutbox desktopNativeKey desktopApply
        desktopCheckpoint|Desktop|sync_checkpoints|(LibraryId, catalog) for host replication|LibraryId Feed AppliedRevision SnapshotRequired|desktopPlaylist desktopListening desktopSharedPreference desktopApply
        desktopPlaylist|Desktop|catalog_playlists|PlaylistId (Guid)|LibraryId SourceRevision PlaylistRevision Name Entries.EntryId Entries.TrackId Entries.AlbumContextId|desktopNativeKey
        desktopDraft|Desktop|playlist_drafts|DraftId (Guid) for a private draft or direct/AgreementId/DraftId for a shared draft|PlaylistId LibraryId LocalCatalogId ExpectedHostRevision DraftRevision ProposedName Entries.EntryId Entries.TrackId Entries.AlbumContextId|desktopPlaylist desktopNativeKey desktopNativeBinding
        hostNativeKey|Host|native_entity_keys|(LibraryId, EntityKind, StableEntityId)|LibraryId EntityKind StableEntityId NativeKey PublishedRevision NativeIdentityDigest|
        hostNativeAgreement|Host|native_replica_agreements|(LibraryId, AgreementId)|LibraryId AgreementId InstanceId ScopeDigest AgreementRevision State|hostInstance
        hostNativeApply|Host|native_apply_journal|(LibraryId, AgreementId, OriginInstanceId, OperationId)|LibraryId AgreementId OriginInstanceId OperationId TargetKind StableEntityId ApprovedIntentVersion ApprovedIntent ApprovedIntentDigest State VerifiedOutcome|hostNativeAgreement hostNativeKey
        hostNativeConflict|Host|native_edit_conflicts|(LibraryId, AgreementId, ConflictId)|LibraryId AgreementId ConflictId StableEntityId CompetingOperations NativeValues ResolutionOperationId State|hostNativeApply
        hostRating|Host|accepted_track_ratings|(LibraryId, StableTrackId)|LibraryId StableTrackId Rating AcceptedTrackRevision|hostNativeKey hostReceipt
        hostPlaylist|Host|saved_playlists|PlaylistId (Guid)|LibraryId Revision Name Entries.EntryId Entries.TrackId Entries.AlbumContextId|hostNativeKey
        """;

    // Transcribed independently from the approved inventory and the Slice 003 mapper subset in the migration ledger.
    // The BSON sample paths and key segments are a separate expectation from the mapper's projection declarations.
    private const string ExpectedBson = """
        desktopNativeBinding|ProfileId|LibraryId LocalCatalogId ConfigPath CatalogPath MusicRoot CapabilityDigest MigrationReviewId Revision
        desktopNativeKey|LibraryId EntityKind StableEntityId|LibraryId EntityKind StableEntityId LocalCatalogId NativeKey LastObservedRevision NativeIdentityDigest
        desktopNativeAgreement|LibraryId AgreementId|LibraryId AgreementId LocalCatalogId PeerInstanceId Transport ApprovedScopeDigest ApprovalRevision State
        desktopApply|LibraryId AgreementId OriginInstanceId OperationId|LibraryId AgreementId OriginInstanceId OperationId TargetKind StableEntityId ApprovedIntentVersion ApprovedIntent ApprovedIntentDigest State VerifiedOutcome
        desktopNativeOutbox|LibraryId OriginInstanceId OperationId|LibraryId OriginInstanceId OperationId StableEntityId ReviewId BatchId ApprovedBaselineRevision Intent DeliveryState
        desktopNativeConflict|LibraryId AgreementId ConflictId|LibraryId AgreementId ConflictId StableEntityId CompetingOperations BothNativeRevisions BothValues ResolutionOperationId State
        desktopRating|LibraryId StableTrackId|LibraryId StableTrackId Rating AcceptedTrackRevision
        desktopOperation|OriginInstanceId OperationId|OriginInstanceId OperationId DirectAgreementId LibraryId Payload.Entries.EntryId Payload.Entries.TrackId Payload.Entries.AlbumContextId RatingIntent RatingReceipt
        desktopCheckpoint|LibraryId catalog|LibraryId Feed AppliedRevision SnapshotRequired
        desktopPlaylist|PlaylistId|LibraryId SourceRevision PlaylistRevision Name Entries.EntryId Entries.TrackId Entries.AlbumContextId
        desktopDraft|DraftId|PlaylistId LibraryId LocalCatalogId ExpectedHostRevision DraftRevision ProposedName Entries.EntryId Entries.TrackId Entries.AlbumContextId
        hostNativeKey|LibraryId EntityKind StableEntityId|LibraryId EntityKind StableEntityId NativeKey PublishedRevision NativeIdentityDigest
        hostNativeAgreement|LibraryId AgreementId|LibraryId AgreementId InstanceId ScopeDigest AgreementRevision State
        hostNativeApply|LibraryId AgreementId OriginInstanceId OperationId|LibraryId AgreementId OriginInstanceId OperationId TargetKind StableEntityId ApprovedIntentVersion ApprovedIntent ApprovedIntentDigest State VerifiedOutcome
        hostNativeConflict|LibraryId AgreementId ConflictId|LibraryId AgreementId ConflictId StableEntityId CompetingOperations NativeValues ResolutionOperationId State
        hostRating|LibraryId StableTrackId|LibraryId StableTrackId Rating AcceptedTrackRevision
        hostPlaylist|PlaylistId|LibraryId Revision Name Entries.EntryId Entries.TrackId Entries.AlbumContextId
        """;

    /// <summary>Compares all approved declarations and verifies independent document witnesses for their ordered BSON keys and fields.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities retains separately specified values and reads from the actual expected key.</remarks>
    /// <remarks>2026-12-31: TEST-RECORDS-002 rejects a mock projection that omits the original Direct operation's verified apply relationship.</remarks>
    [Theory]
    [InlineData("", null)]
    [InlineData("wrong role", "mapper role and collection")]
    [InlineData("wrong key", "compound document key")]
    [InlineData("lost field", "exact scoped BSON fields")]
    [InlineData("wrong relationship", "outbound relationships")]
    [InlineData("missing import author relationship", "outbound relationships")]
    [InlineData("missing import item relationship", "outbound relationships")]
    [InlineData("missing Direct apply relationship", "outbound relationships")]
    [InlineData("missing mapper", "exact 17 approved native mappers")]
    [InlineData("wrong bson type", "scoped BSON value")]
    [InlineData("swap binding identities", "scoped BSON value")]
    public void NativeMapperProjectionMatchesApprovedInventory(string fault, string? rejection)
    {
        var mapped = ParseFakeProjection().Where(model => fault != "missing mapper" || model.Symbol != "desktopDraft").ToArray();
        var witnesses = ReadExpectedBson();
        var expected = ReadApprovedInventory(witnesses);
        var key = Array.FindIndex(mapped, item => item.Symbol == "desktopNativeKey");
        var row = mapped[key];
        mapped[key] = fault switch
        {
            "" => row,
            "wrong role" => row with { Role = "Host" },
            "wrong key" => row with { Key = "(StableEntityId, EntityKind, LibraryId)" },
            "lost field" => row with { Fields = row.Fields.Where(name => name != "LocalCatalogId").ToArray() },
            "wrong relationship" => row with { References = ["desktopPlaylist"] },
            "missing mapper" or "wrong bson type" or "swap binding identities" or
                "missing import author relationship" or "missing import item relationship" or "missing Direct apply relationship" => row,
            _ => throw new ArgumentOutOfRangeException(nameof(fault))
        };
        var missingOperationLink = fault switch
        {
            "missing import author relationship" => "desktopNativeOutbox",
            "missing import item relationship" => "desktopNativeKey",
            "missing Direct apply relationship" => "desktopApply",
            _ => null
        };
        if (missingOperationLink is not null)
        {
            var operation = Array.FindIndex(mapped, item => item.Symbol == "desktopOperation");
            var shape = mapped[operation];
            mapped[operation] = shape with { References = shape.References.Where(reference =>
                !string.Equals(reference, missingOperationLink, StringComparison.Ordinal)).ToArray() };
        }
        void Verify()
        {
            Assert.True(mapped.Length == 17, "Load the exact 17 approved native mappers.");
            MatchesReplicaMapper(mapped, expected);
            using var desktop = new LiteDatabase(new MemoryStream());
            using var host = new LiteDatabase(new MemoryStream());
            foreach (var shape in mapped)
            {
                if (shape.Symbol is "desktopApply" or "hostNativeApply" or "desktopOperation") continue;
                var witness = witnesses.Single(item => item.Symbol == shape.Symbol);
                var controlledInput = witness.Paths.Concat(witness.KeySegments).Distinct(StringComparer.Ordinal)
                    .ToDictionary(path => path, path => FixtureValue(path, witness.Symbol), StringComparer.Ordinal);
                var payload = new BsonDocument();
                foreach (var path in shape.Fields)
                {
                    var value = fault == "wrong bson type" && shape.Symbol == "desktopNativeKey" && path == "NativeKey"
                        ? new BsonValue("bad-number") : controlledInput[path];
                    if (fault == "swap binding identities" && shape.Symbol == "desktopNativeBinding" && path is "LibraryId" or "LocalCatalogId")
                    {
                        value = controlledInput[path == "LibraryId" ? "LocalCatalogId" : "LibraryId"];
                    }
                    SetField(payload, path, value);
                }
                var ids = ReadKeySegments(shape.Key);
                if (ids.Length == 1)
                {
                    payload["_id"] = controlledInput[ids[0]];
                }
                else
                {
                    var compound = new BsonDocument();
                    foreach (var id in ids) compound[id] = controlledInput[id];
                    payload["_id"] = compound;
                }
                var database = shape.Role == "Desktop" ? desktop : host;
                var collection = database.GetCollection<BsonDocument>(shape.Name);
                collection.Insert(payload);
                var exactKey = witness.KeySegments.Length == 1
                    ? ProjectionWitness(witness.KeySegments[0], witness.Symbol)
                    : new BsonDocument(witness.KeySegments.ToDictionary(field => field,
                        field => ProjectionWitness(field, witness.Symbol), StringComparer.Ordinal));
                var reopened = collection.FindById(exactKey);
                Assert.NotNull(reopened);
                Assert.Equal(exactKey, reopened["_id"]);
                if (exactKey.IsDocument)
                {
                    Assert.Equal(witness.KeySegments, reopened["_id"].AsDocument.Keys);
                }
                foreach (var path in witness.Paths)
                {
                    var value = ReadField(reopened, path);
                    Assert.True(value.Type == ExpectedType(path) && value.Equals(ProjectionWitness(path, witness.Symbol)),
                        $"The scoped BSON value did not survive at {shape.Symbol}.{path}.");
                }
            }
        }
        if (rejection is null) Verify();
        else Assert.Contains(rejection, Assert.ThrowsAny<XunitException>(Verify).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Desktop", "", null)]
    [InlineData("Host", "", null)]
    [InlineData("Desktop", "infer legacy", "legacy occurrence")]
    [InlineData("Host", "drop during publication", "published explicit context")]
    public void PlaylistMapperKeepsExplicitAlbumAndLegacyNullInOrderedBson(string role, string fault, string? rejection)
    {
        var first = Guid.Parse("867a3a91-6692-4111-adae-30957992c893");
        var second = Guid.Parse("eb26f5c5-c107-47ba-a805-87bb699aac1a");
        var item = Guid.Parse("a0565a18-a3b5-428c-a876-936489f6313b");
        var album = Guid.Parse("3f2b27ee-cd03-4ba6-a0b8-e9e7a96cae98");
        var fields = new BsonArray
        {
            new BsonDocument { ["EntryId"] = first, ["TrackId"] = item, ["AlbumContextId"] = album },
            new BsonDocument { ["EntryId"] = second, ["TrackId"] = item }
        };
        var collection = role == "Desktop" ? "catalog_playlists" : "saved_playlists";
        var revision = role == "Desktop" ? "PlaylistRevision" : "Revision";
        using var db = new LiteDatabase(new MemoryStream());
        var drafts = db.GetCollection<BsonDocument>("playlist_drafts");
        var draftId = drafts.Insert(new BsonDocument
        {
            ["LibraryId"] = FixtureValue("LibraryId"), ["LocalCatalogId"] = FixtureValue("LocalCatalogId"),
            ["Entries"] = fields
        });
        var draft = drafts.FindById(draftId);
        Assert.Equal(FixtureValue("LocalCatalogId"), draft["LocalCatalogId"]);
        var agreement = Guid.Parse("b17be80b-c8fd-4eba-896a-f061f4bb93ab");
        var operationId = role == "Desktop" ? $"direct/{agreement:D}/origin-a/operation-1" : "origin-b/operation-2";
        var entriesToSend = draft["Entries"].AsArray;
        if (fault == "drop during publication") entriesToSend[0].AsDocument.Remove("AlbumContextId");
        var pending = db.GetCollection<BsonDocument>("pending_operations");
        pending.Insert(new BsonDocument
        {
            ["_id"] = operationId, ["DirectAgreementId"] = role == "Desktop" ? new BsonValue(agreement) : BsonValue.Null,
            ["LibraryId"] = draft["LibraryId"], ["Payload"] = new BsonDocument { ["Entries"] = entriesToSend }
        });
        var envelope = pending.FindById(operationId);
        Assert.Equal(role == "Desktop", envelope["DirectAgreementId"].IsGuid);
        if (role == "Desktop")
        {
            Assert.Equal(Guid.Parse(envelope["_id"].AsString.Split('/')[1]), envelope["DirectAgreementId"].AsGuid);
        }
        var published = envelope["Payload"].AsDocument["Entries"].AsArray;
        var records = db.GetCollection<BsonDocument>(collection);
        var id = records.Insert(new BsonDocument
        {
            ["LibraryId"] = envelope["LibraryId"], [revision] = 19L, ["Entries"] = published
        });
        var reopened = records.FindById(id);
        Assert.Equal(19L, reopened[revision].AsInt64);
        var observed = reopened["Entries"].AsArray.Select(value =>
        {
            var row = value.AsDocument;
            var stored = row["AlbumContextId"];
            var context = stored.IsGuid ? stored.AsGuid : fault == "infer legacy" ? album : (Guid?)null;
            return new Occurrence(row["EntryId"].AsGuid, row["TrackId"].AsGuid, context);
        }).ToArray();
        void Verify()
        {
            Assert.Contains(role, new[] { "Desktop", "Host" });
            Assert.True(observed[0] == new Occurrence(first, item, album), "The published explicit context must remain attached to its occurrence.");
            Assert.True(observed[1] == new Occurrence(second, item, null), "Do not infer an album for a legacy occurrence.");
        }
        if (rejection is null) Verify();
        else Assert.Contains(rejection, Assert.ThrowsAny<XunitException>(Verify).Message, StringComparison.Ordinal);
    }

    private static CollectionShape[] ParseFakeProjection() =>
        FakeProjection.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line =>
        {
            var fields = line.Trim().Split('|');
            return new CollectionShape(fields[0], fields[1], fields[2], fields[3],
                fields[4].Split(' ', StringSplitOptions.RemoveEmptyEntries), fields[5].Split(' ', StringSplitOptions.RemoveEmptyEntries));
        }).ToArray();

    private sealed record BsonWitness(string Symbol, string[] KeySegments, string[] Paths);

    private sealed record JournalScope(Guid LibraryId, Guid AgreementId, Guid OriginInstanceId, Guid OperationId);
    private sealed record ApprovedNativeFile(string Path, int Size, string Sha256, string Predicate);
    private sealed record ApprovedNativeIntent(JournalScope Scope, Guid CatalogId, Guid StableEntityId, string TargetKind,
        long ExpectedRevision, string Before, string Accepted, ApprovedNativeFile File);
    private sealed record JournalOwnerReadback(long NativeId, long NativeRevision, ApprovedNativeFile Media);
    private sealed record HistoricalCheckpoint(Guid Library, string Feed, long Revision, Guid? Snapshot, bool RequiresSnapshot);
    private sealed record HistoricalRating(Guid Library, Guid Track, int? Rating, long Revision);

    /// <summary>Exercises prepared and verified journal rows and typed historical reads through the owning schema.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities covers scoped key collisions, canonical digest changes, and absent historical state.</remarks>
    [Theory]
    [InlineData("Desktop", "", null)]
    [InlineData("Host", "", null)]
    [InlineData("Host", "missing file verification", "exact file verification")]
    [InlineData("Desktop", "skip outcome digest", "versioned desktop readback and digest")]
    [InlineData("Host", "omit intent version", "Int32 approved intent version")]
    [InlineData("Desktop", "incorrect intent version", "Int32 approved intent version")]
    [InlineData("Desktop", "digest ignores approved field", "canonical approved intent digest")]
    [InlineData("Host", "missing approved origin", "exact typed approved intent")]
    [InlineData("Desktop", "operation-only key", "exact compound journal identity")]
    [InlineData("Host", "require new snapshot flag", "historical checkpoint must remain readable")]
    [InlineData("Desktop", "replace cleared rating", "historical accepted rating clear")]
    public void NativeJournalOwnsCanonicalIntentAndVerifiedFile(string role, string fault, string? rejection)
    {
        const string digest = "F44E842A817F6FDD5414C0E1F4964936C3F11B1936AA49B8438EA60E2A4DF768";
        var keys = new JournalScope(Guid.Parse("c965ca63-0c9d-4fd8-80be-e3a4737c58ed"), Guid.Parse("37d56990-b650-49c5-9bdd-587ec17aa2ef"),
            Guid.Parse("d331f98a-5222-4d76-b483-7acbf2506fc8"), Guid.Parse("3f27daac-d6b5-4fe5-8fe1-c08f893e726f"));
        var catalog = Guid.Parse("fb32b989-18f8-4e6c-965a-445a71e51784");
        var entity = Guid.Parse("5bc1d55c-e18d-4ae2-8ef8-efcf072b995f");
        var input = new ApprovedNativeIntent(keys, catalog, entity, "Item", 18, "Old", "Reviewed",
            new("Records/19.flac", 4096, digest, "verified-sha256"));
        var actualOwner = new JournalOwnerReadback(role == "Desktop" ? 19 : 74, role == "Desktop" ? 19 : 23,
            new("Records/19.flac", 4096, digest, "verified-sha256"));
        const string desktopReadback = """
            {"NativeId":19,"NativeRevision":19,"Media":{"Path":"Records/19.flac","Size":4096,"Sha256":"F44E842A817F6FDD5414C0E1F4964936C3F11B1936AA49B8438EA60E2A4DF768","Predicate":"verified-sha256"}}
            """;
        const string canonical = """
            {"Scope":{"LibraryId":"c965ca63-0c9d-4fd8-80be-e3a4737c58ed","AgreementId":"37d56990-b650-49c5-9bdd-587ec17aa2ef","OriginInstanceId":"d331f98a-5222-4d76-b483-7acbf2506fc8","OperationId":"3f27daac-d6b5-4fe5-8fe1-c08f893e726f"},"CatalogId":"fb32b989-18f8-4e6c-965a-445a71e51784","StableEntityId":"5bc1d55c-e18d-4ae2-8ef8-efcf072b995f","TargetKind":"Item","ExpectedRevision":18,"Before":"Old","Accepted":"Reviewed","File":{"Path":"Records/19.flac","Size":4096,"Sha256":"F44E842A817F6FDD5414C0E1F4964936C3F11B1936AA49B8438EA60E2A4DF768","Predicate":"verified-sha256"}}
            """;
        var otherId = Guid.Parse("76af8be6-7661-445c-94d4-ef9efe72f0f9");
        var other = input with { Scope = keys with { AgreementId = otherId } };
        var agreedFields = new BsonDocument
        {
            ["LibraryId"] = keys.LibraryId, ["AgreementId"] = keys.AgreementId,
            ["OriginInstanceId"] = keys.OriginInstanceId, ["OperationId"] = keys.OperationId
        };
        var otherFields = new BsonDocument
        {
            ["LibraryId"] = keys.LibraryId, ["AgreementId"] = otherId,
            ["OriginInstanceId"] = keys.OriginInstanceId, ["OperationId"] = keys.OperationId
        };
        var path = new BsonDocument { ["LibraryId"] = keys.LibraryId, ["StableTrackId"] = entity };
        using var storage = new LiteDatabase(new MemoryStream());
        var journal = storage.GetCollection<BsonDocument>("native_apply_journal");
        journal.Insert(MapJournal(role, input, readback: null, fault));
        if (fault != "operation-only key") journal.Insert(MapJournal(role, other, readback: null, fault));
        var checkpoints = storage.GetCollection<BsonDocument>("sync_checkpoints");
        checkpoints.Insert(new BsonDocument { ["_id"] = "legacy", ["LibraryId"] = keys.LibraryId, ["Feed"] = "catalog", ["AppliedRevision"] = 7L });
        var ratings = storage.GetCollection<BsonDocument>("accepted_track_ratings");
        ratings.Insert(new BsonDocument { ["_id"] = path, ["Rating"] = BsonValue.Null, ["AcceptedTrackRevision"] = 18L });
        void Verify()
        {
            var prepared = journal.FindById(agreedFields);
            var alternate = journal.FindById(otherFields);
            Assert.True(prepared is not null && alternate is not null,
                "Reopen by the exact compound journal identity even when the operation ID is shared.");
            Assert.Equal(agreedFields, prepared!["_id"].AsDocument);
            Assert.Equal(otherFields, alternate!["_id"].AsDocument);
            Assert.Equal("Prepared", prepared["State"].AsString);
            Assert.True(prepared["VerifiedOutcome"].IsNull);
            var appliedOk = journal.Update(MapJournal(role, input, actualOwner, fault));
            Assert.True(appliedOk);
            var applied = journal.FindById(agreedFields);
            Assert.Equal("Applied", applied["State"].AsString);
            Assert.True(prepared["ApprovedIntentVersion"].IsInt32 && prepared["ApprovedIntentVersion"].AsInt32 == 1 &&
                applied["ApprovedIntentVersion"].IsInt32 && applied["ApprovedIntentVersion"].AsInt32 == 1,
                "Prepared and Applied rows must retain the exact Int32 approved intent version.");
            Assert.True(ReadApprovedIntent(prepared["ApprovedIntent"].AsDocument) == input &&
                ReadApprovedIntent(applied["ApprovedIntent"].AsDocument) == input &&
                ReadApprovedIntent(alternate["ApprovedIntent"].AsDocument) == other,
                "Prepared and applied rows must preserve the exact typed approved intent.");
            var targetChanged = input with { Accepted = "Other" };
            var fileChanged = input with { File = input.File with { Size = 8192 } };
            Assert.True(prepared["ApprovedIntentDigest"].AsString == Hash(canonical) &&
                applied["ApprovedIntentDigest"].AsString == Hash(canonical) &&
                alternate["ApprovedIntentDigest"].AsString == Hash(canonical.Replace("37d56990-b650-49c5-9bdd-587ec17aa2ef", "76af8be6-7661-445c-94d4-ef9efe72f0f9", StringComparison.Ordinal)) &&
                MapJournal(role, targetChanged, readback: null, fault)["ApprovedIntentDigest"].AsString == Hash(canonical.Replace("\"Reviewed\"", "\"Other\"", StringComparison.Ordinal)) &&
                MapJournal(role, fileChanged, readback: null, fault)["ApprovedIntentDigest"].AsString == Hash(canonical.Replace("4096", "8192", StringComparison.Ordinal)),
                "The canonical approved intent digest must cover approved values, scope, and file changes independently.");
            var outcome = applied["VerifiedOutcome"].AsDocument;
            Assert.Equal(role == "Desktop" ? 19L : 74L, outcome["NativeId"].AsInt64);
            Assert.Equal(role == "Desktop" ? 19L : 23L, outcome["NativeRevision"].AsInt64);
            if (role == "Desktop")
            {
                Assert.True(outcome["Version"].IsInt32 && outcome["Version"].AsInt32 == 1 &&
                    outcome["ReadbackDigest"].IsString && outcome["ReadbackDigest"].AsString == Hash(desktopReadback),
                    "The journal must retain the versioned desktop readback and digest.");
            }
            var media = outcome["FileReadback"];
            Assert.True(media.IsDocument && media.AsDocument["Path"].AsString == "Records/19.flac" &&
                media.AsDocument["Size"].AsInt32 == 4096 && media.AsDocument["Sha256"].AsString == digest,
                "An applied native outcome must carry exact file verification.");
            Assert.True(ReadHistoricalCheckpoint(checkpoints.FindById("legacy"), fault) ==
                new HistoricalCheckpoint(keys.LibraryId, "catalog", 7, null, false),
                "The historical checkpoint must remain readable with absent snapshot state.");
            Assert.True(ReadHistoricalRating(ratings.FindById(path), fault) == new HistoricalRating(keys.LibraryId, entity, null, 18),
                "The historical accepted rating clear must remain a typed null for its exact key.");
        }
        if (rejection is null) Verify();
        else Assert.Contains(rejection, Assert.ThrowsAny<XunitException>(Verify).Message, StringComparison.Ordinal);
    }

    /// <summary>Maps the complete scoped approved intent and the verified readback into the owning document.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities requires exact compound identity and recoverable intent.</remarks>
    /// <param name="role">The owning desktop or host store role.</param>
    /// <param name="input">The complete approved intent, including its scope and effects.</param>
    /// <param name="readback">The independently verified native and file owner results, when available.</param>
    /// <param name="fault">A deliberate mapper fault for the negative cases.</param>
    /// <returns>The BSON journal row.</returns>
    private static BsonDocument MapJournal(string role, ApprovedNativeIntent input, JournalOwnerReadback? readback, string fault)
    {
        var key = new BsonDocument { ["LibraryId"] = input.Scope.LibraryId, ["AgreementId"] = input.Scope.AgreementId,
            ["OriginInstanceId"] = input.Scope.OriginInstanceId, ["OperationId"] = input.Scope.OperationId };
        var exact = fault == "missing approved origin" ? input with { Scope = input.Scope with { OriginInstanceId = Guid.Empty } } : input;
        var digestInput = fault == "digest ignores approved field" ? input with { Accepted = "Reviewed" } : input;
        var payload = new BsonDocument(key)
        {
            ["OriginInstanceId"] = exact.Scope.OriginInstanceId, ["LocalCatalogId"] = exact.CatalogId,
            ["TargetKind"] = exact.TargetKind, ["StableEntityId"] = exact.StableEntityId, ["ExpectedRevision"] = exact.ExpectedRevision,
            ["BeforeValues"] = new BsonDocument { ["Title"] = exact.Before },
            ["AcceptedValues"] = new BsonDocument { ["Title"] = exact.Accepted },
            ["FileEffect"] = new BsonDocument { ["Path"] = exact.File.Path, ["Size"] = exact.File.Size,
                ["Sha256"] = exact.File.Sha256, ["Predicate"] = exact.File.Predicate }
        };
        var row = new BsonDocument(key)
        {
            ["_id"] = fault == "operation-only key" ? new BsonValue(input.Scope.OperationId) : key,
            ["TargetKind"] = input.TargetKind, ["StableEntityId"] = input.StableEntityId,
            ["Owner"] = role, ["State"] = readback is null ? "Prepared" : "Applied",
            ["ApprovedIntent"] = payload, ["ApprovedIntentDigest"] = Hash(JsonSerializer.Serialize(digestInput))
        };
        if (fault != "omit intent version") row["ApprovedIntentVersion"] = fault == "incorrect intent version" ? 2 : 1;
        if (readback is not null)
        {
            var outcome = new BsonDocument { ["NativeId"] = readback.NativeId, ["NativeRevision"] = readback.NativeRevision };
            if (role == "Desktop" && fault != "skip outcome digest")
            {
                outcome["Version"] = 1;
                outcome["ReadbackDigest"] = Hash(JsonSerializer.Serialize(readback));
            }
            if (fault != "missing file verification")
            {
                outcome["FileReadback"] = new BsonDocument { ["Path"] = readback.Media.Path, ["Size"] = readback.Media.Size,
                    ["Sha256"] = readback.Media.Sha256 };
            }
            row["VerifiedOutcome"] = outcome;
        }
        return row;
    }

    private sealed record PendingOperationIdentity(Guid Origin, Guid Operation, Guid? DirectAgreement, Guid Library);

    /// <summary>Provides the reviewed save content and accepted revisions for an independently identified playlist.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities keeps the payload, playlist revision and source revision distinct.</remarks>
    private sealed record PlaylistPublication(Guid PlaylistId, string Name, long DraftRevision, long PlaylistRevision,
        long SourceRevision, Occurrence[] Entries);

    /// <summary>Reopens both complete save operations by their exact keys and verifies publication after closing and reopening each role's store.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities distinguishes ordinary and Direct-scoped operations, checks the typed payload version, and requires the role-specific published fields.</remarks>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities rejects malformed legacy contexts in each destination after validating both pending saves.</remarks>
    [Theory]
    [InlineData("", null)]
    [InlineData("publish BSON null for legacy context", null)]
    [InlineData("drop direct prefix", "full operation key")]
    [InlineData("replace operation origin", "exact typed operation identity")]
    [InlineData("remove playlist payload", "exact ordered playlist payload")]
    [InlineData("omit playlist payload version", "playlist payload must have Int32 Version 1")]
    [InlineData("change playlist payload version", "playlist payload must have Int32 Version 1")]
    [InlineData("widen playlist payload version", "playlist payload must have Int32 Version 1")]
    [InlineData("drop host playlist name", "exact Host playlist name")]
    [InlineData("drop desktop playlist name", "exact Desktop playlist name")]
    [InlineData("drop host playlist revision", "Host playlist must retain its Int64 Revision")]
    [InlineData("drop desktop source revision", "Desktop playlist must retain its Int64 SourceRevision")]
    [InlineData("swap desktop playlist revisions", "Desktop playlist must retain its Int64 PlaylistRevision")]
    [InlineData("route host playlist to desktop", "assigned owning store")]
    [InlineData("drop published context", "exact ordered published playlist")]
    [InlineData("replace published album identity", "exact published album Guid")]
    [InlineData("publish string legacy context to host", "Host legacy AlbumContextId must be absent or BSON null")]
    [InlineData("publish string legacy context to desktop", "Desktop legacy AlbumContextId must be absent or BSON null")]
    public void PendingPlaylistOperationsReopenByCompleteIdentity(string fault, string? rejection)
    {
        var ordinary = new PendingOperationIdentity(Guid.Parse("bef58fc3-5729-4f4e-8315-2e3dc3b00b2a"), Guid.Parse("952c666f-4a13-435c-9921-aacebefb1612"),
            null, Guid.Parse("c6ddb285-12da-4e3b-a473-f52c74aa0030"));
        var direct = ordinary with { DirectAgreement = Guid.Parse("85f99165-cf62-4620-a35f-d0474074119f") };
        var track = Guid.Parse("48919dd6-14f0-40f3-959a-9fa5266e50ab");
        var album = Guid.Parse("54f14d9a-8aec-4d6c-97de-2bdc71b44d5c");
        Occurrence[] entries =
        [
            new(Guid.Parse("fa1d8c48-c2b4-4f92-b454-ef6cc1da348f"), track, album),
            new(Guid.Parse("5784ba6b-751a-434d-88eb-ff9102ea9460"), track, null)
        ];
        var hostPlaylist = new PlaylistPublication(Guid.Parse("67fef1f1-7df7-4e89-ae42-de7ab576d3f1"), "Late night", 6, 21, 43, entries);
        var desktopPlaylist = new PlaylistPublication(Guid.Parse("18103fc7-c547-4cf4-8406-b71aacc3a675"), "Shared morning", 8, 25, 74, entries);
        var directory = Directory.CreateTempSubdirectory("beets-mock-playlist-publication-");
        var pendingPath = Path.Combine(directory.FullName, "pending.db");
        var hostPath = Path.Combine(directory.FullName, "host.db");
        var desktopPath = Path.Combine(directory.FullName, "desktop.db");

        try
        {
            using (var pending = new LiteDatabase(pendingPath))
            {
                var operations = pending.GetCollection<BsonDocument>("pending_operations");
                operations.Insert(MapPendingOperation(ordinary, hostPlaylist, fault));
                operations.Upsert(MapPendingOperation(direct, desktopPlaylist, fault));
                operations.Insert(new BsonDocument
                {
                    ["_id"] = "historical-rating", ["RatingIntent"] = """{"Rating":3,"NativeRevision":19}""",
                    ["RatingReceipt"] = """{"AcceptedRating":3,"NativeRevision":19}"""
                });
            }

            if (rejection is null) Verify();
            else Assert.Contains(rejection, Assert.ThrowsAny<XunitException>(Verify).Message, StringComparison.Ordinal);
        }
        finally
        {
            directory.Delete(recursive: true);
        }

        void Verify()
        {
            using var pending = new LiteDatabase(pendingPath);
            var operations = pending.GetCollection<BsonDocument>("pending_operations");
            var local = operations.FindById("bef58fc357294f4e83152e3dc3b00b2a/952c666f4a13435c9921aacebefb1612");
            var shared = operations.FindById("direct/85f99165cf624620a35fd0474074119f/bef58fc357294f4e83152e3dc3b00b2a/952c666f4a13435c9921aacebefb1612");
            Assert.True(local is not null && shared is not null, "Both records must reopen by their full operation key.");
            Assert.True(ReadPending(local!) == ordinary && ReadPending(shared!) == direct, "Both paths must preserve the exact typed operation identity.");
            AssertDiscriminants("desktopOperation", operations.FindById("historical-rating"));
            foreach (var (row, playlist) in new[] { (local!, hostPlaylist), (shared!, desktopPlaylist) })
            {
                var payload = row["Payload"];
                Assert.True(payload.IsDocument, "The operation must retain the exact ordered playlist payload.");
                Assert.True(FieldEquals(payload.AsDocument["Version"], BsonType.Int32, new BsonValue(1)),
                    "The playlist payload must have Int32 Version 1.");
                AssertPlaylistPayload(row, playlist);
            }

            var hostDestination = fault == "route host playlist to desktop" ? desktopPath : hostPath;
            LandPublication(hostDestination, local!, isDesktop: false, fault);
            LandPublication(desktopPath, shared!, isDesktop: true, fault);

            using var host = new LiteDatabase(hostPath);
            using var desktop = new LiteDatabase(desktopPath);
            var hostRecords = host.GetCollection<BsonDocument>("saved_playlists");
            var desktopRecords = desktop.GetCollection<BsonDocument>("catalog_playlists");
            AssertPublication(hostRecords.FindById(hostPlaylist.PlaylistId), ordinary.Library, hostPlaylist, isDesktop: false);
            AssertPublication(desktopRecords.FindById(desktopPlaylist.PlaylistId), direct.Library, desktopPlaylist, isDesktop: true);
            Assert.Equal(1, hostRecords.Count());
            Assert.Equal(1, desktopRecords.Count());
            Assert.False(host.CollectionExists("catalog_playlists"));
            Assert.False(desktop.CollectionExists("saved_playlists"));
        }
    }

    /// <summary>Writes the exact typed operation identity and Direct prefix when one is authorized.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities preserves independent operation identities across routes.</remarks>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities writes typed save content and accepted revisions for durable publication.</remarks>
    /// <param name="scope">The full ordinary or Direct operation identity.</param>
    /// <param name="playlist">The owning playlist, approved occurrences and accepted revisions.</param>
    /// <param name="fault">The deliberately incorrect behavior for an expected-negative case.</param>
    /// <returns>The typed pending operation document.</returns>
    private static BsonDocument MapPendingOperation(PendingOperationIdentity scope, PlaylistPublication playlist, string fault)
    {
        var ordinary = $"{scope.Origin:N}/{scope.Operation:N}";
        var key = scope.DirectAgreement is { } direct && fault != "drop direct prefix" ? $"direct/{direct:N}/{ordinary}" : ordinary;
        var result = new BsonDocument
        {
            ["_id"] = key, ["LibraryId"] = scope.Library, ["OriginInstanceId"] = fault == "replace operation origin" ? Guid.Empty : scope.Origin,
            ["OperationId"] = scope.Operation, ["DirectAgreementId"] = scope.DirectAgreement is { } agreement ? new BsonValue(agreement) : BsonValue.Null,
            ["CommandType"] = "SavePlaylist", ["State"] = "Accepted"
        };
        if (fault != "remove playlist payload")
        {
            var ordered = playlist.Entries.Select(entry =>
            {
                var record = new BsonDocument { ["EntryId"] = entry.Entry, ["TrackId"] = entry.Track };
                if (entry.AlbumContext is { } album) record["AlbumContextId"] = album;
                return record;
            });
            var payload = new BsonDocument
            {
                ["DraftRevision"] = playlist.DraftRevision, ["PlaylistId"] = playlist.PlaylistId, ["Name"] = playlist.Name,
                ["Entries"] = new BsonArray(ordered), ["CommittedPlaylistId"] = playlist.PlaylistId,
                ["CommittedRevision"] = playlist.PlaylistRevision, ["CommittedDraftRevision"] = playlist.DraftRevision,
                ["CommittedFeedRevision"] = playlist.SourceRevision
            };
            if (fault != "omit playlist payload version")
            {
                payload["Version"] = fault switch
                {
                    "change playlist payload version" => new BsonValue(2),
                    "widen playlist payload version" => new BsonValue(1L),
                    _ => new BsonValue(1)
                };
            }
            result["Payload"] = payload;
        }
        return result;
    }

    /// <summary>Publishes the persisted save to the requested role-owned database, closing it before readback.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities verifies publication from both complete command identities.</remarks>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities persists the approved name and role-specific revisions in the independent owning store.</remarks>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities injects context type corruption only into the selected destination after pending validation.</remarks>
    /// <param name="path">The path of the role-owned store.</param>
    /// <param name="operation">The exact pending operation reopened by its full key.</param>
    /// <param name="isDesktop">Whether the destination uses the Desktop playlist field names.</param>
    /// <param name="fault">The deliberately incorrect mapping for an expected-negative case.</param>
    private static void LandPublication(string path, BsonDocument operation, bool isDesktop, string fault)
    {
        var payload = operation["Payload"].AsDocument;
        var entries = payload["Entries"].AsArray;
        if (fault == "drop published context") entries[0].AsDocument["AlbumContextId"] = BsonValue.Null;
        if (fault == "replace published album identity")
            entries[0].AsDocument["AlbumContextId"] = Guid.Parse("98a7113d-6c35-4e06-a904-1087506baeda");
        if (fault == "publish BSON null for legacy context") entries[1].AsDocument["AlbumContextId"] = BsonValue.Null;
        if (fault == (isDesktop ? "publish string legacy context to desktop" : "publish string legacy context to host"))
            entries[1].AsDocument["AlbumContextId"] = entries[0].AsDocument["AlbumContextId"].AsGuid.ToString("D");
        var publication = new BsonDocument { ["_id"] = payload["CommittedPlaylistId"], ["LibraryId"] = operation["LibraryId"], ["Entries"] = entries };
        if (!(isDesktop ? fault == "drop desktop playlist name" : fault == "drop host playlist name"))
            publication["Name"] = payload["Name"];
        if (isDesktop)
        {
            var swapped = fault == "swap desktop playlist revisions";
            publication["PlaylistRevision"] = payload[swapped ? "CommittedFeedRevision" : "CommittedRevision"];
            if (fault != "drop desktop source revision")
                publication["SourceRevision"] = payload[swapped ? "CommittedRevision" : "CommittedFeedRevision"];
        }
        else if (fault != "drop host playlist revision")
        {
            publication["Revision"] = payload["CommittedRevision"];
        }
        using var destination = new LiteDatabase(path);
        destination.GetCollection<BsonDocument>(isDesktop ? "catalog_playlists" : "saved_playlists").Insert(publication);
    }

    /// <summary>Checks the reviewed name, accepted revisions and exact ordered occurrences in the reopened pending payload.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities carries the complete playlist save forward from the exact operation key.</remarks>
    private static void AssertPlaylistPayload(BsonDocument operation, PlaylistPublication expected)
    {
        var payload = operation["Payload"].AsDocument;
        Assert.True(FieldEquals(operation["CommandType"], BsonType.String, new BsonValue("SavePlaylist")) &&
            FieldEquals(operation["State"], BsonType.String, new BsonValue("Accepted")) &&
            FieldEquals(payload["PlaylistId"], BsonType.Guid, new BsonValue(expected.PlaylistId)) &&
            FieldEquals(payload["Name"], BsonType.String, new BsonValue(expected.Name)) &&
            FieldEquals(payload["DraftRevision"], BsonType.Int64, new BsonValue(expected.DraftRevision)) &&
            FieldEquals(payload["CommittedPlaylistId"], BsonType.Guid, new BsonValue(expected.PlaylistId)) &&
            FieldEquals(payload["CommittedRevision"], BsonType.Int64, new BsonValue(expected.PlaylistRevision)) &&
            FieldEquals(payload["CommittedDraftRevision"], BsonType.Int64, new BsonValue(expected.DraftRevision)) &&
            FieldEquals(payload["CommittedFeedRevision"], BsonType.Int64, new BsonValue(expected.SourceRevision)) &&
            payload["Entries"].IsArray && payload["Entries"].AsArray.Count == expected.Entries.Length &&
            !payload["Entries"].AsArray[1].AsDocument.ContainsKey("AlbumContextId") &&
            ReadPublishedOccurrences(payload["Entries"].AsArray).SequenceEqual(expected.Entries),
            "The operation must retain the exact ordered playlist payload.");
    }

    /// <summary>Checks the typed fields in the playlist document from the reopened role-owned database.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities distinguishes Host Revision from Desktop PlaylistRevision and SourceRevision.</remarks>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities verifies raw destination AlbumContextId type and value for every ordered occurrence.</remarks>
    private static void AssertPublication(BsonDocument? publication, Guid library, PlaylistPublication expected, bool isDesktop)
    {
        var role = isDesktop ? "Desktop" : "Host";
        Assert.True(publication is not null, $"The {role} playlist must be present in its assigned owning store.");
        Assert.True(FieldEquals(publication!["_id"], BsonType.Guid, new BsonValue(expected.PlaylistId)) &&
            FieldEquals(publication["LibraryId"], BsonType.Guid, new BsonValue(library)), "The publication must retain the exact playlist and library.");
        Assert.True(FieldEquals(publication["Name"], BsonType.String, new BsonValue(expected.Name)), $"The publication must retain the exact {role} playlist name.");
        if (isDesktop)
        {
            Assert.True(FieldEquals(publication["PlaylistRevision"], BsonType.Int64, new BsonValue(expected.PlaylistRevision)),
                "The Desktop playlist must retain its Int64 PlaylistRevision.");
            Assert.True(FieldEquals(publication["SourceRevision"], BsonType.Int64, new BsonValue(expected.SourceRevision)),
                "The Desktop playlist must retain its Int64 SourceRevision.");
            Assert.False(publication.ContainsKey("Revision"));
        }
        else
        {
            Assert.True(FieldEquals(publication["Revision"], BsonType.Int64, new BsonValue(expected.PlaylistRevision)),
                "The Host playlist must retain its Int64 Revision.");
            Assert.False(publication.ContainsKey("PlaylistRevision"));
            Assert.False(publication.ContainsKey("SourceRevision"));
        }
        Assert.True(publication["Entries"].IsArray && publication["Entries"].AsArray.Count == expected.Entries.Length,
            $"The {role} store must retain the exact ordered published playlist.");
        var entries = publication["Entries"].AsArray;
        for (var index = 0; index < expected.Entries.Length; index++)
        {
            var occurrence = expected.Entries[index];
            Assert.True(entries[index].IsDocument, $"The {role} store must retain the exact ordered published playlist.");
            var record = entries[index].AsDocument;
            Assert.True(FieldEquals(record["EntryId"], BsonType.Guid, new BsonValue(occurrence.Entry)) &&
                FieldEquals(record["TrackId"], BsonType.Guid, new BsonValue(occurrence.Track)),
                $"The {role} store must retain the exact ordered published playlist.");
            if (occurrence.AlbumContext is { } album)
            {
                Assert.True(FieldEquals(record["AlbumContextId"], BsonType.Guid, new BsonValue(album)),
                    $"The {role} store must retain the exact ordered published playlist with the exact published album Guid.");
            }
            else
            {
                Assert.True(!record.ContainsKey("AlbumContextId") || record["AlbumContextId"].Type == BsonType.Null,
                    $"{role} legacy AlbumContextId must be absent or BSON null.");
            }
        }
    }

    /// <summary>Compares the persisted BSON type and value without numeric widening.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities requires Int32 versions and Int64 revisions at their recorded field boundaries.</remarks>
    private static bool FieldEquals(BsonValue actual, BsonType type, BsonValue expected) => actual.Type == type && actual.Equals(expected);

    /// <summary>Reads ordered playlist entries without inferring an absent legacy Album context.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities preserves explicit and null context after publication.</remarks>
    private static Occurrence[] ReadPublishedOccurrences(BsonArray entries) => entries.Select(value =>
    {
        var row = value.AsDocument;
        return new Occurrence(row["EntryId"].AsGuid, row["TrackId"].AsGuid,
            row["AlbumContextId"].IsGuid ? row["AlbumContextId"].AsGuid : null);
    }).ToArray();

    /// <summary>Reads the operation's typed origin, operation, scope and optional agreement.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities checks typed identity as well as the exact document key.</remarks>
    private static PendingOperationIdentity ReadPending(BsonDocument row) =>
        new(row["OriginInstanceId"].AsGuid, row["OperationId"].AsGuid,
            row["DirectAgreementId"].IsGuid ? row["DirectAgreementId"].AsGuid : null, row["LibraryId"].AsGuid);

    /// <summary>Reads the full approved intent from persisted BSON.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities compares typed scope, input values and file effects independently of the digest.</remarks>
    private static ApprovedNativeIntent ReadApprovedIntent(BsonDocument row)
    {
        var scope = new JournalScope(row["LibraryId"].AsGuid, row["AgreementId"].AsGuid,
            row["OriginInstanceId"].AsGuid, row["OperationId"].AsGuid);
        var media = row["FileEffect"].AsDocument;
        return new(scope, row["LocalCatalogId"].AsGuid, row["StableEntityId"].AsGuid, row["TargetKind"].AsString,
            row["ExpectedRevision"].AsInt64, row["BeforeValues"].AsDocument["Title"].AsString, row["AcceptedValues"].AsDocument["Title"].AsString,
            new(media["Path"].AsString, media["Size"].AsInt32, media["Sha256"].AsString, media["Predicate"].AsString));
    }

    /// <summary>Applies the optional snapshot defaults to old checkpoints.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities keeps persisted historical checkpoints readable.</remarks>
    private static HistoricalCheckpoint? ReadHistoricalCheckpoint(BsonDocument row, string fault)
    {
        if (fault == "require new snapshot flag" && !row.ContainsKey("SnapshotRequired")) return null;
        return new(row["LibraryId"].AsGuid, row["Feed"].AsString, row["AppliedRevision"].AsInt64,
            row["LastSnapshotId"].IsGuid ? row["LastSnapshotId"].AsGuid : null,
            row["SnapshotRequired"].IsBoolean && row["SnapshotRequired"].AsBoolean);
    }

    /// <summary>Reads an accepted historical rating, including an explicit clear, at its composite key.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities preserves historical rating state on both owners.</remarks>
    private static HistoricalRating ReadHistoricalRating(BsonDocument row, string fault)
    {
        var key = row["_id"].AsDocument;
        return new(key["LibraryId"].AsGuid, key["StableTrackId"].AsGuid,
            row["Rating"].IsNull ? (fault == "replace cleared rating" ? 1 : null) : row["Rating"].AsInt32,
            row["AcceptedTrackRevision"].AsInt64);
    }

    private static string Hash(string input) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input)));

    private static BsonWitness[] ReadExpectedBson() =>
        ExpectedBson.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line =>
        {
            var parts = line.Trim().Split('|');
            return new BsonWitness(parts[0], parts[1].Split(' '), parts[2].Split(' '));
        }).ToArray();

    private static CollectionShape[] ReadApprovedInventory(BsonWitness[] witnesses)
    {
        using var source = typeof(NativeReplicaC4ProjectionMockTests).Assembly.GetManifestResourceStream("NativeReplica.C4Inventory");
        using var inventory = JsonDocument.Parse(Assert.IsAssignableFrom<Stream>(source));
        var expected = new List<CollectionShape>();
        foreach (var witness in witnesses)
        {
            var row = Assert.Single(inventory.RootElement.EnumerateArray(),
                element => element.GetProperty("symbol").GetString() == witness.Symbol);
            var definition = row.GetProperty("documentShape").GetString()!;
            var role = row.GetProperty("role").GetString()!;
            var collection = row.GetProperty("collection").GetString()!;
            var key = definition.Split(". ", 2, StringSplitOptions.None)[0][5..];
            if (witness.Symbol == "desktopOperation") key = key.Split(", both Guid", StringSplitOptions.None)[0];
            if (witness.Symbol == "desktopCheckpoint") key = key.Split(';')[0];
            if (witness.Symbol == "desktopRating" || witness.Symbol == "hostRating") key = key.Split(", both Guid", StringSplitOptions.None)[0];
            foreach (var path in witness.Paths) Assert.Matches($@"(?<!\w){Regex.Escape(path.Split('.')[^1])}(?!\w)", definition);
            expected.Add(new(witness.Symbol, role, collection, key,
                witness.Paths, row.GetProperty("relationships").EnumerateArray()
                    .Select(edge => edge.GetProperty("to").GetString()!).ToArray()));
        }
        return expected.ToArray();
    }

    private static string[] ReadKeySegments(string key)
    {
        if (key[0] != '(') return [key.Split(' ')[0]];
        return key[1..key.IndexOf(')', StringComparison.Ordinal)].Split(", ", StringSplitOptions.None);
    }

    /// <summary>Supplies typed scenario values for the mock record projections.</summary>
    /// <remarks>2026-12-05: Different identities and revisions let TR-RECORDS-ARCH-001#ac-litedb-c4-entities detect swapped members.</remarks>
    private static BsonValue FixtureValue(string field, string symbol = "")
    {
        var name = field.Split('.')[^1];
        var identitySuffix = name switch
        {
            "ProfileId" => 1,
            "LibraryId" => 2,
            "LocalCatalogId" => 3,
            "MigrationReviewId" => 4,
            "StableEntityId" => 5,
            "AgreementId" => 6,
            "PeerInstanceId" => 7,
            "OriginInstanceId" => 8,
            "OperationId" => 9,
            "ReviewId" => 10,
            "BatchId" => 11,
            "ConflictId" => 12,
            "ResolutionOperationId" => 13,
            "StableTrackId" => 14,
            "DirectAgreementId" => 15,
            "EntryId" => 16,
            "TrackId" => 17,
            "AlbumContextId" => 18,
            "PlaylistId" => 19,
            "DraftId" => 20,
            "InstanceId" => 21,
            "FirstOriginId" => 22,
            "FirstOperationId" => 23,
            "SecondOriginId" => 24,
            "SecondOperationId" => 25,
            _ => 0
        };
        if (identitySuffix != 0) return Guid.Parse($"63b1ed9d-32fe-4374-aa94-2247d9f21d{identitySuffix:x2}");
        if (name == "State") return symbol.EndsWith("Conflict", StringComparison.Ordinal) ? "Pending" : "Active";
        return name switch
        {
            "Revision" => 53L,
            "NativeKey" => 19L,
            "LastObservedRevision" => 16L,
            "ApprovalRevision" => 17L,
            "ApprovedBaselineRevision" => 11L,
            "AcceptedTrackRevision" => 20L,
            "AppliedRevision" => 37L,
            "SourceRevision" => 55L,
            "PlaylistRevision" => 14L,
            "ExpectedHostRevision" => 58L,
            "DraftRevision" => 32L,
            "PublishedRevision" => 49L,
            "AgreementRevision" => 62L,
            "ConfigPath" => "/catalogs/music/config.yaml",
            "CatalogPath" => "/catalogs/music/library.db",
            "MusicRoot" => "/catalogs/media",
            "Feed" => "catalog",
            "catalog" => "catalog",
            "Name" => "Friday Favorites",
            "ProposedName" => "Sunday Favorites",
            "Transport" => "Direct",
            "EntityKind" => "Item",
            "TargetKind" => "Item",
            "CapabilityDigest" => "A177406A9E8C553F5E84E43FC9A271B376BC65E1A7E4C79E9865C42E668947A6",
            "NativeIdentityDigest" => "14E24475DF5BB55FB80C91F970F4EE4D8190DA4B8527ACF8563C6B389455DA0B",
            "ApprovedScopeDigest" => "70DC0F0E8358B18C19F02B979AD97366EDF100C198D62BE2EC7C1D3E5803CF3A",
            "ScopeDigest" => "DFE8064985D2B7D6AFBDC80DCEC5302819AB41E136C0517AB920B76217D8FA06",
            "Rating" or "ApprovedIntentVersion" => 3,
            "SnapshotRequired" => false,
            "RatingIntent" => """{"Rating":3,"NativeRevision":19}""",
            "RatingReceipt" => """{"AcceptedRating":3,"NativeRevision":19}""",
            "Intent" => new BsonDocument
            {
                ["LibraryId"] = FixtureValue("LibraryId"), ["LocalCatalogId"] = FixtureValue("LocalCatalogId"),
                ["StableEntityId"] = FixtureValue("StableEntityId"), ["ExpectedRevision"] = 11L,
                ["AcceptedFields"] = new BsonDocument { ["Title"] = "Reviewed title" },
                ["FileEffect"] = new BsonDocument { ["RelativePath"] = "artist/fixture.flac", ["Digest"] = FixtureValue("NativeIdentityDigest"),
                    ["ReadbackPredicate"] = "match-reviewed-file" }
            },
            "CompetingOperations" => new BsonArray
            {
                new BsonDocument { ["OriginInstanceId"] = FixtureValue("FirstOriginId"), ["OperationId"] = FixtureValue("FirstOperationId") },
                new BsonDocument { ["OriginInstanceId"] = FixtureValue("SecondOriginId"), ["OperationId"] = FixtureValue("SecondOperationId") }
            },
            "DeliveryState" => new BsonDocument { ["AgreementId"] = FixtureValue("AgreementId"), ["Position"] = 12L },
            "BothNativeRevisions" => new BsonArray { 7L, 19L },
            "BothValues" or "NativeValues" => new BsonArray { new BsonDocument { ["Title"] = "Left" }, new BsonDocument { ["Title"] = "Right" } },
            _ => throw new ArgumentOutOfRangeException(nameof(field), field, "No mock projection input is specified for this field.")
        };
    }

    /// <summary>Returns the separately specified BSON values at the expected key and document paths.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities checks literal owner identities, distinct revisions and exact nested values.</remarks>
    private static BsonValue ProjectionWitness(string path, string symbol) => path.Split('.')[^1] switch
    {
        "InstanceId" => Guid.Parse("63b1ed9d-32fe-4374-aa94-2247d9f21d15"),
        "DraftId" => Guid.Parse("63b1ed9d-32fe-4374-aa94-2247d9f21d14"),
        "PlaylistId" => Guid.Parse("63b1ed9d-32fe-4374-aa94-2247d9f21d13"),
        "AlbumContextId" => Guid.Parse("63b1ed9d-32fe-4374-aa94-2247d9f21d12"),
        "TrackId" => Guid.Parse("63b1ed9d-32fe-4374-aa94-2247d9f21d11"),
        "EntryId" => Guid.Parse("63b1ed9d-32fe-4374-aa94-2247d9f21d10"),
        "DirectAgreementId" => Guid.Parse("63b1ed9d-32fe-4374-aa94-2247d9f21d0f"),
        "StableTrackId" => Guid.Parse("63b1ed9d-32fe-4374-aa94-2247d9f21d0e"),
        "ResolutionOperationId" => Guid.Parse("63b1ed9d-32fe-4374-aa94-2247d9f21d0d"),
        "ConflictId" => Guid.Parse("63b1ed9d-32fe-4374-aa94-2247d9f21d0c"),
        "BatchId" => Guid.Parse("63b1ed9d-32fe-4374-aa94-2247d9f21d0b"),
        "ReviewId" => Guid.Parse("63b1ed9d-32fe-4374-aa94-2247d9f21d0a"),
        "OperationId" => Guid.Parse("63b1ed9d-32fe-4374-aa94-2247d9f21d09"),
        "OriginInstanceId" => Guid.Parse("63b1ed9d-32fe-4374-aa94-2247d9f21d08"),
        "PeerInstanceId" => Guid.Parse("63b1ed9d-32fe-4374-aa94-2247d9f21d07"),
        "AgreementId" => Guid.Parse("63b1ed9d-32fe-4374-aa94-2247d9f21d06"),
        "StableEntityId" => Guid.Parse("63b1ed9d-32fe-4374-aa94-2247d9f21d05"),
        "MigrationReviewId" => Guid.Parse("63b1ed9d-32fe-4374-aa94-2247d9f21d04"),
        "LocalCatalogId" => Guid.Parse("63b1ed9d-32fe-4374-aa94-2247d9f21d03"),
        "LibraryId" => Guid.Parse("63b1ed9d-32fe-4374-aa94-2247d9f21d02"),
        "ProfileId" => Guid.Parse("63b1ed9d-32fe-4374-aa94-2247d9f21d01"),
        "AgreementRevision" => 62L,
        "PublishedRevision" => 49L,
        "DraftRevision" => 32L,
        "ExpectedHostRevision" => 58L,
        "PlaylistRevision" => 14L,
        "SourceRevision" => 55L,
        "AppliedRevision" => 37L,
        "AcceptedTrackRevision" => 20L,
        "ApprovedBaselineRevision" => 11L,
        "ApprovalRevision" => 17L,
        "LastObservedRevision" => 16L,
        "NativeKey" => 19L,
        "Revision" => 53L,
        "ScopeDigest" => "DFE8064985D2B7D6AFBDC80DCEC5302819AB41E136C0517AB920B76217D8FA06",
        "ApprovedScopeDigest" => "70DC0F0E8358B18C19F02B979AD97366EDF100C198D62BE2EC7C1D3E5803CF3A",
        "NativeIdentityDigest" => "14E24475DF5BB55FB80C91F970F4EE4D8190DA4B8527ACF8563C6B389455DA0B",
        "CapabilityDigest" => "A177406A9E8C553F5E84E43FC9A271B376BC65E1A7E4C79E9865C42E668947A6",
        "TargetKind" => "Item",
        "EntityKind" => "Item",
        "Transport" => "Direct",
        "ProposedName" => "Sunday Favorites",
        "Name" => "Friday Favorites",
        "catalog" => "catalog",
        "Feed" => "catalog",
        "MusicRoot" => "/catalogs/media",
        "CatalogPath" => "/catalogs/music/library.db",
        "ConfigPath" => "/catalogs/music/config.yaml",
        "Rating" => 3,
        "SnapshotRequired" => false,
        "State" => symbol is "desktopNativeConflict" or "hostNativeConflict" ? "Pending" : "Active",
        "RatingIntent" => """{"Rating":3,"NativeRevision":19}""",
        "RatingReceipt" => """{"AcceptedRating":3,"NativeRevision":19}""",
        "Intent" => new BsonDocument
        {
            ["LibraryId"] = Guid.Parse("63b1ed9d-32fe-4374-aa94-2247d9f21d02"), ["LocalCatalogId"] = Guid.Parse("63b1ed9d-32fe-4374-aa94-2247d9f21d03"),
            ["StableEntityId"] = Guid.Parse("63b1ed9d-32fe-4374-aa94-2247d9f21d05"), ["ExpectedRevision"] = 11L,
            ["AcceptedFields"] = new BsonDocument { ["Title"] = "Reviewed title" },
            ["FileEffect"] = new BsonDocument { ["RelativePath"] = "artist/fixture.flac", ["Digest"] = "14E24475DF5BB55FB80C91F970F4EE4D8190DA4B8527ACF8563C6B389455DA0B",
                ["ReadbackPredicate"] = "match-reviewed-file" }
        },
        "CompetingOperations" => new BsonArray
        {
            new BsonDocument { ["OriginInstanceId"] = Guid.Parse("63b1ed9d-32fe-4374-aa94-2247d9f21d16"), ["OperationId"] = Guid.Parse("63b1ed9d-32fe-4374-aa94-2247d9f21d17") },
            new BsonDocument { ["OriginInstanceId"] = Guid.Parse("63b1ed9d-32fe-4374-aa94-2247d9f21d18"), ["OperationId"] = Guid.Parse("63b1ed9d-32fe-4374-aa94-2247d9f21d19") }
        },
        "DeliveryState" => new BsonDocument { ["AgreementId"] = Guid.Parse("63b1ed9d-32fe-4374-aa94-2247d9f21d06"), ["Position"] = 12L },
        "BothNativeRevisions" => new BsonArray { 7L, 19L },
        "BothValues" or "NativeValues" => new BsonArray { new BsonDocument { ["Title"] = "Left" }, new BsonDocument { ["Title"] = "Right" } },
        _ => throw new ArgumentOutOfRangeException(nameof(path), path, "No independent BSON witness is specified for this field.")
    };

    /// <summary>Checks the nominal record's typed rating before and after application.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities distinguishes a pending rating from the owning acceptance receipt.</remarks>
    private static void AssertDiscriminants(string symbol, BsonDocument actual)
    {
        if (symbol != "desktopOperation") return;
        using var intent = JsonDocument.Parse(actual["RatingIntent"].AsString);
        using var receipt = JsonDocument.Parse(actual["RatingReceipt"].AsString);
        Assert.Equal(3, intent.RootElement.GetProperty("Rating").GetInt32());
        Assert.Equal(3, receipt.RootElement.GetProperty("AcceptedRating").GetInt32());
    }

    private static BsonType ExpectedType(string field) => field.Split('.')[^1] switch
    {
        "ProfileId" or "LibraryId" or "LocalCatalogId" or "MigrationReviewId" or "StableEntityId" or "AgreementId" or
        "PeerInstanceId" or "OriginInstanceId" or "OperationId" or "ReviewId" or "BatchId" or "ConflictId" or
        "ResolutionOperationId" or "StableTrackId" or "DirectAgreementId" or "EntryId" or "TrackId" or "AlbumContextId" or
        "PlaylistId" or "DraftId" or "InstanceId" => BsonType.Guid,
        "Revision" or "NativeKey" or "LastObservedRevision" or "ApprovalRevision" or "ApprovedBaselineRevision" or
        "AcceptedTrackRevision" or "AppliedRevision" or "SourceRevision" or "PlaylistRevision" or "ExpectedHostRevision" or
        "DraftRevision" or "PublishedRevision" or "AgreementRevision" => BsonType.Int64,
        "ApprovedIntentVersion" or "Rating" => BsonType.Int32,
        "SnapshotRequired" => BsonType.Boolean,
        "ApprovedIntent" or "VerifiedOutcome" or "Intent" or "DeliveryState" => BsonType.Document,
        "CompetingOperations" or "BothNativeRevisions" or "BothValues" or "NativeValues" => BsonType.Array,
        _ => BsonType.String
    };

    private static void SetField(BsonDocument target, string path, BsonValue value)
    {
        var segments = path.Split('.');
        for (var index = 0; index < segments.Length - 1; index++)
        {
            var segment = segments[index];
            if (segment == "Entries")
            {
                if (!target[segment].IsArray) target[segment] = new BsonArray { new BsonDocument() };
                target = target[segment].AsArray[0].AsDocument;
            }
            else
            {
                if (!target[segment].IsDocument) target[segment] = new BsonDocument();
                target = target[segment].AsDocument;
            }
        }
        target[segments[^1]] = value;
    }

    private static BsonValue ReadField(BsonDocument target, string path)
    {
        BsonValue value = target;
        foreach (var name in path.Split('.'))
        {
            value = value.AsDocument[name];
            if (name == "Entries") value = value.AsArray[0];
        }
        return value;
    }
}
