using System.Security.Cryptography;
using BeetsMan.Host.Application;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using JsonException = System.Text.Json.JsonException;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Host.Adapters.Persistence;

public sealed partial class LiteDbHostPlaylistStore
{
    private const string RegisteredSourceEnvelope = "SourceEnvelope";
    private const int RegisteredSourceEnvelopeVersion = 1;
    private const string RegisteredNativeEditPhysicalOwner = "PhysicalOwner";

    /// <summary>Loads prepared Registered author submissions from the exact private Host library.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation restores a source solely from trusted retained proof.</remarks>
    Task<HostOutcome<IReadOnlyList<SubmitRegisteredNativeEdit>>> IHostRegisteredNativeEditStore.ReadPreparedNativeEditSourcesAsync(
        Guid library, CancellationToken token) => OnLaneAsync<IReadOnlyList<SubmitRegisteredNativeEdit>>(() =>
    {
        var prepared = database.GetCollection<BsonDocument>("native_apply_journal")
            .Find(Query.And(Query.EQ("LibraryId", library), Query.EQ("State", nameof(NativeApplyState.Prepared))));
        var submissions = new List<SubmitRegisteredNativeEdit>();
        foreach (var row in prepared)
        {
            token.ThrowIfCancellationRequested();
            if (ReadRegisteredSourceEnvelope(row) is { } submission)
                submissions.Add(submission);
        }
        return new HostOutcome<IReadOnlyList<SubmitRegisteredNativeEdit>>.Success(submissions);
    }, token);

    /// <summary>Encodes the original authorized DTO with its exact canonical fingerprint representation.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-c4-entities retains a versioned source envelope alongside the translated owner intent.</remarks>
    private static BsonDocument WriteRegisteredSourceEnvelope(SubmitRegisteredNativeEdit source) => new()
    {
        ["Version"] = RegisteredSourceEnvelopeVersion,
        ["CanonicalSource"] = JsonSerializer.SerializeToUtf8Bytes(source, RegisteredNativeEditJson.Default.SubmitRegisteredNativeEdit)
    };

    /// <summary>Records the Host's selected locations alongside the original source and translated approval.</summary>
    /// <remarks>2026-12-06: TR-RECORDS-ARCH-001#ac-litedb-c4-entities stores the physical owner in the same preparation transaction.</remarks>
    private static BsonDocument WriteRegisteredPhysicalOwner(NativeLibraryLocations owner) => new()
    {
        ["ConfigurationPath"] = owner.ConfigurationPath,
        ["CatalogPath"] = owner.CatalogPath,
        ["MusicRoot"] = owner.MusicRoot
    };

    /// <summary>Reads a valid physical selection or identifies a preparation with unavailable owner proof.</summary>
    /// <remarks>2026-12-06: FR-LIBRARYREPLICA-001#ac-durable-reconciliation leaves legacy and malformed owner proof held.</remarks>
    private static NativeLibraryLocations? ReadRegisteredPhysicalOwner(BsonDocument proof)
    {
        if (!proof[RegisteredNativeEditPhysicalOwner].IsDocument)
            return null;
        var owner = proof[RegisteredNativeEditPhysicalOwner].AsDocument;
        if (Text(owner, "ConfigurationPath") is not { } configuration || !Path.IsPathFullyQualified(configuration) ||
            Text(owner, "CatalogPath") is not { } catalog || !Path.IsPathFullyQualified(catalog) ||
            Text(owner, "MusicRoot") is not { } music || !Path.IsPathFullyQualified(music))
            return null;
        return new(configuration, catalog, music);
    }

    /// <summary>Checks raw version and canonical identity before trusting a prepared source for recovery.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation leaves prior or foreign proof unavailable to the local worker.</remarks>
    private static SubmitRegisteredNativeEdit? ReadRegisteredSourceEnvelope(BsonDocument row)
    {
        if (!row[RegisteredNativeEditProof].IsDocument || !row["LibraryId"].IsGuid || !row["OriginInstanceId"].IsGuid)
            return null;
        var proof = row[RegisteredNativeEditProof].AsDocument;
        if (!proof[RegisteredSourceEnvelope].IsDocument)
            return null;
        var envelope = proof[RegisteredSourceEnvelope].AsDocument;
        if (!envelope["Version"].IsInt32 || envelope["Version"].AsInt32 != RegisteredSourceEnvelopeVersion ||
            !envelope["CanonicalSource"].IsBinary || envelope["CanonicalSource"].AsBinary is not { Length: > 0 } bytes ||
            !string.Equals(Text(proof, "SourceFingerprint"), Convert.ToHexString(SHA256.HashData(bytes)), StringComparison.Ordinal))
            return null;

        SubmitRegisteredNativeEdit? source;
        try { source = JsonSerializer.Deserialize(bytes, RegisteredNativeEditJson.Default.SubmitRegisteredNativeEdit); }
        catch (JsonException) { return null; }
        if (source is null || !ValidRegisteredNativeAuthorEdit(source, new(row["LibraryId"].AsGuid, row["OriginInstanceId"].AsGuid)))
            return null;
        if (!MatchesRegisteredSourceProof(row, proof, source) ||
            !bytes.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(source, RegisteredNativeEditJson.Default.SubmitRegisteredNativeEdit)))
            return null;
        return source;
    }

    private static bool MatchesRegisteredSourceProof(BsonDocument row, BsonDocument proof, SubmitRegisteredNativeEdit source)
    {
        var key = RegisteredNativeHostEditKey(source);
        return row["_id"].IsDocument && row["_id"].AsDocument.Equals(RegisteredNativeEditJournalKey(key)) &&
            row["AgreementId"].IsGuid && row["AgreementId"].AsGuid == key.AgreementId &&
            row["OperationId"].IsGuid && row["OperationId"].AsGuid == key.OperationId &&
            proof["AuthorPosition"].IsInt64 && proof["AuthorPosition"].AsInt64 == source.Edit.Position &&
            proof["SnapshotId"].IsGuid && proof["SnapshotId"].AsGuid == source.Access.SnapshotId &&
            string.Equals(Text(proof, "OriginalApprovalDigest"), source.Edit.Approval.ApprovedIntentDigest, StringComparison.Ordinal);
    }
}
