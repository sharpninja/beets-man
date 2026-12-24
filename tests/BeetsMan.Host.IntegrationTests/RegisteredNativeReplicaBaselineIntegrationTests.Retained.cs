using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using Xunit;
using static BeetsMan.Testing.Slice003RetainedMapperAssertions;

namespace BeetsMan.Host.IntegrationTests;

public sealed partial class RegisteredNativeReplicaBaselineIntegrationTests
{
    /// <summary>Verifies Registered-owned draft and queue links against the actual reopened Native owner and transport state.</summary>
    private static void VerifyRegisteredRetainedPlaylistTargets(string path, PlaylistDraft draft, PlaylistSavedReceipt saved,
        RegisteredNativePlaylistScope scope, NativeLibraryBinding selectedBinding, IReadOnlyList<NativeEntityKey> selectedKeys,
        Guid session, Guid queueOperation)
    {
        using var persisted = new LiteDatabase(path);
        var owner = FormattableString.Invariant($"registered/{scope.LibraryId:N}/{scope.AgreementId:N}/{scope.SnapshotId:N}/{scope.LocalCatalogId:N}/{scope.OriginInstanceId:N}/{scope.AgreementRevision}/{scope.ScopeDigest}");
        var draftKey = $"{owner}/{draft.DraftId:N}";
        var draftRow = RetainedRow(persisted, "playlist_drafts", draftKey);
        var binding = Assert.Single(persisted.GetCollection<BsonDocument>("native_library_bindings").FindAll(), row =>
            row["LibraryId"].Equals(draftRow["LibraryId"]) && row["LocalCatalogId"].Equals(draftRow["LocalCatalogId"]));
        Verify(new("Desktop", "native_library_bindings", new BsonDocument
        {
            ["_id"] = selectedBinding.ProfileId, ["LibraryId"] = Library, ["LocalCatalogId"] = scope.LocalCatalogId,
            ["ConfigPath"] = selectedBinding.ConfigPath, ["CatalogPath"] = selectedBinding.CatalogPath, ["MusicRoot"] = selectedBinding.MusicRoot,
            ["CapabilityDigest"] = selectedBinding.CapabilityDigest,
            ["MigrationReviewId"] = selectedBinding.MigrationReviewId is { } review ? new BsonValue(review) : BsonValue.Null,
            ["Revision"] = selectedBinding.Revision
        }, []), new("Desktop", "native_library_bindings", binding, []));
        var expectedKeys = new BsonDocument[]
        {
            NativeReferenceKey(Library, "Item", StableItem), NativeReferenceKey(Library, "Album", StableAlbum)
        };
        var actualKeys = new List<Edge>();
        var observedKeys = new HashSet<(string Kind, Guid Id)>();
        foreach (var value in draftRow["Entries"].AsArray)
        {
            var occurrence = value.AsDocument;
            ObserveKey("Item", occurrence["TrackId"]);
            if (occurrence.ContainsKey("AlbumContextId"))
                ObserveKey("Album", occurrence["AlbumContextId"]);
        }
        var expectedEntries = new BsonArray
        {
            new BsonDocument { ["EntryId"] = draft.Entries[0].EntryId, ["TrackId"] = StableItem, ["AlbumContextId"] = StableAlbum },
            new BsonDocument { ["EntryId"] = draft.Entries[1].EntryId, ["TrackId"] = StableItem }
        };
        Verify(new("Desktop", "playlist_drafts", new BsonDocument
        {
            ["_id"] = draftKey, ["PlaylistId"] = saved.PlaylistId, ["LibraryId"] = Library, ["LocalCatalogId"] = scope.LocalCatalogId,
            ["ExpectedHostRevision"] = 1L, ["DraftRevision"] = draft.Revision + 2L, ["ProposedName"] = "Local sequence",
            ["Entries"] = expectedEntries,
            ["RegisteredPlaylistScope"] = new BsonDocument
            {
                ["LibraryId"] = Library, ["AgreementId"] = scope.AgreementId, ["SnapshotId"] = scope.SnapshotId,
                ["LocalCatalogId"] = scope.LocalCatalogId, ["OriginInstanceId"] = Desktop, ["AgreementRevision"] = scope.AgreementRevision,
                ["ScopeDigest"] = scope.ScopeDigest
            }
        }, [new("desktopPlaylist", saved.PlaylistId), new("desktopNativeBinding", selectedBinding.ProfileId),
            .. expectedKeys.Select(key => new Edge("desktopNativeKey", key))]),
            new("Desktop", "playlist_drafts", draftRow,
                [new("desktopPlaylist", RetainedRow(persisted, "catalog_playlists", draftRow["PlaylistId"])["_id"]),
                    new("desktopNativeBinding", binding["_id"]), .. actualKeys]));

        var queueKey = $"{owner}/{Desktop:N}/{queueOperation:N}";
        var queued = RetainedRow(persisted, "pending_operations", queueKey);
        Verify(new("Desktop", "pending_operations", new BsonDocument
        {
            ["_id"] = queueKey, ["OriginInstanceId"] = Desktop, ["OperationId"] = queueOperation, ["QueueSessionId"] = session, ["State"] = "Accepted"
        }, [new("desktopPlayback", session), new("desktopCheckpoint", $"{Library:N}/local-catalog")]),
            new("Desktop", "pending_operations", queued,
                [new("desktopPlayback", RetainedRow(persisted, "playback_sessions", queued["QueueSessionId"])["_id"]),
                    new("desktopCheckpoint", VerifyQueueReceiptCheckpoint(persisted, queued, scope.LibraryId))]));

        void ObserveKey(string kind, BsonValue stable)
        {
            if (!observedKeys.Add((kind, stable.AsGuid)))
                return;
            var row = RetainedRow(persisted, "native_entity_keys", NativeReferenceKey(draftRow["LibraryId"], kind, stable));
            var expected = Assert.Single(selectedKeys, key => key.EntityKind.ToString() == kind && key.StableEntityId == stable.AsGuid);
            Verify(new("Desktop", "native_entity_keys", new BsonDocument
            {
                ["_id"] = NativeReferenceKey(Library, kind, expected.StableEntityId), ["LibraryId"] = Library, ["EntityKind"] = kind,
                ["StableEntityId"] = expected.StableEntityId, ["LocalCatalogId"] = scope.LocalCatalogId, ["NativeKey"] = expected.NativeKey,
                ["LastObservedRevision"] = expected.LastObservedRevision, ["NativeIdentityDigest"] = expected.NativeIdentityDigest
            }, [new("desktopNativeBinding", selectedBinding.ProfileId)]),
                new("Desktop", "native_entity_keys", row,
                    [new("desktopNativeBinding", Assert.Single(persisted.GetCollection<BsonDocument>("native_library_bindings").FindAll(), ownerRow =>
                        ownerRow["LibraryId"].Equals(row["LibraryId"]) && ownerRow["LocalCatalogId"].Equals(row["LocalCatalogId"]))["_id"])]));
            actualKeys.Add(new("desktopNativeKey", row["_id"]));
        }
    }

    /// <summary>Accepts only the exact applied recipient journal row as the cause of an advancing Registered catalog cursor.</summary>
    private static void VerifyRegisteredCheckpointApplyTarget(LiteDatabase persisted, Guid agreement, Guid operation, bool held)
    {
        const string checkpointCollection = "sync_checkpoints";
        var key = $"{Library:N}/catalog";
        var cursor = RetainedRow(persisted, checkpointCollection, key);
        var expectedApplyKey = new BsonDocument
        {
            ["LibraryId"] = Library, ["AgreementId"] = agreement, ["OriginInstanceId"] = Desktop, ["OperationId"] = operation
        };
        var edges = persisted.GetCollection<BsonDocument>("native_apply_journal").FindAll().Where(row =>
            row["_id"].AsDocument["LibraryId"].Equals(cursor["LibraryId"]) && row["State"].AsString == nameof(NativeApplyState.Applied) &&
            row["VerifiedOutcome"].AsDocument["Checkpoint"].AsDocument["RecipientInstanceId"].Equals(cursor["OriginInstanceId"]) &&
            row["VerifiedOutcome"].AsDocument["Checkpoint"].AsDocument["Position"].Equals(cursor["AppliedRevision"]))
            .Select(row => new Edge("desktopApply", row["_id"])).ToArray();
        Verify(new("Desktop", checkpointCollection, new BsonDocument
        {
            ["_id"] = key, ["LibraryId"] = Library, ["OriginInstanceId"] = OtherDesktop, ["Feed"] = "catalog",
            ["AppliedRevision"] = held ? 44L : 45L, ["SnapshotRequired"] = false
        }, held ? [] : [new("desktopApply", expectedApplyKey)]), new("Desktop", checkpointCollection, cursor, edges));
        var persistedApply = RetainedRow(persisted, "native_apply_journal", expectedApplyKey);
        if (held)
            Assert.True(persistedApply["VerifiedOutcome"].IsNull);
        else
        {
            var proof = persistedApply["VerifiedOutcome"].AsDocument;
            Assert.Equal(new BsonValue(1), proof["Version"]);
            Assert.Equal(new BsonValue((int)NativeApplyRoute.RegisteredHost), proof["Checkpoint"].AsDocument["Route"]);
            Assert.Equal(new BsonValue(44L), proof["Checkpoint"].AsDocument["ExpectedPosition"]);
        }
    }

    private static BsonValue VerifyQueueReceiptCheckpoint(LiteDatabase persisted, BsonDocument operation, Guid libraryId)
    {
        var receiptPosition = operation["Payload"].AsDocument["CommittedFeedRevision"];
        Assert.True(receiptPosition.IsInt64);
        var cursor = RetainedRow(persisted, "sync_checkpoints", $"{libraryId:N}/local-catalog");
        Assert.Equal(libraryId, cursor["LibraryId"].AsGuid);
        Assert.InRange(receiptPosition.AsInt64, 1L, cursor["AppliedRevision"].AsInt64);
        return cursor["_id"];
    }

    /// <summary>Resolves an actual Registered apply to its persisted enrollment and distinct native mapping after either role reopens.</summary>
    private static void VerifyRegisteredApplyTargets(LiteDatabase database, string role, Guid agreement, Guid operation, string state)
    {
        const string collection = "native_apply_journal";
        var rolePrefix = role == "Host" ? "host" : "desktop";
        var key = new BsonDocument
        {
            ["LibraryId"] = Library, ["AgreementId"] = agreement, ["OriginInstanceId"] = Desktop, ["OperationId"] = operation
        };
        var journal = RetainedRow(database, collection, key);
        var owner = journal["_id"].AsDocument;
        var mappingKey = NativeReferenceKey(Library, "Item", StableItem);
        var enrollmentKey = ReplicaEnrollmentKey(Library, agreement);
        var enrollmentCollection = role == "Host" ? "native_replica_agreements" : "native_replica_bindings";
        var enrollment = RetainedRow(database, enrollmentCollection, ReplicaEnrollmentKey(owner["LibraryId"], owner["AgreementId"]));
        var mapping = RetainedRow(database, "native_entity_keys",
            NativeReferenceKey(owner["LibraryId"], ((NativeEntityKind)journal["TargetKind"].AsInt32).ToString(), journal["StableEntityId"]));
        Verify(new(role, collection, new BsonDocument
        {
            ["_id"] = key, ["TargetKind"] = (int)NativeEntityKind.Item, ["StableEntityId"] = StableItem,
            ["ApprovedIntentVersion"] = 1, ["State"] = state
        }, [new(rolePrefix + "NativeAgreement", enrollmentKey), new(rolePrefix + "NativeKey", mappingKey)]),
            new(role, collection, journal,
                [new(rolePrefix + "NativeAgreement", enrollment["_id"]), new(rolePrefix + "NativeKey", mapping["_id"])]));
        Assert.Equal("Active", enrollment["State"].AsString);
        if (role == "Desktop")
            Assert.Equal(enrollment["LocalCatalogId"], mapping["LocalCatalogId"]);
        else
            Assert.Equal(Desktop, enrollment["InstanceId"].AsGuid);
    }

    private static BsonDocument ReplicaEnrollmentKey(BsonValue library, BsonValue agreement) =>
        new() { ["LibraryId"] = library, ["AgreementId"] = agreement };

    private static BsonDocument NativeReferenceKey(BsonValue library, string kind, BsonValue stable) => new()
    {
        ["LibraryId"] = library, ["EntityKind"] = kind, ["StableEntityId"] = stable
    };

    private static BsonDocument RetainedRow(LiteDatabase database, string collection, BsonValue key) =>
        Assert.IsType<BsonDocument>(database.GetCollection<BsonDocument>(collection).FindById(key));
}
