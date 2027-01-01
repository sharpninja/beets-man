using System.Text.Json;
using System.Text.RegularExpressions;
using Xunit;
using static BeetsMan.Testing.NativeReplicaMappingAssertions;

namespace BeetsMan.Host.IntegrationTests;

public sealed partial class LiteDbC4EntityParityTests
{
    private enum NativeMapperState { OwningWriter, Retained }
    private sealed record NativeLayerRow(CollectionShape Shape, NativeMapperState State);
    private sealed record SourceSpan(string Start, string End);
    private sealed record WriterWitness(string Source, string CollectionAnchor, string KeyAnchor, SourceSpan[] Fields,
        string[] CompatibilityFields, (string Target, string Token)[] References);

    /// <summary>Checks the native owning writers against the approved scoped projection, preserving incomplete rows as such.</summary>
    /// <remarks>2026-12-05: TEST-RECORDS-002 and TR-RECORDS-ARCH-001#ac-litedb-c4-entities bind the actual BSON writer shape for the named Slice 003 projection.</remarks>
    [Fact]
    public void Slice003OwningMappersMatchApprovedScopedC4Projection()
    {
        var layer = ReadSlice003Layer();
        var sources = ReadProductionSources();
        var actual = new List<CollectionShape>();
        var expected = new List<CollectionShape>();
        foreach (var row in layer.Where(row => row.State == NativeMapperState.OwningWriter))
        {
            var shape = row.Shape;
            var witness = FindSlice003WriterWitness(shape.Symbol);
            var source = sources[shape.Role + "." + witness.Source];
            Assert.Contains(witness.CollectionAnchor + "\"" + shape.Name + "\"", source, StringComparison.Ordinal);
            var keyDefinition = Span(source, new(witness.KeyAnchor, "};"));
            var keyFields = ReadMappedFields(keyDefinition);
            if (shape.Symbol == "desktopNativeBinding")
                Assert.Contains("[\"_id\"] = binding.ProfileId", keyDefinition, StringComparison.Ordinal);
            var key = shape.Symbol == "desktopNativeBinding" ? "ProfileId (Guid)" : $"({string.Join(", ", keyFields)})";
            var fields = witness.Fields.SelectMany(span => ReadMappedFields(Span(source, span))).Concat(keyFields)
                .Where(field => field != "_id").ToHashSet(StringComparer.Ordinal);
            if (shape.Symbol is "desktopNativeConflict" or "hostNativeConflict")
            {
                var roleSpecificFields = Regex.Match(source, "\\[isHost \\? \"(\\w+)\" : \"(\\w+)\"\\]\\s*=");
                Assert.True(roleSpecificFields.Success, "Native conflict payload must encode the pinned role-specific field.");
                fields.Add(roleSpecificFields.Groups[shape.Role == "Host" ? 1 : 2].Value);
            }
            Assert.Equal(witness.CompatibilityFields.Order(StringComparer.Ordinal), fields.Except(shape.Fields).Order(StringComparer.Ordinal));
            Assert.All(witness.References, reference => Assert.Contains(reference.Token, source, StringComparison.Ordinal));
            actual.Add(new(shape.Symbol, shape.Role, shape.Name, key, fields.Except(witness.CompatibilityFields).ToArray(),
                witness.References.Select(reference => reference.Target).ToArray()));
            expected.Add(shape);
        }
        MatchesReplicaMapper(actual.ToArray(), expected.ToArray());
        VerifySlice003PlaylistOccurrences(layer, sources);

        var desktopApply = sources["Desktop.LiteDbRegisteredNativeEditApply"];
        Assert.Contains("CheckRegisteredNativeEditAuthority(requested)", desktopApply, StringComparison.Ordinal);
        Assert.Contains("proposed.Key != RegisteredInboundOperation(requested, page)", desktopApply, StringComparison.Ordinal);
        var hostApply = sources["Host.LiteDbRegisteredNativeEdit"];
        Assert.Contains("CheckRegisteredNativeEditAccess(submission.Access, caller, allowNewClaim: !requirePreparedAuthority)", hostApply, StringComparison.Ordinal);
        Assert.Contains("intent.Key == RegisteredNativeHostEditKey(submission)", hostApply, StringComparison.Ordinal);
        Assert.Contains("[RegisteredSourceEnvelope] = WriteRegisteredSourceEnvelope(submission)", hostApply, StringComparison.Ordinal);
        var hostRecovery = sources["Host.LiteDbRegisteredNativeEditRecovery"];
        Assert.Equal(new[] { "Version", "CanonicalSource" }, ReadMappedFields(Span(hostRecovery,
            new("private static BsonDocument WriteRegisteredSourceEnvelope(", "};"))));
        Assert.Contains("!envelope[\"Version\"].IsInt32", hostRecovery, StringComparison.Ordinal);
        Assert.Contains("!envelope[\"CanonicalSource\"].IsBinary", hostRecovery, StringComparison.Ordinal);
        Assert.Contains("RegisteredNativeEditProof.SourceEnvelope is optional", Read(Prefix + "Slice003Model"), StringComparison.Ordinal);
        Assert.Contains("RegisteredNativeEditProof.SourceEnvelope is optional", Read(Prefix + "Slice003Inventory"), StringComparison.Ordinal);

        var hostRating = sources["Host.LiteDbNativeRatings"];
        Assert.Contains("mapping[\"PublishedRevision\"] = revision;", hostRating, StringComparison.Ordinal);
        Assert.Contains("GetCollection<BsonDocument>(NativeRatingKeyCollection).Update(mapping)", hostRating, StringComparison.Ordinal);
        Assert.Contains("GetCollection<BsonDocument>(\"native_replica_agreements\").FindById(key)", hostRating, StringComparison.Ordinal);
        Assert.Contains("GetCollection<BsonDocument>(\"native_replica_bindings\").Find(Query.EQ(\"LocalCatalogId\", binding.LocalCatalogId))",
            sources["Desktop.LiteDbRegisteredNativeRating"], StringComparison.Ordinal);
        Assert.Contains("mapping.LastObservedRevision == intent.ExpectedNativeRevision", sources["Desktop.LiteDbNativeApplyJournal"], StringComparison.Ordinal);
        Assert.Contains("row[\"PublishedRevision\"].AsInt64 == intent.ExpectedNativeRevision", sources["Host.LiteDbNativeApplyJournal"], StringComparison.Ordinal);
        Assert.Equal(ReadMappedFields(Span(sources["Desktop.LiteDbDirectNativeBaseline"], new("enrollments.Insert(new BsonDocument", "});"))),
            ReadMappedFields(Span(sources["Desktop.LiteDbDirectNativeSource"], new("replicas.Insert(new BsonDocument", "});"))));
    }

    /// <summary>Verifies the shared ordered occurrence fields, including optional native Album context.</summary>
    /// <remarks>2026-12-05: TEST-RECORDS-002 binds the optional context to the real Desktop and Host BSON codecs and retains the independent legacy occurrence checks.</remarks>
    private static void VerifySlice003PlaylistOccurrences(NativeLayerRow[] layer, IReadOnlyDictionary<string, string> sources)
    {
        var desktop = sources["Desktop.LiteDbDesktopPlaylistStore"];
        var host = sources["Host.LiteDbHostPlaylistStore"];
        var desktopFields = ReadMappedFields(Span(desktop,
            new("private static BsonDocument WritePlaylistOccurrence(", "return occurrence;")));
        var hostFields = ReadMappedFields(Span(host,
            new("private static BsonDocument WriteHostPlaylistOccurrence(", "return row;")));
        foreach (var symbol in new[] { "desktopPlaylist", "desktopDraft", "hostPlaylist" })
        {
            var shape = Assert.Single(layer, row => row.Shape.Symbol == symbol).Shape;
            var expected = shape.Fields.Where(field => field.StartsWith("Entries.", StringComparison.Ordinal)).Order(StringComparer.Ordinal);
            var fields = shape.Role == "Desktop" ? desktopFields : hostFields;
            Assert.Equal(expected, fields.Select(field => "Entries." + field).Order(StringComparer.Ordinal));
        }
        Assert.Contains("if (albumContextId is { } album)", desktop, StringComparison.Ordinal);
        Assert.Contains("context.IsNull || context.IsGuid && context.AsGuid != Guid.Empty", desktop, StringComparison.Ordinal);
        Assert.Contains("if (entry.AlbumContextId is { } album)", host, StringComparison.Ordinal);
        Assert.Contains("value.AsDocument[\"AlbumContextId\"].AsGuid != Guid.Empty", host, StringComparison.Ordinal);
        var draftScope = Span(desktop, new("if (draft.CatalogScope is { } owner)", "return row;"));
        Assert.Equal(new[] { "LibraryId", "LocalCatalogId", "RegisteredPlaylistScope" }, ReadMappedFields(draftScope));
        Assert.Contains("row[\"LibraryId\"] = owner.LibraryId;", draftScope, StringComparison.Ordinal);
        Assert.Contains("row[\"LocalCatalogId\"] = owner.LocalCatalogId;", draftScope, StringComparison.Ordinal);
        Assert.Contains("row[\"LibraryId\"].IsNull && row[\"LocalCatalogId\"].IsNull", desktop, StringComparison.Ordinal);
        var registered = sources["Desktop.LiteDbRegisteredPlaylistScope"];
        var registeredFields = ReadMappedFields(Span(registered, new("private static BsonDocument WriteRegisteredPlaylistScope(",
            "private static RegisteredNativePlaylistScope? ReadRegisteredPlaylistScope(")));
        Assert.Equal(new[] { "LibraryId", "AgreementId", "SnapshotId", "LocalCatalogId", "OriginInstanceId", "AgreementRevision", "ScopeDigest" },
            registeredFields);
        Assert.Contains("row[\"RegisteredPlaylistScope\"] = WriteRegisteredPlaylistScope(scope);", draftScope, StringComparison.Ordinal);
        Assert.Contains("ReadRegisteredPlaylistScope(row[\"RegisteredPlaylistScope\"]) != scope", desktop, StringComparison.Ordinal);
        Assert.Contains("if (value.IsNull)", registered, StringComparison.Ordinal);
        Assert.Contains("scope[\"AgreementRevision\"].IsInt64", registered, StringComparison.Ordinal);
        Assert.Contains("scope[\"SnapshotId\"].IsGuid", registered, StringComparison.Ordinal);
    }

    /// <summary>Loads the exact pre-code mapper list and assigns each symbol its current verified ownership boundary.</summary>
    /// <remarks>2026-12-05: TEST-RECORDS-002 explicitly distinguishes owning writes, retained owners, observed native references and still-unowned pinned entities.</remarks>
    /// <remarks>2026-12-31: Retain the accepted Task 2 projection while the integrated TEST-RECORDS-002 case verifies the corrected Direct acknowledgment edge.</remarks>
    private static NativeLayerRow[] ReadSlice003Layer()
    {
        using var inventory = JsonDocument.Parse(Read(Prefix + "Slice003Inventory"));
        var json = inventory.RootElement.EnumerateArray().ToDictionary(row => row.GetProperty("symbol").GetString()!, StringComparer.Ordinal);
        var model = Read(Prefix + "Slice003Model");
        var elements = Entities.Matches(model).ToDictionary(match => match.Groups[1].Value, StringComparer.Ordinal);
        var mock = Read(Prefix + "Slice003Mock");
        var projection = Span(mock, new("private const string FakeProjection = \"\"\"", "\"\"\";"));
        var expected = Rows(projection[(projection.IndexOf('\n') + 1)..], 6).Select(row =>
            new CollectionShape(row[0], row[1], row[2], row[3], Words(row[4]), Words(row[5]))).ToArray();
        Assert.Equal(17, expected.Length);
        Assert.Equal(17, expected.Select(shape => shape.Symbol).Distinct(StringComparer.Ordinal).Count());
        foreach (var shape in expected)
        {
            var specification = json[shape.Symbol];
            var element = elements[shape.Symbol];
            Assert.Equal((shape.Role, shape.Name), (element.Groups[2].Value, element.Groups[3].Value));
            Assert.Equal(shape.Role, specification.GetProperty("role").GetString());
            Assert.Equal(shape.Name, specification.GetProperty("collection").GetString());
            Assert.Equal(element.Groups[4].Value, specification.GetProperty("documentShape").GetString());
            Assert.StartsWith("_id: " + shape.Key, element.Groups[4].Value, StringComparison.Ordinal);
            Assert.Equal(shape.References.Order(StringComparer.Ordinal), specification.GetProperty("relationships").EnumerateArray()
                .Where(relationship => shape.Symbol is not "desktopOperation" ||
                    relationship.GetProperty("to").GetString() is not "desktopApply")
                .Select(relationship => relationship.GetProperty("to").GetString()!).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
        }
        return expected.Select(shape => new NativeLayerRow(shape, shape.Symbol switch
        {
            "desktopNativeBinding" or "desktopNativeKey" or "desktopNativeAgreement" or "desktopApply" or "desktopNativeOutbox" or "desktopNativeConflict" or "desktopRating" or
                "hostNativeKey" or "hostNativeAgreement" or "hostNativeApply" or "hostNativeConflict" or "hostRating" => NativeMapperState.OwningWriter,
            "desktopOperation" or "desktopCheckpoint" or "desktopPlaylist" or "desktopDraft" or "hostPlaylist" => NativeMapperState.Retained,
            _ => throw new InvalidDataException("Unexpected Slice 003 mapper " + shape.Symbol)
        })).ToArray();
    }

    /// <summary>Matches each owning mapper to the production document writer, key and independently checked relationship sites.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities keeps strict accepted field boundaries and exact journal relationships.</remarks>
    private static WriterWitness FindSlice003WriterWitness(string symbol) => symbol switch
    {
        "desktopNativeBinding" => new("LiteDbNativeLibraryBindings", "NativeLibraryBindings = ", "private static BsonDocument WriteNativeBinding(",
            [new("private static BsonDocument WriteNativeBinding(", "};")], [], []),
        "desktopNativeKey" => new("LiteDbNativeLibraryBindings", "NativeEntityKeys = ", "private static BsonDocument NativeEntityKeyId(",
            [new("private static BsonDocument WriteNativeKey(", "};")], [],
            [("desktopNativeBinding", "proposed.LocalCatalogId != owner.LocalCatalogId")]),
        "desktopNativeAgreement" => new("LiteDbDirectNativeBaseline", "NativeReplicaBindings = ", "private static BsonDocument NativeReplicaEnrollmentId(",
            [new("enrollments.Insert(new BsonDocument", "});")], [],
            [("desktopNativeBinding", "[\"LocalCatalogId\"] = binding.LocalCatalogId"),
                ("directAgreement", "DirectNativeAuthorityMatches(authority, approval, repository.Find(key.AgreementId))")]),
        "hostNativeKey" => new("LiteDbNativeApplyJournal", "NativeRatingKeyCollection = ", "private static BsonDocument HostNativeApplyMappingId(",
            [new("private static BsonDocument WriteHostNativeApplyMapping(", "};")], [], []),
        "hostNativeAgreement" => new("LiteDbNativeReplicaEnrollment", "NativeReplicaAgreements = ", "private static BsonDocument NativeEnrollmentAgreementKey(",
            [new("agreements.Upsert(new BsonDocument", "});")], [],
            [("hostInstance", "GetCollection<BsonDocument>(\"registered_instances\")")]),
        "desktopNativeOutbox" => new("LiteDbNativeEditOutbox", "NativeEditOutboxCollection = ", "private static BsonDocument NativeOutboxId(",
            [new("private static BsonDocument WritePreparedNativeEdit(", "\n    };")],
            ["Operation", "ApprovedIntentDigest", "ApprovalOperationId", "ReviewVersion", "DirectPeerBatch", "NativeDirectCatalog",
                "DirectLocalApproval", "ConfigPath", "CatalogPath", "MusicRoot", "State", "Agreements"],
            [("desktopBatchReceipt", "NativeSealMatches(repository.Read(scope)"), ("desktopNativeKey", "CommitDesktopNativeApplyMapping(entry.Approval.Intent")]),
        "desktopApply" or "hostNativeApply" => new("NativeApplyJournalStorage", "GetCollection<BsonDocument>(",
            "private static BsonDocument ScopeKey(", [new("var row = new BsonDocument(ScopeKey(intent.Key))", "Journal.Insert(row)"),
                new("row[\"VerifiedOutcome\"] = outcome;", "Journal.Update(row)"), new("row[\"ConflictId\"] = conflict.ConflictId;", "Journal.Update(row)")],
            ["ConflictId"],
            [(symbol == "desktopApply" ? "desktopNativeKey" : "hostNativeKey", "if (!matchesCurrentOwner(intent))"),
                (symbol == "desktopApply" ? "desktopNativeAgreement" : "hostNativeAgreement", "[\"AgreementId\"] = key.AgreementId")]),
        "desktopNativeConflict" or "hostNativeConflict" => new("NativeApplyJournalStorage", "GetCollection<BsonDocument>(",
            "private static BsonDocument ConflictKey(", [new("private BsonDocument WriteConflict(", "private static BsonValue LongOrNull")],
            symbol == "desktopNativeConflict" ? ["Operation", "ApprovedIntentDigest", "CompetingOperation", "ObservedNative", "ObservedFile"] :
                ["Operation", "ApprovedIntentDigest", "CompetingOperation", "ObservedNative", "ObservedFile", "BothNativeRevisions"],
            [(symbol == "desktopNativeConflict" ? "desktopApply" : "hostNativeApply", "var existing = Read(conflict.Operation);")]),
        "desktopRating" => new("LiteDbNativeRatings", "NativeRatingCollection = ", "private static BsonDocument NativeRatingId(",
            [new("private void SaveAcceptedNativeTrackRating(", "private static BsonDocument NativeRatingId(")], [],
            [("desktopNativeKey", "FindExactNativeRatedItem(target) is not { } mapping"),
                ("desktopOperation", "SaveRatingReceipt(operations, scope, mutation.OperationId, NativeRatingCommand, intent, receipt)")]),
        "hostRating" => new("LiteDbNativeRatings", "NativeRatingCollection = ", "private static BsonDocument HostNativeRatingId(",
            [new("private void SaveHostAcceptedNativeTrackRating(", "private static NativeAcceptedTrackRating? DecodeNativeHostAcceptedRating(")], [],
            [("hostNativeKey", "var mapping = FindHostNativeRatedItem(target);"), ("hostReceipt", "receipts.Insert(new BsonDocument")]),
        _ => throw new InvalidDataException("Missing production writer witness for " + symbol)
    };

    /// <summary>Reads embedded production sources, including the shared journal compiled for both database owners.</summary>
    /// <remarks>2026-12-05: TEST-RECORDS-002 inventories all production collection references for each role.</remarks>
    private static Dictionary<string, string> ReadProductionSources()
    {
        var sources = typeof(LiteDbC4EntityParityTests).Assembly.GetManifestResourceNames()
            .Where(name => name.StartsWith(Prefix + "Desktop.", StringComparison.Ordinal) || name.StartsWith(Prefix + "Host.", StringComparison.Ordinal))
            .ToDictionary(name => name[Prefix.Length..], name => Read(name), StringComparer.Ordinal);
        var journal = Read(Prefix + "Shared.NativeApplyJournalStorage");
        sources.Add("Desktop.NativeApplyJournalStorage", journal);
        sources.Add("Host.NativeApplyJournalStorage", journal);
        return sources;
    }

    /// <summary>Finds a scoped production writer or its approved mechanical fixture declaration.</summary>
    /// <remarks>2026-12-05: TEST-RECORDS-002 rejects missing or out-of-order writer anchors.</remarks>
    private static string Span(string source, SourceSpan span)
    {
        var start = source.IndexOf(span.Start, StringComparison.Ordinal);
        Assert.True(start >= 0, "Native mapper start anchor is missing: " + span.Start);
        var end = source.IndexOf(span.End, start + span.Start.Length, StringComparison.Ordinal);
        Assert.True(end > start, "Native mapper end anchor is missing: " + span.End);
        return source[start..end];
    }

    /// <summary>Extracts stored field names in actual compound key order.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities retains identity term order separately from unordered BSON fields.</remarks>
    private static string[] ReadMappedFields(string source) => MappedFields.Matches(source).Select(match => match.Groups[1].Value).ToArray();

    /// <summary>Reads the independently approved whitespace-delimited model terms.</summary>
    /// <remarks>2026-12-05: TEST-RECORDS-002 uses the existing approved native mapper fixture projection.</remarks>
    private static string[] Words(string source) => source.Split(' ', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
}
