using System.Collections.Immutable;
using System.Text.Json.Serialization;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.MetadataProviders;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.NativeIntake;

/// <summary>Captures selected files, directories, or archives in the current desktop intake owner.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag preserves the user selected source roots and original order.</remarks>
public sealed record SelectNativeImportSources(Guid IntakeOwnerId, ImmutableArray<string> DroppedPaths = default,
    NativeImportPickerKind Picker = NativeImportPickerKind.Files)
    : ICommand<NativeImportSourceSelection>;

/// <summary>Identifies which type of local roots the native picker should collect.</summary>
public enum NativeImportPickerKind { Files, Folders }

/// <summary>Starts review for a registered selection or verified Task 4 publication.</summary>
public sealed record BeginNativeImport(Guid IntakeOwnerId, NativeImportInput Source) : ICommand<NativeImportReview>;

/// <summary>Revises exact decisions or replaces an unavailable provider for one source.</summary>
public sealed record ReviseNativeImport(Guid ReviewId, long ExpectedRevision, ImmutableArray<NativeImportDecision> Decisions,
    NativeImportProviderRecovery? Recovery = null) : ICommand<NativeImportReview>;

/// <summary>Applies one current approved native import intent, or replays its retained outcome.</summary>
public sealed record ApplyNativeImport(NativeImportApproval Approval) : ICommand<NativeImportReceipt>;

/// <summary>Reads the exact current review and verified outcomes under the selected owner.</summary>
public sealed record GetNativeImport(Guid ReviewId) : IQuery<NativeImportSnapshot>;

/// <summary>Reopens only selected failed sources while preserving the remaining source outcomes.</summary>
public sealed record ReviewFailedNativeImport(Guid ReviewId, long ExpectedRevision, ImmutableArray<Guid> FailedSourceIds)
    : ICommand<NativeImportReview>;

/// <summary>Identifies an exact trusted intake source owner.</summary>
[System.Text.Json.Serialization.JsonPolymorphic]
[System.Text.Json.Serialization.JsonDerivedType(typeof(NativeImportInput.Picked), "picked")]
[System.Text.Json.Serialization.JsonDerivedType(typeof(NativeImportInput.PublishedMedia), "published")]
[System.Text.Json.Serialization.JsonDerivedType(typeof(NativeImportInput.ExistingTracks), "existing")]
[System.Text.Json.Serialization.JsonDerivedType(typeof(NativeImportInput.Mixed), "mixed")]
public abstract record NativeImportInput
{
    private NativeImportInput() { }

    /// <summary>Uses the selected source token previously registered by this desktop intake owner.</summary>
    public sealed record Picked(Guid SourceSelectionToken) : NativeImportInput;

    /// <summary>Uses an ordered subset from the producer's exact published revision.</summary>
    public sealed record PublishedMedia(Guid JobId, long JobRevision, ImmutableArray<PublishedMediaMember> Members) : NativeImportInput;

    /// <summary>Reads selected existing native tracks without introducing new input paths.</summary>
    public sealed record ExistingTracks(ImmutableArray<NativeImportRetagTarget> Tracks) : NativeImportInput;

    /// <summary>Combines selected local roots and existing-track retag targets in reviewed order.</summary>
    public sealed record Mixed(Guid SourceSelectionToken, ImmutableArray<NativeImportOrderedTrack> Tracks) : NativeImportInput;
}

/// <summary>Identifies one producer-published member by its ordinal and independently verified media hash.</summary>
public sealed record PublishedMediaMember(int PublishedOrdinal, string Sha256);

/// <summary>Identifies the exact ordered roots accepted for review.</summary>
public sealed record NativeImportSourceSelection(Guid Token, ImmutableArray<NativeImportSelectedSource> Sources);

/// <summary>Identifies one selected source without permitting an apply caller to substitute its path.</summary>
public sealed record NativeImportSelectedSource(Guid Id, int Ordinal, string Name);

/// <summary>Identifies a selected provider candidate on one scoped review.</summary>
public sealed record NativeImportCandidateKey(string ProviderId, string CandidateId);

/// <summary>Pins the exact scoped stable Item and observed revision for catalog-only retagging.</summary>
public sealed record NativeImportRetagTarget(Guid StableTrackId, long ExpectedRevision);

/// <summary>Inserts one exact existing-track retag source at a position in a mixed review.</summary>
public sealed record NativeImportOrderedTrack(int Ordinal, NativeImportRetagTarget Track);

/// <summary>Captures the local user's exact decision on an observed source.</summary>
public sealed record NativeImportDecision(Guid SourceId, NativeGuidedImportMode Mode, ImportChoiceKind Choice,
    NativeImportCandidateKey? Candidate = null, NativeImportCollisionChoice Collision = NativeImportCollisionChoice.None);

/// <summary>Uses an explicitly reported one-time alternative on the selected source.</summary>
public sealed record NativeImportProviderRecovery(Guid SourceId, MetadataRecoveryAction Choice);

/// <summary>Identifies the issued approval for the exact current immutable revision.</summary>
public sealed record NativeImportApproval(Guid ReviewId, long ExpectedRevision, Guid ApprovalId, string IntentSha256);

/// <summary>Distinguishes reviewed native effects and unaffected sources in the final ordered receipt.</summary>
public enum NativeImportDisposition { Imported, Retagged, Duplicate, Skipped, Failed, Pending, Replaced }

/// <summary>Provides one source review with exact offered metadata and target observations.</summary>
public sealed record NativeImportSourceReview(NativeImportSelectedSource Source, NativeImportDecision Decision,
    MetadataLookupResult? Lookup, NativeImportGroupPlan? Plan, string? Diagnostic,
    ImmutableArray<NativeImportMemberSource> Members, bool CanReplace = false);

/// <summary>Exposes the versioned current proposal and approval if all remaining decisions are complete.</summary>
public sealed record NativeImportReview(Guid Id, long Revision, ImmutableArray<NativeImportSourceReview> Sources,
    NativeImportApproval? Approval);

/// <summary>Records one media effect independently checked against its authorized member.</summary>
public sealed record NativeImportPublishedFile(Guid MemberId, string RelativePath, string Sha256, long Size);

/// <summary>Returns a source result with independently observed native records and file effects.</summary>
public sealed record NativeImportSourceResult(NativeImportSelectedSource Source, NativeImportDisposition Disposition,
    NativeEntityRecord? Album, ImmutableArray<NativeEntityRecord> Items, ImmutableArray<NativeImportPublishedFile> Files,
    string? Diagnostic = null)
{
    /// <summary>Identifies an approved explicit duplicate skip while the original incumbent remains the owning stock result.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ExplicitDuplicateSkip { get; init; }
}

/// <summary>Retains the original operation and ordered source results for exact repeated reads.</summary>
public sealed record NativeImportReceipt(Guid OperationId, NativeImportApproval Approval,
    ImmutableArray<NativeImportSourceResult> Sources, LibraryBatchStageReceipt? BatchStage = null);

/// <summary>Reads current and previously completed source outcomes together.</summary>
public sealed record NativeImportSnapshot(NativeImportReview Review, NativeImportReceipt? Receipt);

/// <summary>Identifies the selected origin and exact bound native catalog used by a review and apply.</summary>
public sealed record NativeImportOwner(NativeLibraryBinding Binding, Guid IntakeOwnerId, Guid OriginInstanceId, Guid? AgreementId);

/// <summary>Retains one verified member's relative identity and path in its trusted source.</summary>
public sealed record NativeImportMemberSource(Guid MemberId, int Ordinal, string Name, string MediaSha256, long MediaSize);

/// <summary>Pins the exact selected file, archive, producer, or native item to its inspected source members.</summary>
public sealed record NativeImportSourceIntent(NativeImportSelectedSource Source, string OwnerPath, string? ArchiveSha256,
    ImmutableArray<NativeImportMemberSource> Members, NativeImportDecision Decision, NativeImportGroupPlan? Plan,
    NativeImportRetagTarget? RetagTarget = null, string? Diagnostic = null, MetadataLookupResult? Lookup = null, MetadataReleaseDetail? Release = null, NativeImportCollisionOffer? CollisionOffer = null);

/// <summary>Retains the exact collision evidence shown before the user selects a disposition.</summary>
public sealed record NativeImportCollisionOffer(NativeImportDuplicate Incumbent,
    ImmutableArray<NativeImportCollisionTarget> Targets)
{
    /// <summary>Indicates that each selected member has one exact owned incumbent eligible for replacement.</summary>
    public bool CanReplace => !Targets.IsEmpty && Targets.All(target => target is { Existing: not null, Audio: not null,
        StableTrackId: not null, ExpectedTrackRevision: > 0 });
}

/// <summary>Retains verified native producer state for the exact subset in the new native import review.</summary>
public sealed record NativeImportProducerIntent(Guid JobId, long JobRevision, ImmutableArray<PublishedMediaMember> Members);

/// <summary>Contains the immutable request for immediate or batch-native application under one selected owner.</summary>
public sealed record NativeApprovedImportIntent(NativeImportOwner Owner, NativeImportApproval Approval,
    ImmutableArray<NativeImportSourceIntent> Sources, NativeImportProducerIntent? Producer = null);

/// <summary>Executes the already approved native import for the deferred owning batch.</summary>
public interface INativeImportBatchRunner
{
    /// <summary>Checks the exact staged operation and independently reads any incomplete current effects.</summary>
    Task<Outcome<bool>> ValidateAsync(NativeApprovedImportIntent intent, CommandContext context, CancellationToken token);

    /// <summary>Runs or recovers the exact admitted import operation.</summary>
    Task<Outcome<NativeImportReceipt>> ApplyAsync(NativeApprovedImportIntent intent, CommandContext context,
        CancellationToken cancellationToken);
}
