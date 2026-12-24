using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.Configuration;

/// <summary>Identifies the exact legacy library and playback session owned by a desktop profile.</summary>
/// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-legacy-selection isolates migration from other profiles and sessions.</remarks>
public sealed record NativeReferenceMigrationScope(Guid ProfileId, Guid LegacyLibraryId, Guid LegacySessionId, string LegacyMusicRoot);

/// <summary>Distinguishes each kind of durable legacy reference without collapsing duplicate occurrences.</summary>
public enum NativeLegacyReferenceKind { Rating, Playlist, Draft, Queue, History, PendingPlaylist }

/// <summary>Records a legacy reference and the exact persisted parent from which it was observed.</summary>
public sealed record NativeLegacyReference(NativeLegacyReferenceKind Kind, string OwnerKey, Guid ReferenceId, Guid TrackId,
    Guid? AlbumContextId, string? RelativePath, int? Rating, string OwnerDigest, string? TrackDigest);

/// <summary>Explains why a legacy reference is eligible for cutover or remains in the legacy profile.</summary>
public enum NativeReferenceMigrationDisposition
{
    Move, ReuseRating, Missing, Ambiguous, DifferentRoot, UnverifiedItem, UnverifiedAlbum, RatingConflict, PendingPlaylist, UnverifiedDraft
}

/// <summary>Shows the proposed effect, including the exact verified native identity and previous accepted rating.</summary>
public sealed record NativeReferenceMigrationEntry(NativeLegacyReference Source, NativeReferenceMigrationDisposition Disposition,
    NativeEntityKey? Item, NativeEntityKey? Album, NativeAcceptedTrackRating? BeforeRating)
{
    /// <summary>Indicates that the exact listed effect can be accepted.</summary>
    [JsonIgnore]
    public bool CanApply => Disposition is NativeReferenceMigrationDisposition.Move or NativeReferenceMigrationDisposition.ReuseRating;
}

/// <summary>Captures the full review, its source scope and the destination revision.</summary>
/// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-legacy-selection requires explicit approval of exact native revisions and local effects.</remarks>
public sealed record NativeReferenceMigrationReview(int Version, Guid ReviewId, NativeReferenceMigrationScope Scope, Guid LibraryId,
    Guid LocalCatalogId, long BindingRevision, ImmutableArray<NativeReferenceMigrationEntry> Entries)
{
    /// <summary>Computes the digest used to approve or retry this exact displayed review.</summary>
    public string ComputeDigest() => Convert.ToHexString(SHA256.HashData(
        JsonSerializer.SerializeToUtf8Bytes(this, NativeReferenceMigrationJson.Default.NativeReferenceMigrationReview)));
}

/// <summary>Provides the independently read-back durable outcome of an approved cutover.</summary>
public sealed record NativeReferenceMigrationReceipt(NativeReferenceMigrationReview Review, string ReviewDigest, long BindingRevision,
    int Moved, int Reused, int Retained);

/// <summary>Reports whether migration is unnecessary, awaits approval, or has a verified durable outcome.</summary>
public sealed record NativeReferenceMigrationStatus(bool RequiresReview, NativeReferenceMigrationReceipt? Receipt);

/// <summary>Pairs a stable destination track with its accepted app-owned rating.</summary>
public sealed record NativeMigrationRating(Guid StableTrackId, NativeAcceptedTrackRating Rating);

/// <summary>Builds a read-only, versioned review of the legacy migration.</summary>
public sealed record PreviewNativeReferenceMigration : ICommand<NativeReferenceMigrationReview>;

/// <summary>Approves only the specific review and digest presented to the listener.</summary>
public sealed record ApproveNativeReferenceMigration(Guid ReviewId, string ReviewDigest) : ICommand<NativeReferenceMigrationReceipt>;

/// <summary>Discards an unapproved in-memory review.</summary>
public sealed record CancelNativeReferenceMigration(Guid ReviewId) : ICommand<bool>;

/// <summary>Reads the durable activation gate of the bound profile.</summary>
public sealed record GetNativeReferenceMigrationStatus : IQuery<NativeReferenceMigrationStatus>;

/// <summary>Records a verified empty cutover so subsequent native records are never treated as legacy.</summary>
public sealed record CompleteEmptyNativeReferenceMigration : ICommand<NativeReferenceMigrationReceipt>;

/// <summary>Owns migration reads and the atomic application and verification of approved app state.</summary>
/// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories keeps writes within the desktop storage transaction lane.</remarks>
public interface INativeReferenceMigrationStore
{
    Task<Outcome<NativeReferenceMigrationStatus>> ReadNativeReferenceMigrationStatusAsync(NativeReferenceMigrationScope scope,
        CancellationToken token);
    Task<Outcome<ImmutableArray<NativeLegacyReference>>> ReadLegacyReferencesAsync(NativeReferenceMigrationScope scope,
        CancellationToken token);
    Task<Outcome<ImmutableArray<NativeMigrationRating>>> ReadMigrationRatingsAsync(Guid libraryId, ImmutableArray<Guid> trackIds,
        CancellationToken token);
    Task<Outcome<NativeReferenceMigrationReceipt?>> ReadNativeReferenceMigrationReceiptAsync(Guid profileId, Guid reviewId,
        CancellationToken token);
    Task<Outcome<NativeReferenceMigrationReceipt>> CompleteEmptyNativeReferenceMigrationAsync(NativeReferenceMigrationScope scope,
        CancellationToken token);
    Task<Outcome<NativeReferenceMigrationReceipt>> CommitNativeReferenceMigrationAsync(NativeReferenceMigrationReview review,
        CancellationToken token);
}

/// <summary>Serializes the typed migration review and receipt in trimmed self-contained builds.</summary>
[JsonSerializable(typeof(NativeReferenceMigrationReview))]
[JsonSerializable(typeof(NativeReferenceMigrationReceipt))]
[JsonSerializable(typeof(NativeReferenceMigrationEntry))]
public sealed partial class NativeReferenceMigrationJson : JsonSerializerContext;
