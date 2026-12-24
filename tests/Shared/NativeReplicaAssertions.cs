using Xunit;

namespace BeetsMan.Testing;

/// <summary>Assertions shared by test-owned replica workflows and their eventual native bindings.</summary>
/// <remarks>2026-12-05: Share TEST-LIBRARYREPLICA-001#ac-mock-then-bind and TR-LIBRARYREPLICA-ARCH-001#ac-contract across providers.</remarks>
internal static class NativeReplicaAssertions
{
    internal sealed record Peer(string Id, string Name, string Address);
    internal sealed record Terms(string Library, string Source, string Recipient, int Revision, bool AllMedia);
    internal sealed record AgreementObservation(Peer[] Initial, Peer[] AfterChange, bool RegisteredHostAvailable,
        int ReadsBeforeConsent, Terms? Accepted, Terms? Reopened, string[] DeniedCases, int ReadsAfterRevoke,
        string[] OriginalFiles, string[] FilesAfterRevoke, string[] LinkSubscriptions, string[] HostEnrollment,
        bool LegacyRequiredUpgrade, bool AcceptedTransfer, int RetriedAfterRevoke);

    internal static void AgreementLifecycle(AgreementObservation actual, Peer[] initial, Peer[] changed, Terms terms,
        string[] requiredDenials, string[] originalFiles)
    {
        Assert.True(initial.SequenceEqual(actual.Initial), "Discovery must retain distinct identities even when names match.");
        Assert.True(changed.SequenceEqual(actual.AfterChange), "Discovery must retire missing peers and retain distinct identities when addresses change.");
        Assert.True(actual.RegisteredHostAvailable);
        Assert.Equal(["music-local-link"], actual.LinkSubscriptions);
        Assert.Equal(["registered-host-a"], actual.HostEnrollment);
        Assert.True(actual.ReadsBeforeConsent == 0, "Discovery or one signature cannot grant access.");
        Assert.True(actual.Accepted == terms && actual.Reopened == terms, "Both parties must approve and retain the exact full replica terms.");
        Assert.True(requiredDenials.SequenceEqual(actual.DeniedCases), "Narrow, edited, refused, expired, stale, replayed and mismatched terms must be denied.");
        Assert.True(actual.LegacyRequiredUpgrade && actual.AcceptedTransfer, "Persisted narrow consent must require fresh reciprocal approval before full transfer.");
        Assert.True(actual.ReadsAfterRevoke == 0 && actual.RetriedAfterRevoke == 0, "A revoked agreement must stop exchange and retries.");
        Assert.Equal(originalFiles, actual.OriginalFiles);
        Assert.True(originalFiles.SequenceEqual(actual.FilesAfterRevoke), "Revocation must preserve all retained replica and private bytes.");
    }

    internal sealed record NativeTrack(string StableId, int LocalItemId, string Path, string Digest, string Title, int? LocalAlbum = null);
    internal sealed record NativeReplicaAlbum(string StableId, int LocalAlbumId, string Title, string Artist, int Year);
    internal sealed record ReplicaPlaybackCall(string Device, string StableTrack, string MediaPath);
    internal sealed record DesktopReplica(string Device, string NativeRoot, string LocalCatalog, bool Writable,
        NativeTrack[] Tracks, NativeReplicaAlbum[] Albums, string[] PlayableAfterOfflineRestart);
    internal sealed record ReplicaObservation(string Route, DesktopReplica[] Copies, string[] PublishedEdits,
        string[] ReconciledTitles, string[] UnrelatedCatalog, int RemoteRequestsWhileOffline,
        int AppNativeCatalogRows, bool SourceEditAccepted, bool ReceiverEditAccepted, bool OfflineHostWriteAccepted,
        string[] ReceiverTitles, string? RemotePlaylist, string? RemoteFavorite, string? RemoteHistory,
        ReplicaPlaybackCall[] Playback, bool UnapprovedEditDenied);

    internal static void CompleteWritableCopies(ReplicaObservation actual, string route,
        DesktopReplica[] expectedCopies, string[] expectedEdits, string[] expectedTitles, string[] privateCatalog,
        ReplicaPlaybackCall[] expectedPlayback)
    {
        Assert.Equal(route, actual.Route);
        Assert.Equal(expectedCopies.Length, actual.Copies.Length);
        for (var index = 0; index < expectedCopies.Length; index++)
        {
            var expected = expectedCopies[index];
            var copy = actual.Copies[index];
            Assert.True(copy.Writable, "Every enrolled desktop must own a writable native catalog.");
            Assert.Equal((expected.Device, expected.NativeRoot, expected.LocalCatalog), (copy.Device, copy.NativeRoot, copy.LocalCatalog));
            Assert.True(expected.Tracks.SequenceEqual(copy.Tracks), "A complete replica must retain each native item and all agreed audio in its chosen root.");
            Assert.Equal(expected.Albums, copy.Albums);
            Assert.Equal(expected.PlayableAfterOfflineRestart, copy.PlayableAfterOfflineRestart);
        }
        Assert.True(actual.RemoteRequestsWhileOffline == 0 && !actual.OfflineHostWriteAccepted,
            "Offline local edits must not issue host-only requests.");
        Assert.True(actual.SourceEditAccepted && actual.ReceiverEditAccepted, "Both enrolled desktops must accept their local edits offline.");
        Assert.True(actual.UnapprovedEditDenied, "A local native write must require the exact reviewed edit.");
        Assert.Equal(expectedPlayback, actual.Playback);
        Assert.Equal(expectedEdits, actual.PublishedEdits);
        Assert.Equal(expectedTitles, actual.ReconciledTitles);
        Assert.Equal(expectedTitles, actual.ReceiverTitles);
        Assert.Equal("track-2,track-1,track-2", actual.RemotePlaylist);
        Assert.Equal("track-1", actual.RemoteFavorite);
        Assert.Equal("track-2", actual.RemoteHistory);
        Assert.Equal(privateCatalog, actual.UnrelatedCatalog);
        Assert.Equal(0, actual.AppNativeCatalogRows);
    }

    internal sealed record NativeMaterialization(string Catalog, string StableId, int LocalItem, int? LocalAlbum);
    internal sealed record PendingObservation(string Catalog, string StableItem, int LocalItem, int? LocalAlbum,
        string Before, string AfterCorruptBytes, string AfterVerifiedBytes, string VerifiedDigest, NativeMaterialization[] Writes,
        string? ItemTitle, string? AlbumTitle, int PlaceholderCount, int PlaybackBeforeVerification, int PlaybackAfterVerification);

    internal static void MetadataMayPrecedeAudio(PendingObservation actual, string catalog, string item, string digest,
        int expectedItem, int? expectedAlbum)
    {
        Assert.Equal((catalog, item), (actual.Catalog, actual.StableItem));
        Assert.True(actual.LocalItem == expectedItem && actual.LocalAlbum == expectedAlbum,
            "Native readback must supply the exact item and album identities before audio arrives.");
        Assert.Equal([new(catalog, item, expectedItem, expectedAlbum)], actual.Writes);
        Assert.Equal("Pending item", actual.ItemTitle);
        Assert.Equal(expectedAlbum is null ? null : "Pending album", actual.AlbumTitle);
        Assert.Equal(0, actual.PlaceholderCount);
        Assert.True(actual.Before == "pending" && actual.AfterCorruptBytes == "pending",
            "The item must remain unavailable until the corresponding audio bytes verify.");
        Assert.Equal("playable", actual.AfterVerifiedBytes);
        Assert.Equal(digest, actual.VerifiedDigest);
        Assert.Equal((0, 1), (actual.PlaybackBeforeVerification, actual.PlaybackAfterVerification));
    }

    internal sealed record BaselineNativeRow(string StableId, string Kind, string Title, string? Album, int Year);
    internal sealed record BaselineProjection(string Catalog, int? Checkpoint, string[] VisibleNativeItems, BaselineNativeRow[]? Metadata = null);
    internal sealed record BaselineObservation(BaselineProjection[] Observed, string[] PrivateBefore, string[] PrivateAfter,
        string[] ReusedFiles, string[] CompletedFiles, string[] BlockedCases, bool ConflictBytesPreserved, bool PartialUnchanged);

    /// <summary>Verifies consumer activation, byte and intent preservation, and the final checkpoint.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume and TEST-LIBRARYREPLICA-001#ac-mock-then-bind inspect each rejected collision and metadata while the verified baseline remains private.</remarks>
    internal static void BaselineResumesAtomically(BaselineObservation actual, string original, string enrolled,
        int startingCheckpoint, string[] nativeItems, string[] privateFiles, BaselineNativeRow[] expectedMetadata)
    {
        Assert.Equal(3, actual.Observed.Length);
        for (var index = 0; index < 2; index++)
        {
            Assert.Equal(original, actual.Observed[index].Catalog);
            Assert.True(actual.Observed[index].Checkpoint is null, "A starting checkpoint must remain private until the baseline is verified.");
            Assert.Empty(actual.Observed[index].VisibleNativeItems);
            Assert.True(actual.Observed[index].Metadata is null or { Length: 0 }, "Staged metadata must remain private until the checkpoint is active.");
        }
        var complete = actual.Observed[^1];
        Assert.True(complete.Catalog == enrolled && complete.Checkpoint == startingCheckpoint,
            "The verified native baseline and starting checkpoint must become visible together.");
        Assert.Equal(nativeItems, complete.VisibleNativeItems);
        Assert.Equal(expectedMetadata, complete.Metadata);
        Assert.Equal(privateFiles, actual.PrivateBefore);
        Assert.Equal(privateFiles, actual.PrivateAfter);
        Assert.True(actual.PartialUnchanged, "An overlapping transfer must preserve the original partial bytes and owner intent.");
        Assert.Equal(["verified-resident.flac"], actual.ReusedFiles);
        Assert.Equal(["resumed.flac"], actual.CompletedFiles);
        Assert.Equal(["tampered bytes", "unsafe path", "competing local file", "competing partial", "foreign transfer", "foreign transfer"], actual.BlockedCases);
        Assert.True(actual.ConflictBytesPreserved, "A competing local file must retain its original bytes pending review.");
    }

    internal sealed record Intent(int Version, string Library, string LocalCatalog, string Agreement, string Origin, string Operation,
        string TargetKind, string Entity, int Revision, int NativeItem, string Path, string Expected, string Accepted, string FileDigest);

    /// <summary>Records the exact approval and later native and file values found during replay.</summary>
    /// <remarks>2026-12-05: Preserve both sides for FR-LIBRARYREPLICA-001#ac-durable-reconciliation.</remarks>
    internal sealed record NativeConflictWitness(Intent Approved, string NativeValue, int Revision, string FileValue);
    internal sealed record NativeConflictObservation(NativeConflictWitness? Conflict, string Value, int Revision, string File, int Acknowledgments);

    /// <summary>Identifies a fully scoped, approved inbound catalog operation.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract resolves the journal by its exact operation identity.</remarks>
    internal sealed record ScopedRecoveryKey(Guid Library, Guid Agreement, Guid Origin, Guid Operation);
    internal sealed record ScopedRecoveryIntent(ScopedRecoveryKey Key, Guid Catalog, Guid Entity, string Kind, long NativeId,
        long ExpectedRevision, string Before, string Accepted, ScopedMediaIdentity Media, string BeforeMediaDigest, string AfterMediaDigest, string MediaContent);
    /// <summary>Exposes the approval envelope so a reader can check the version before decoding its payload.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract prevents unsupported approval formats from reaching the native and file owners.</remarks>
    internal sealed record ApprovedRecovery(Func<ScopedRecoveryIntent> Decode, string Digest, int? Version)
    {
        /// <summary>Decodes the stored intent only after the receiver checks the recorded schema version.</summary>
        /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract keeps an unsupported payload out of the current decoder.</remarks>
        internal ScopedRecoveryIntent Intent => Decode();
    }
    internal sealed record ScopedMediaIdentity(Guid FileId, string RelativePath, string Predicate);
    internal sealed record NativeRecoveryOwner(Guid Catalog, Guid Entity, string Kind, long NativeId, long Revision, string Value, int Effects,
        ScopedRecoveryKey? AppliedBy = null);
    /// <summary>Identifies the approved native owner and its required pre-write state.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract checks the durable revision and before-value at the mutation boundary.</remarks>
    internal sealed record NativeMutationPrecondition(Guid Catalog, Guid Entity, string Kind, long NativeId, long Revision, string Value);
    internal sealed record ScopedMediaReadback(ScopedMediaIdentity Identity, string Digest, int Length, ScopedRecoveryKey? AppliedBy);
    internal sealed record VerifiedRecovery(int Version, NativeRecoveryOwner Owner, ScopedMediaReadback Media);
    internal sealed record ReplicaRecoveryConflict(ScopedRecoveryIntent Approval, NativeRecoveryOwner Native, ScopedMediaReadback Media);
    internal sealed record RecoveryAcknowledgment(ScopedRecoveryKey Key, VerifiedRecovery Outcome, bool DurableAtDispatch);
    internal sealed record ScopedRecoveryObservation(string[] Results, NativeRecoveryOwner Owner, ScopedMediaReadback Media, int MediaEffects,
        VerifiedRecovery? Outcome, long? Checkpoint, RecoveryAcknowledgment[] Acknowledgments, int ResendRequests,
        ReplicaRecoveryConflict? Conflict, ScopedMediaReadback CompetingMedia, int CompetingMediaEffects);

    /// <summary>Verifies the exact reopened native and media effects, checkpoint and outside transport observation.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation and TEST-LIBRARYREPLICA-001#ac-mock-then-bind reuse the same checks for docked and restarted providers.</remarks>
    internal static void VerifiesScopedRecovery(ScopedRecoveryObservation actual, ScopedRecoveryIntent approved, NativeRecoveryOwner starting,
        string expected, int effectCount, ScopedMediaReadback expectedMedia, ScopedMediaReadback competingMedia, int competingEffects,
        ReplicaRecoveryConflict? expectedConflict)
    {
        Assert.True(actual.CompetingMedia == competingMedia && actual.CompetingMediaEffects == competingEffects,
            "Recovery must preserve the file at the unrelated path.");
        if (expected != "applied")
        {
            Assert.True(actual.Owner == starting && actual.MediaEffects == effectCount && actual.Media == expectedMedia,
                "An invalid approved operation must preserve the exact native owner and file before mutation.");
            Assert.True(actual.Outcome is null && actual.Checkpoint is null && actual.Acknowledgments.Length == 0,
                "An unverified operation must not create a checkpoint or acknowledgment.");
            Assert.True(actual.ResendRequests == 0, "A waiting conflict must preserve the intent without sender resend.");
            Assert.Equal(expectedConflict, actual.Conflict);
            Assert.Equal([expected], actual.Results);
            return;
        }
        var revised = starting with { Value = approved.Accepted, Revision = approved.ExpectedRevision + 1, Effects = 1, AppliedBy = approved.Key };
        var outcome = new VerifiedRecovery(1, revised, expectedMedia);
        Assert.Equal(["applied", "applied"], actual.Results);
        Assert.Equal(revised, actual.Owner);
        Assert.Equal(expectedMedia, actual.Media);
        Assert.Equal(effectCount, actual.MediaEffects);
        Assert.Equal(outcome, actual.Outcome);
        Assert.Equal(revised.Revision, actual.Checkpoint);
        Assert.Equal([new RecoveryAcknowledgment(approved.Key, outcome, true), new RecoveryAcknowledgment(approved.Key, outcome, true)],
            actual.Acknowledgments);
        Assert.True(actual.ResendRequests == 0, "Recovery must reopen the durable intent without sender resend.");
    }

    /// <summary>Verifies a post-interruption revision advance is durable and cannot overwrite the owner.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation and TEST-LIBRARYREPLICA-001#ac-mock-then-bind require exact revision and no premature acknowledgment.</remarks>
    internal static void PreservesPartialConflict(NativeConflictObservation actual, Intent expected)
    {
        Assert.True(actual.Conflict == new NativeConflictWitness(expected, expected.Expected, expected.Revision + 1, expected.Accepted) &&
            actual.Value == expected.Expected && actual.Revision == expected.Revision + 1 && actual.File == expected.Accepted &&
            actual.Acknowledgments == 0, "A newer native revision must preserve the partial file and native owner pending conflict approval.");
    }

    /// <summary>Exposes the independent owning transaction and transport effects of an app operation.</summary>
    /// <remarks>2026-12-05: Retain the same effect observations for TEST-LIBRARYREPLICA-001#ac-mock-then-bind.</remarks>
    internal sealed record ListenerReplayObservation(bool NoFailedAck, bool RolledBack, bool LostAck, bool ExactOwner,
        bool OneEffect, bool ExactAck);

    /// <summary>Verifies each operation's exact owner, rollback, replay and lack of sender dependency.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation and TR-RECORDS-ARCH-001#ac-litedb-repositories require a verified effect before acknowledgment.</remarks>
    internal static void ReplaysListenerOperations(IEnumerable<ListenerReplayObservation> operations, int senderRequests)
    {
        foreach (var actual in operations)
        {
            Assert.True(actual.NoFailedAck && actual.RolledBack,
                "A failed listener transaction must roll back the effect, receipt and checkpoint without acknowledgment.");
            Assert.True(actual.ExactOwner, "The effect must be present in the exact owning playlist or listening collection.");
            Assert.True(actual.LostAck && actual.OneEffect, "Replay must leave one durable listener effect and the same checkpoint.");
            Assert.True(actual.ExactAck, "A listener acknowledgment must identify the exact independently verified operation and owning value.");
        }
        Assert.True(senderRequests == 0, "Listener replay must finish without sender resend.");
    }
    internal sealed record Recovery(string Owner, Intent? Reopened, string[] ReadbackClasses, int NativeEffects,
        string[] AcknowledgedAfterReadback, string[] AppliedEntities, string[] ConflictHistory, bool AppStoreAtomic,
        bool DigestVerified, int SenderRequests, string ExternalAfterConflict, bool CompetingFileRetained, bool ExactAcknowledgment,
        bool PartialNativeResumed, bool PartialAudioResumed, bool ConflictVariantsReopened, bool NoAcknowledgmentOnFailedAppWrite);
    internal sealed record ReconciliationObservation(Recovery[] Recoveries);

    internal static void RestartsWithoutDuplicateEffects(ReconciliationObservation actual, Intent[] expectedIntents)
    {
        Assert.Equal(expectedIntents.Length, actual.Recoveries.Length);
        for (var index = 0; index < expectedIntents.Length; index++)
        {
            var recovery = actual.Recoveries[index];
            Assert.Equal(index == 0 ? "desktop" : "registered-host", recovery.Owner);
            Assert.True(expectedIntents[index] == recovery.Reopened, "Reopening must recover the complete immutable approved intent.");
            Assert.True(recovery.DigestVerified, "Recovery must verify the persisted digest before reading or applying native effects.");
            Assert.True(recovery.SenderRequests == 0, "A prepared intent must reopen without sender resend.");
            Assert.Equal(["unapplied", "already applied", "competing"], recovery.ReadbackClasses);
            Assert.True(recovery.NativeEffects == 1, "A lost acknowledgment cannot repeat an already applied native or file effect.");
            Assert.True(recovery.AppStoreAtomic, "Native and listener receipts must survive only with the owning transaction and checkpoint.");
            Assert.Equal(["native-readback", "app-owned-readback", "checkpoint", "acknowledged"], recovery.AcknowledgedAfterReadback);
            Assert.Equal(["catalog", "playlist", "favorite", "history"], recovery.AppliedEntities);
            Assert.Equal(["competing-review", "approved-resolution", "resolved-on-both"], recovery.ConflictHistory);
            Assert.Equal("External edit", recovery.ExternalAfterConflict);
            Assert.True(recovery.CompetingFileRetained, "A competing file must survive even when its native row still matches the old revision.");
            Assert.True(recovery.ExactAcknowledgment, "The owner must acknowledge the exact scoped operation after durable readback.");
            Assert.True(recovery.PartialNativeResumed && recovery.PartialAudioResumed,
                "Reopen both partial owning effects and apply only the missing write.");
            Assert.True(recovery.ConflictVariantsReopened, "Conflict review must reopen both persisted values and revisions.");
            Assert.True(recovery.NoAcknowledgmentOnFailedAppWrite, "A failed transaction must issue no acknowledgment.");
        }
    }

    internal sealed record ReviewedBatchEdit(string Field, string Before, string Proposed);
    internal sealed record BatchObservation(ReviewedBatchEdit[] Reviewed, string[] PublishedBeforeApproval,
        string[] Restored, string[] PublishedAfterApproval, bool SeparatePhysicalRemoval, bool ApprovedFileRemoved,
        bool PrivateFileRetained, string[] NativeAfterCommit, string[] NativeWhileDraft, string[] AppWhileDraft,
        string[] AppAfterRevert, string[] AppAfterCommit, ReviewedBatchEdit[] PendingAfterRevert,
        string[] PublicationsAfterEmptyCommit, bool EmptyCommitAccepted);

    internal static void KeepsBatchAndDeletionReviewable(BatchObservation actual)
    {
        Assert.True(actual.NativeWhileDraft.SequenceEqual(["original-title"]) &&
            actual.AppWhileDraft.SequenceEqual(["original-playlist"]), "Accepted owners must retain their values throughout batch review.");
        Assert.Equal([new("title", "original-title", "unapproved-title"),
            new("playlist", "original-playlist", "unapproved-playlist")], actual.Reviewed);
        Assert.True(actual.PublishedBeforeApproval.Length == 0, "Local batch changes must stay private until commit.");
        Assert.Equal(["original-title"], actual.Restored);
        Assert.Equal(["original-playlist"], actual.AppAfterRevert);
        Assert.True(actual.PendingAfterRevert.Length == 0 && actual.PublicationsAfterEmptyCommit.Length == 0 && !actual.EmptyCommitAccepted,
            "Revert must clear the working draft and leave no eligible publication.");
        Assert.Equal(["approved-title", "approved-playlist"], actual.PublishedAfterApproval);
        Assert.True(actual.SeparatePhysicalRemoval, "A library batch approval must not authorize physical deletion.");
        Assert.True(actual.ApprovedFileRemoved && actual.PrivateFileRetained, "Separate approval removes only the exact reviewed file.");
        Assert.Equal(["approved-title"], actual.NativeAfterCommit);
        Assert.Equal(["approved-playlist"], actual.AppAfterCommit);
    }

    internal sealed record SnapshotObservation(string[] SnapshotRows, bool ReadOnly, bool SnapshotUnchanged,
        bool SnapshotDisposed, string AppBefore, string AppAfter, string[] NativeAfterDisposal);

    internal static void RecoverySnapshotIsReadOnly(SnapshotObservation actual)
    {
        Assert.Equal(["remote-readonly"], actual.SnapshotRows);
        Assert.True(actual.ReadOnly, "Recovery snapshots must stay read-only.");
        Assert.True(actual.SnapshotUnchanged && actual.NativeAfterDisposal.SequenceEqual(["native-item"]),
            "The active native catalog must retain writable ownership.");
        Assert.True(actual.SnapshotDisposed, "The separate recovery snapshot must be disposable.");
        Assert.Equal(actual.AppBefore, actual.AppAfter);
    }
}
