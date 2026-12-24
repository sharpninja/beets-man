using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using LiteDB;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Retains the canonical original inbound envelope and its independently selected local owner.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation restores a prepared input without reacquiring it from the sender.</remarks>
internal static class NativeInboundRecoveryEnvelope
{
    internal const string Column = "InboundRecovery";

    /// <summary>Encodes the exact typed envelope without credentials in the same owning database transaction as preparation.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories retains a versioned source and exact local paths.</remarks>
    internal static BsonDocument Write<T>(T envelope, JsonTypeInfo<T> type, NativeLibraryBinding owner)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(envelope, type);
        return new()
        {
            ["Version"] = 1, ["Body"] = body, ["BodyDigest"] = Digest(body),
            ["LocalCatalogId"] = owner.LocalCatalogId, ["BindingRevision"] = owner.Revision,
            ["ConfigPath"] = owner.ConfigPath, ["CatalogPath"] = owner.CatalogPath, ["MusicRoot"] = owner.MusicRoot
        };
    }

    /// <summary>Checks the format, owner and canonical digest before exposing a candidate for normal application admission.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract rejects unsupported versions, changed approvals and changed local paths before decoding or invoking the worker.</remarks>
    internal static Outcome<T?> Read<T>(BsonValue stored, JsonTypeInfo<T> type, NativeLibraryBinding owner, string route) where T : class
    {
        if (stored.IsNull)
            return new Outcome<T?>.Success(null);
        if (!HasKnownVersion(stored))
            return new Outcome<T?>.DependencyFailure($"{route}-inbound-recovery-version-unsupported", false);

        var row = stored.AsDocument;
        if (!MatchesOwner(row, owner))
            return new Outcome<T?>.Conflict($"{route}-inbound-recovery-owner-changed", owner.Revision);
        if (!row["Body"].IsBinary || !TextEquals(row["BodyDigest"], Digest(row["Body"].AsBinary)))
            return new Outcome<T?>.DependencyFailure($"{route}-inbound-recovery-proof-invalid", false);

        try
        {
            var body = row["Body"].AsBinary;
            var decoded = JsonSerializer.Deserialize(body, type);
            return decoded is not null && body.AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(decoded, type))
                ? new Outcome<T?>.Success(decoded)
                : new Outcome<T?>.DependencyFailure($"{route}-inbound-recovery-proof-invalid", false);
        }
        catch (JsonException)
        {
            return new Outcome<T?>.DependencyFailure($"{route}-inbound-recovery-proof-invalid", false);
        }
    }

    /// <summary>Preserves the initial local owner and paths while the operation is still prepared.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract fences changed scopes during local prepare, apply, and final readback.</remarks>
    internal static bool MatchesOwner(BsonDocument row, NativeLibraryBinding owner) =>
        GuidMatches(row["LocalCatalogId"], owner.LocalCatalogId) && row["BindingRevision"].IsInt64 &&
        row["BindingRevision"].AsInt64 == owner.Revision && TextEquals(row["ConfigPath"], owner.ConfigPath) &&
        TextEquals(row["CatalogPath"], owner.CatalogPath) && TextEquals(row["MusicRoot"], owner.MusicRoot);

    /// <summary>Preserves the legacy no-envelope route and rejects invalid new records on all prepared admission paths.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation verifies retaining the same selected owner even after a retransmission.</remarks>
    internal static bool CanReadPrepared(BsonValue stored, NativeLibraryBinding owner) =>
        stored.IsNull || HasKnownVersion(stored) && MatchesOwner(stored.AsDocument, owner);

    private static bool HasKnownVersion(BsonValue stored) =>
        stored.IsDocument && stored.AsDocument["Version"].IsInt32 && stored.AsDocument["Version"].AsInt32 == 1;

    private static bool GuidMatches(BsonValue value, Guid expected) => value.IsGuid && value.AsGuid == expected;
    private static bool TextEquals(BsonValue value, string expected) =>
        value.IsString && string.Equals(value.AsString, expected, StringComparison.Ordinal);
    private static string Digest(ReadOnlySpan<byte> body) => Convert.ToHexString(SHA256.HashData(body));
}
