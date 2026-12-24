using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.PeerSync;

/// <summary>Reads the held rating for the selected Direct catalog and its current owning values.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation requires review before overwriting independently accepted stars.</remarks>
public sealed record GetDirectNativeRatingConflicts(DirectPeerCatalogTarget Target) : IQuery<ImmutableArray<DirectNativeRatingConflict>>;

/// <summary>Contains one independently observed app-owned rating and native Item revision. Absence has no accepted rating record.</summary>
public sealed record DirectNativeRatingConflictOwner(NativeAcceptedTrackRating? Accepted, long ItemRevision);

/// <summary>Pins the exact held rating delivery, selected native Item and current local sidecar before an explicit choice.</summary>
public sealed record DirectNativeRatingConflictToken(DirectNativeEditScope Scope, Guid LocalCatalogId, Guid StableTrackId,
    long Position, Guid OriginalOperationId, string DeliveryDigest, DirectNativeRatingConflictOwner Local, string? AuthorCompetitionDigest = null);

/// <summary>Compares the held author edition with the observed and current local rating, including a possible newer author edition.</summary>
public sealed record DirectNativeRatingConflict(DirectNativeRatingConflictToken Token, NativeAcceptedTrackRating? AuthorBefore,
    NativeAcceptedTrackRating Incoming, NativeAcceptedTrackRating? ObservedWhenHeld, bool HasActiveConsent,
    DirectNativeConflictReviewState ReviewState = DirectNativeConflictReviewState.Available, DirectNativeRatingConflictOwner? AuthorCompetition = null,
    string? TrackTitle = null);

/// <summary>Approves one rating decision under the still-current consent, owner and immutable original delivery.</summary>
public sealed record ResolveDirectNativeRatingConflict(DirectPeerCatalogTarget Target, DirectNativeRatingConflictToken Expected,
    DirectNativeMetadataChoice Choice) : ICommand<DirectNativeRatingResolutionReceipt>;

/// <summary>Distinguishes an independently verified local apply, pending choice or verified author outcome.</summary>
public enum DirectNativeRatingResolutionState { PeerApplied = 1, AwaitingAuthor = 2, AuthorSuperseded = 3, Competing = 4 }

/// <summary>Returns the exact scoped approval and its durable state.</summary>
public sealed record DirectNativeRatingResolutionReceipt(Guid ResolutionOperationId, DirectNativeRatingConflictToken Expected,
    DirectNativeMetadataChoice Choice, DirectNativeRatingResolutionState State);
