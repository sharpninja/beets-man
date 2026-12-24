using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.PeerSync;

/// <summary>Reads held app-owned replication groups for the selected Direct replica.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation exposes the whole group and exact owned versions before an explicit resolution.</remarks>
public sealed record GetDirectNativeAppRecordConflicts(DirectPeerCatalogTarget Target) : IQuery<ImmutableArray<DirectNativeAppRecordConflict>>;

/// <summary>Pins the exact incoming frame, complete reviewed local group and original author positions.</summary>
public sealed record DirectNativeAppRecordConflictToken(DirectNativeEditScope Scope, Guid LocalCatalogId, Guid OriginalOperationId,
    long PreviousRevision, long IncomingRevision, string FrameSha256, string LocalGroupSha256, string? AuthorCompetitionSha256 = null);

/// <summary>Contains one ordered playlist, favorite or historical record with its independent owning revision.</summary>
public sealed record DirectNativeAppRecordEdition(CatalogEntityKind Kind, Guid RecordId, long OwnerRevision,
    PublishedPlaylist? Playlist, CatalogFeedChange? Listener);

/// <summary>Compares the exact local and incoming app-owned values for an entire held group.</summary>
public sealed record DirectNativeAppRecordConflict(DirectNativeAppRecordConflictToken Token, CatalogEntityKind HeldKind,
    Guid HeldRecordId, ImmutableArray<DirectNativeAppRecordEdition> Local, ImmutableArray<DirectNativeAppRecordEdition> Peer, bool HasActiveConsent,
    ImmutableArray<DirectNativeAppRecordEdition> AuthorCompetition = default,
    DirectNativeConflictReviewState ReviewState = DirectNativeConflictReviewState.Available);

/// <summary>Authorizes one complete reviewed group choice against the original immutable delivery.</summary>
public sealed record ResolveDirectNativeAppRecordConflict(DirectPeerCatalogTarget Target, DirectNativeAppRecordConflictToken Expected,
    DirectNativeMetadataChoice Choice) : ICommand<DirectNativeAppRecordResolutionReceipt>;

/// <summary>Distinguishes a locally applied peer group from a local choice awaiting author confirmation.</summary>
public enum DirectNativeAppRecordResolutionState { PeerApplied = 1, AwaitingAuthor = 2, AuthorSuperseded = 3, Competing = 4 }

/// <summary>Returns the exact resolution operation and owning state.</summary>
public sealed record DirectNativeAppRecordResolutionReceipt(Guid ResolutionOperationId, DirectNativeAppRecordConflictToken Expected,
    DirectNativeMetadataChoice Choice, DirectNativeAppRecordResolutionState State);

/// <summary>Provides canonical serialization for the retained owner group and explicit review choice.</summary>
[JsonSerializable(typeof(ImmutableArray<DirectNativeAppRecordEdition>), TypeInfoPropertyName = "Editions")]
[JsonSerializable(typeof(DirectNativeAppRecordConflictToken))]
[JsonSerializable(typeof(DirectNativeAppRecordResolutionReceipt))]
public sealed partial class DirectNativeAppRecordConflictJson : JsonSerializerContext
{
    /// <summary>Hashes the complete ordered edition group and current owning revisions.</summary>
    public static string Fingerprint(ImmutableArray<DirectNativeAppRecordEdition> editions) => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(editions, Default.Editions)));
}
