using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BeetsMan.Host.Contracts.V1;

/// <summary>Identifies the exact registered desktop, operator and complete writable native library offered for replication.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-full-replica and ac-mutual-enrollment pin both peers and all writable metadata and audio.</remarks>
public sealed record NativeReplicaEnrollmentTerms(int Version, Guid LibraryId, Guid AgreementId, Guid DesktopInstanceId,
    Guid OperatorInstanceId, Guid SourceNativeCatalogId, long ScopeRevision, bool WritableMetadata, bool AllAudio);

/// <summary>Proposes the exact versioned terms and the deadline for both consent decisions.</summary>
public sealed record NativeReplicaEnrollmentOffer(NativeReplicaEnrollmentTerms Terms, DateTimeOffset ExpiresAtUtc, Guid OperationId)
{
    /// <summary>When supplied, requires this exact authenticated actor before accepting the offer.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ExpectedActorInstanceId { get; init; }
}

/// <summary>Records a fresh explicit decision on the exact pending agreement and review digest.</summary>
public sealed record NativeReplicaEnrollmentDecision(Guid OperationId, long ExpectedAgreementRevision, string ScopeDigest,
    [property: JsonRequired] bool Approve)
{
    /// <summary>When supplied, requires this exact authenticated actor before recording the decision.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ExpectedActorInstanceId { get; init; }
}

/// <summary>Disables future exchange under one exact version and scope of an agreement.</summary>
public sealed record NativeReplicaEnrollmentRevocation(Guid OperationId, long ExpectedAgreementRevision, string ScopeDigest)
{
    /// <summary>When supplied, requires this exact authenticated actor before revoking the agreement.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? ExpectedActorInstanceId { get; init; }
}

/// <summary>Distinguishes offers, operator decisions and the terminal state of an existing agreement.</summary>
public enum NativeReplicaEnrollmentState { Pending = 1, Active = 2, Refused = 3, Revoked = 4, Expired = 5 }

/// <summary>Shows the agreed scope and independent approvals without exposing host paths or credentials.</summary>
public sealed record NativeReplicaEnrollmentSnapshot(NativeReplicaEnrollmentTerms Terms, string ScopeDigest, long AgreementRevision,
    NativeReplicaEnrollmentState State, DateTimeOffset ExpiresAtUtc, bool DesktopApproved, bool OperatorApproved);

/// <summary>Identifies the active owning agreement revision and digest required at a replica access boundary.</summary>
public sealed record NativeReplicaEnrollmentAccess(Guid LibraryId, Guid AgreementId, long AgreementRevision, string ScopeDigest);

/// <summary>Validates and hashes the versioned enrollment scope independently of user-selected names and runtime addresses.</summary>
/// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract disallows a narrow authorization from granting complete-replica access.</remarks>
public static class NativeReplicaEnrollmentProtocol
{
    /// <summary>The current complete-replica scope protocol version.</summary>
    public const int Version = 1;

    /// <summary>Validates all identities and requires the full writable replica scope.</summary>
    public static bool IsComplete(NativeReplicaEnrollmentTerms? terms) =>
        terms is { Version: Version, ScopeRevision: > 0, WritableMetadata: true, AllAudio: true } &&
        terms.LibraryId != Guid.Empty && terms.AgreementId != Guid.Empty && terms.DesktopInstanceId != Guid.Empty &&
        terms.OperatorInstanceId != Guid.Empty && terms.SourceNativeCatalogId != Guid.Empty &&
        terms.DesktopInstanceId != terms.OperatorInstanceId;

    /// <summary>Computes the canonical SHA-256 fingerprint of the exact typed scope.</summary>
    public static string ComputeScopeDigest(NativeReplicaEnrollmentTerms terms) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(terms,
            NativeReplicaEnrollmentJson.Default.NativeReplicaEnrollmentTerms)));

    /// <summary>Checks the canonical uppercase representation of a scope fingerprint.</summary>
    public static bool IsScopeDigest(string? digest) => digest is { Length: 64 } && digest.All(char.IsAsciiHexDigitUpper);
}

/// <summary>Names the authenticated registered-host enrollment endpoints.</summary>
public static class NativeReplicaEnrollmentRoutes
{
    public const string DirectoryPattern = "/api/v1/libraries/{libraryId:guid}/native-replica-enrollment";
    public const string AgreementPattern = DirectoryPattern + "/{agreementId:guid}";
    public const string DecisionPattern = AgreementPattern + "/decision";
    public const string RevokePattern = AgreementPattern + "/revoke";

    /// <summary>Returns the scoped directory path without accepting a caller-provided principal.</summary>
    public static string DirectoryPath(Guid libraryId) => $"api/v1/libraries/{libraryId:D}/native-replica-enrollment";

    /// <summary>Returns the exact selected library and agreement URL path.</summary>
    public static string AgreementPath(Guid libraryId, Guid agreementId) =>
        DirectoryPath(libraryId) + $"/{agreementId:D}";

    /// <summary>Returns the path for a decision on the selected library and agreement.</summary>
    public static string DecisionPath(Guid libraryId, Guid agreementId) => AgreementPath(libraryId, agreementId) + "/decision";

    /// <summary>Returns the path for revoking the selected library and agreement.</summary>
    public static string RevokePath(Guid libraryId, Guid agreementId) => AgreementPath(libraryId, agreementId) + "/revoke";
}

/// <summary>Serializes the exact typed consent wire and owning receipt in trimmed builds.</summary>
[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(NativeReplicaEnrollmentTerms))]
[JsonSerializable(typeof(NativeReplicaEnrollmentOffer))]
[JsonSerializable(typeof(NativeReplicaEnrollmentDecision))]
[JsonSerializable(typeof(NativeReplicaEnrollmentRevocation))]
[JsonSerializable(typeof(NativeReplicaEnrollmentSnapshot))]
[JsonSerializable(typeof(NativeReplicaEnrollmentAccess))]
[JsonSerializable(typeof(NativeReplicaEnrollmentDirectory))]
public sealed partial class NativeReplicaEnrollmentJson : JsonSerializerContext;
