using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;

namespace BeetsMan.Host.IntegrationTests;

public sealed partial class LiteDbC4EntityParityTests
{
    /// <summary>Checks the entire follow-on diagram and the combined retained and follow-on production collection inventory.</summary>
    /// <remarks>2026-12-31: Exercise all integrated collection identities and reject dropped directed diagram entries for TEST-RECORDS-002 and TR-RECORDS-ARCH-001#ac-litedb-c4-entities.</remarks>
    [Fact]
    public void FollowOnDiagramMatchesFullInventoryAndProductionCollectionNames()
    {
        using var document = JsonDocument.Parse(Read(Prefix + "Slice003Inventory"));
        var inventory = document.RootElement.EnumerateArray().ToDictionary(
            row => row.GetProperty("symbol").GetString()!, StringComparer.Ordinal);
        var model = Read(Prefix + "Slice003Model");
        var diagram = Entities.Matches(model).ToDictionary(match => match.Groups[1].Value, StringComparer.Ordinal);
        Assert.Equal(inventory.Keys.Order(StringComparer.Ordinal), diagram.Keys.Order(StringComparer.Ordinal));
        foreach (var (symbol, shape) in inventory)
        {
            var entity = diagram[symbol];
            Assert.Equal(shape.GetProperty("role").GetString(), entity.Groups[2].Value);
            Assert.Equal(shape.GetProperty("collection").GetString(), entity.Groups[3].Value);
            Assert.Equal(shape.GetProperty("documentShape").GetString(), entity.Groups[4].Value);
        }

        var expectedEdges = inventory.SelectMany(shape => shape.Value.GetProperty("relationships").EnumerateArray()
            .Select(edge => $"{shape.Key} -> {edge.GetProperty("to").GetString()} \"{edge.GetProperty("meaning").GetString()}\""))
            .Order(StringComparer.Ordinal);
        var documentedEdges = Relationships.Matches(model).Select(edge => edge.Value.Trim()).Order(StringComparer.Ordinal);
        Assert.Equal(expectedEdges, documentedEdges);

        var retained = Entities.Matches(Read(Prefix + "Model") + ReadPersistedDirectPeerModel());
        var sources = ReadProductionSources();
        foreach (var role in new[] { "Desktop", "Host" })
        {
            var followOn = inventory.Values.Where(shape => string.Equals(shape.GetProperty("role").GetString(), role, StringComparison.Ordinal))
                .Select(shape => shape.GetProperty("collection").GetString()!).ToArray();
            Assert.Equal(followOn.Length, followOn.Distinct(StringComparer.Ordinal).Count());
            var documented = retained.Where(entity => string.Equals(entity.Groups[2].Value, role, StringComparison.Ordinal))
                .Select(entity => entity.Groups[3].Value).Union(followOn, StringComparer.Ordinal).Order(StringComparer.Ordinal);
            var actual = sources.Where(source => source.Key.StartsWith(role + ".", StringComparison.Ordinal))
                .SelectMany(source => CollectionNames.Matches(source.Value).Select(match => match.Groups[1].Value))
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
            Assert.Equal(documented, actual);
        }
    }

    /// <summary>Checks retained storage keys and BSON assignments against their current follow-on C4 descriptions.</summary>
    /// <remarks>2026-12-31: Join the retained writer checks to the current model for TEST-RECORDS-002 and TR-RECORDS-ARCH-001#ac-litedb-c4-entities.</remarks>
    [Fact]
    public void FollowOnRetainedShapesDescribeTheVerifiedKeysAndWriterFields()
    {
        using var document = JsonDocument.Parse(Read(Prefix + "Slice003Inventory"));
        var legacy = Rows(Read(Prefix + "Mappings"), 6).ToLookup(row => row[1], StringComparer.Ordinal);
        var sources = ReadProductionSources();
        var retained = document.RootElement.EnumerateArray()
            .Where(shape => legacy[shape.GetProperty("symbol").GetString()!].Any(row => string.Equals(row[0], "map", StringComparison.Ordinal)));
        foreach (var shape in retained)
        {
            var symbol = shape.GetProperty("symbol").GetString()!;
            var description = shape.GetProperty("documentShape").GetString()!;
            var rows = legacy[symbol];
            var key = Assert.Single(rows, row => string.Equals(row[0], "key", StringComparison.Ordinal))[5];
            if (string.Equals(symbol, "desktopAlbumSourceCheck", StringComparison.Ordinal))
                Assert.StartsWith("_id: discriminated NativeAlbum { LibraryId, StableAlbumId } or AudioDisc { DiscLayoutDigest }",
                    description, StringComparison.Ordinal);
            else
                Assert.StartsWith("_id: " + key, description, StringComparison.Ordinal);
            var role = shape.GetProperty("role").GetString()!;
            foreach (var row in rows.Where(row => row[0] is "map" or "code"))
            {
                var source = Normalize(sources[role + "." + row[2]]);
                var start = source.IndexOf(row[3], StringComparison.Ordinal);
                Assert.True(start >= 0, $"{symbol} is missing mapper anchor {row[3]}.");
                var end = row[4].Length == 0 ? source.Length : source.IndexOf(row[4], start + row[3].Length, StringComparison.Ordinal);
                Assert.True(end > start, $"{symbol} is missing mapper end anchor {row[4]}.");
                var writer = source[start..end];
                if (string.Equals(row[0], "code", StringComparison.Ordinal))
                {
                    Assert.Contains(row[5], writer, StringComparison.Ordinal);
                    continue;
                }

                var fields = Words(row[5]);
                Assert.Equal(fields.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal),
                    ReadMappedFields(writer).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
                foreach (var field in fields)
                    Assert.Matches($@"(?<!\w){Regex.Escape(field)}(?!\w)", description);
            }
        }
    }

    /// <summary>Verifies the scoped Item, Album, and catalog keys used for the documented draft, playlist, and listening links.</summary>
    /// <remarks>2026-12-31: Bind TEST-RECORDS-002 and TR-RECORDS-ARCH-001#ac-litedb-c4-entities relationship evidence to the owning mappers.</remarks>
    [Fact]
    public void PlaylistDraftAndListenerRelationshipsFollowScopedMapperKeys()
    {
        using var document = JsonDocument.Parse(Read(Prefix + "Slice003Inventory"));
        var sources = ReadProductionSources();
        const string occurrenceLink = "TrackId resolves the scoped Item. Optional AlbumContextId resolves a scoped Album in the same LibraryId";
        var drafts = sources["Desktop.LiteDbNativePlaylistDrafts"];
        VerifyRelationship("desktopDraft", "desktopNativeBinding",
            "The durable LibraryId and LocalCatalogId bind private and shared drafts before resolving entries", drafts,
            "if (!ContainsDraftCatalog(bindings, recorded))",
            "bindings.FindOne(Query.EQ(\"LocalCatalogId\", recorded.LocalCatalogId))",
            "ReadNativeBinding(row)?.LibraryId == recorded.LibraryId");
        VerifyRelationship("desktopDraft", "desktopNativeKey", occurrenceLink, drafts,
            "Resolve(NativeEntityKind.Item, occurrence.TrackId)", "Resolve(NativeEntityKind.Album, context)",
            "NativeEntityKeyId(recorded.LibraryId, kind, stable)", "key.LocalCatalogId == recorded.LocalCatalogId");

        var desktopPlaylists = sources["Desktop.LiteDbRegisteredNativePlaylists"];
        VerifyRelationship("desktopPlaylist", "desktopNativeKey", occurrenceLink, desktopPlaylists,
            "RegisteredOccurrencesResolve(scope, edition.Entries)", "HasKey(NativeEntityKind.Item, entry.TrackId)",
            "HasKey(NativeEntityKind.Album, album)", "NativeEntityKeyId(scope.LibraryId, kind, stable)",
            "ReadNativeKey(row)?.LocalCatalogId == scope.LocalCatalogId");
        VerifyRelationship("desktopPlayback", "desktopNativeKey", occurrenceLink,
            sources["Desktop.LiteDbRegisteredNativePlaylistQueue"],
            "RegisteredOccurrencesResolve(scope, [.. checkpoint.Queue.Select(entry =>",
            "new PlaylistEntry(entry.EntryId, entry.TrackId, entry.AlbumContextId)");
        VerifyRelationship("hostPlaylist", "hostNativeKey", occurrenceLink, sources["Host.LiteDbRegisteredNativePlaylists"],
            "ReadRegisteredHostNativeMapping(library, NativeEntityKind.Item, entry.TrackId)",
            "ReadRegisteredHostNativeMapping(library, NativeEntityKind.Album, album)");
        VerifyRelationship("desktopListening", "desktopNativeKey", "TrackId", sources["Desktop.LiteDbDirectNativeListening"],
            "NativeListenerTrackExists(owner.Binding.LibraryId, owner.Binding.LocalCatalogId, track)",
            "NativeEntityKeyId(library, NativeEntityKind.Item, track)", "mapped.LocalCatalogId == localCatalog");
        VerifyRelationship("hostListening", "hostNativeKey", "TrackId", sources["Host.LiteDbRegisteredNativeListeners"],
            "ReadRegisteredHostNativeMapping(library, NativeEntityKind.Item, track)");

        /// <summary>Requires one full modeled edge and every independently specified source anchor for that edge.</summary>
        /// <remarks>2026-12-31: Verify direction and meaning together with scope keys for TEST-RECORDS-002.</remarks>
        void VerifyRelationship(string from, string to, string meaning, string source, params string[] anchors)
        {
            var shape = Assert.Single(document.RootElement.EnumerateArray(), row =>
                string.Equals(row.GetProperty("symbol").GetString(), from, StringComparison.Ordinal));
            Assert.Single(shape.GetProperty("relationships").EnumerateArray(), edge =>
                string.Equals(edge.GetProperty("to").GetString(), to, StringComparison.Ordinal) &&
                string.Equals(edge.GetProperty("meaning").GetString(), meaning, StringComparison.Ordinal));
            foreach (var anchor in anchors)
                Assert.Contains(anchor, source, StringComparison.Ordinal);
        }
    }

    /// <summary>Checks how the native apply journals join scoped keys to the verified Host receipt and registered cursor.</summary>
    /// <remarks>2026-12-31: Bind the mapper addresses and committed effects for TEST-RECORDS-002 and TR-RECORDS-ARCH-001#ac-litedb-c4-entities.</remarks>
    [Fact]
    public void NativeApplyRelationshipsJoinVerifiedKeysToHostReceiptAndRegisteredCursor()
    {
        var sources = ReadProductionSources();
        var host = sources["Host.LiteDbNativeApplyJournal"];
        var desktop = sources["Desktop.LiteDbNativeApplyJournal"];
        var model = Read(Prefix + "Slice003Model");

        Assert.Contains("desktopApply -> desktopNativeKey \"Stable native identity selects and verifies the owner\"", model, StringComparison.Ordinal);
        var desktopOwner = Span(desktop, new("private bool MatchesDesktopNativeApplyOwner(", "private string? CommitDesktopNativeApplyEffects("));
        Assert.Contains("NativeEntityKeyId(intent.Key.LibraryId, intent.TargetKind, intent.StableEntityId)", desktopOwner, StringComparison.Ordinal);
        Assert.Contains("mapping.LocalCatalogId == intent.LocalCatalogId", desktopOwner, StringComparison.Ordinal);
        Assert.Contains("mapping.LastObservedRevision == intent.ExpectedNativeRevision", desktopOwner, StringComparison.Ordinal);

        Assert.Contains("desktopCheckpoint -> desktopApply \"Registered-host cursor advances after verified application\"", model, StringComparison.Ordinal);
        var desktopCommit = Span(desktop, new("internal Task<Outcome<NativeApplyRecord>> CommitNativeApplyAsync(",
            "internal Task<Outcome<NativeApplyRecord>> HoldNativeApplyConflictAsync("));
        Assert.Contains("Commit(verified, checkpoint,", desktopCommit, StringComparison.Ordinal);
        Assert.Contains("CommitDesktopNativeApplyEffects(intent, verified.Mutation, checkpoint)", desktopCommit, StringComparison.Ordinal);
        Assert.Contains("CommitDesktopNativeApplyMapping(intent, verified, out _) ??", desktop, StringComparison.Ordinal);
        Assert.Contains("AdvanceNativeDesktopCheckpoint(intent.Key, checkpoint)", desktop, StringComparison.Ordinal);
        Assert.Contains("SaveReplicaCheckpoint(scope.LibraryId, checkpoint.RecipientInstanceId, checkpoint.Position", desktop, StringComparison.Ordinal);

        Assert.Contains("hostNativeApply -> hostNativeKey \"Stable identity locates the native host record for readback\"", model, StringComparison.Ordinal);
        var hostOwner = Span(host, new("private bool MatchesHostNativeApplyOwner(", "private string? CommitHostNativeApplyEffects("));
        Assert.Contains("FindById(HostNativeApplyMappingId(intent))", hostOwner, StringComparison.Ordinal);
        Assert.Contains("row[\"StableEntityId\"].AsGuid == intent.StableEntityId", hostOwner, StringComparison.Ordinal);
        Assert.Contains("row[\"PublishedRevision\"].AsInt64 == intent.ExpectedNativeRevision", hostOwner, StringComparison.Ordinal);

        Assert.Contains("hostReceipt -> hostNativeApply \"Verified owning-store outcome appears in the operation receipt\"", model, StringComparison.Ordinal);
        Assert.Contains("CommitHostNativeApplyEffects(intent, verified, checkpoint, outcome)", host, StringComparison.Ordinal);
        Assert.Contains("CommitNativeHostReceipt(verified, checkpoint, outcome)", host, StringComparison.Ordinal);
        var hostReceipt = Span(host, new("private bool CommitNativeHostReceipt(", "private static HostOutcome<T> NativeJournalOutcome"));
        Assert.Contains("OperationId(new HostOperationKey(key.OriginInstanceId, key.OperationId))", hostReceipt, StringComparison.Ordinal);
        Assert.Contains("GetCollection<BsonDocument>(\"operation_receipts\")", hostReceipt, StringComparison.Ordinal);
        Assert.Contains("[\"Result\"] = outcome", hostReceipt, StringComparison.Ordinal);

        Assert.Contains("desktopOperation -> desktopApply \"Direct native metadata acknowledgment follows verified application of the original operation\"",
            model, StringComparison.Ordinal);
        Assert.DoesNotContain("directReceipt -> desktopApply \"", model, StringComparison.Ordinal);
        var direct = Span(sources["Desktop.LiteDbDirectNativeEditApply"],
            new("internal Task<Outcome<DirectNativeEditAck>> CommitDirectNativeEditAsync(", "internal Task<Outcome<NativeApplyRecord>> HoldDirectNativeEdit"));
        Assert.Contains("GetCollection<BsonDocument>(\"pending_operations\")", direct, StringComparison.Ordinal);
        Assert.Contains("verification.Operation != journal.Approval.Intent.Key", direct, StringComparison.Ordinal);
        Assert.Contains("Commit(verification, checkpoint, (intent, _) =>", direct, StringComparison.Ordinal);
        Assert.Contains("CommitDesktopNativeApplyEffects(intent, verification.Mutation, checkpoint)", direct, StringComparison.Ordinal);
        Assert.Contains("result.Failure == NativeJournalFailure.None ? new Outcome<DirectNativeEditAck>.Success", direct, StringComparison.Ordinal);
    }

    /// <summary>Checks the native Host feed references the application in the same transaction as the verified key mapping.</summary>
    /// <remarks>2026-12-31: Verify the versioned Host publication relationship for TEST-RECORDS-002 and TR-RECORDS-ARCH-001#ac-litedb-c4-entities.</remarks>
    [Fact]
    public void HostNativeChangeRelationshipPublishesVerifiedScopedEffects()
    {
        var model = Read(Prefix + "Slice003Model");
        Assert.Contains("hostChange -> hostNativeKey \"Publishes scoped native identities and versioned effects\"", model, StringComparison.Ordinal);
        var sources = ReadProductionSources();
        var commit = sources["Host.LiteDbRegisteredNativeEdit"];
        Assert.Contains("prepared.Approval.Intent.Key != verified.Operation", commit, StringComparison.Ordinal);
        Assert.Contains("CommitHostNativeApplyEffects(intent, verified, checkpoint, outcome)", commit, StringComparison.Ordinal);
        Assert.Contains("WriteRegisteredNativeEditPublication(head, submission, prepared.Approval, verified.Mutation, receipt)",
            commit, StringComparison.Ordinal);
        var feed = sources["Host.LiteDbRegisteredNativeEditFeed"];
        Assert.Contains("new RegisteredNativeEditPublication(receipt, submission.Edit, approval, mutation)", feed, StringComparison.Ordinal);
        Assert.Contains("AppendFeed(database, head, receipt.HostPosition, original", feed, StringComparison.Ordinal);
        Assert.Contains("[\"LibraryId\"] = receipt.LibraryId, [\"Publication\"] = JsonSerializer.Serialize(publication", feed,
            StringComparison.Ordinal);
    }

    /// <summary>Preserves the Host compatibility projection links without assigning them to the native apply mapper.</summary>
    /// <remarks>2026-12-31: Verify both C4 layers for the retained tag, maintenance, feed and audio-export relationships under TEST-RECORDS-002.</remarks>
    [Fact]
    public void RetainedHostTrackRelationshipsUseTheScopedProjection()
    {
        var retained = Read(Prefix + "Model");
        var followOn = Read(Prefix + "Slice003Model");
        foreach (var (entity, meaning) in new (string Entity, string Meaning)[]
        {
            ("hostJob", "TrackId and expected track revision for a tag edit"),
            ("hostMaintenancePlan", "Selected track IDs and catalog revisions"),
            ("hostChange", "Track upserts and deletion tombstones"),
            ("hostExportEntry", "SourceEntityId when SourceKind is Audio"),
            ("hostExportOwnedFile", "SourceEntityId when SourceKind is Audio")
        })
        {
            Assert.Contains($"{entity} -> hostTrack \"{meaning}\"", retained, StringComparison.Ordinal);
            Assert.DoesNotContain($"{entity} -> hostNativeKey \"{meaning}\"", followOn, StringComparison.Ordinal);
        }

        var sources = ReadProductionSources();
        Assert.Contains("CatalogRow(database.GetCollection<BsonDocument>(\"catalog_tracks\"), trackId, libraryId)",
            sources["Host.LiteDbTrackTags"], StringComparison.Ordinal);
        var maintenance = sources["Host.LiteDbLibraryMaintenance"];
        Assert.Contains("var tracks = database.GetCollection<BsonDocument>(\"catalog_tracks\");", maintenance, StringComparison.Ordinal);
        Assert.Contains("CatalogRow(tracks, id, libraryId)", maintenance, StringComparison.Ordinal);
        Assert.Contains("var tracks = database.GetCollection<BsonDocument>(\"catalog_tracks\");",
            sources["Host.LiteDbCatalogRemovalWork"], StringComparison.Ordinal);
        var export = sources["Host.LiteDbHostDevicePlaylistStore"];
        Assert.Contains("var tracks = database.GetCollection<BsonDocument>(\"catalog_tracks\");", export, StringComparison.Ordinal);
        Assert.Contains("CatalogRow(tracks, trackId, libraryId)", export, StringComparison.Ordinal);
        Assert.Contains("row[\"SourceEntityId\"] = audio.TrackId", export, StringComparison.Ordinal);
        Assert.Contains("[\"SourceKind\"] = (int)file.Source.Kind, [\"SourceEntityId\"] = file.Source.EntityId",
            sources["Host.LiteDbDeviceExportPublicationJournal"], StringComparison.Ordinal);
    }
}
