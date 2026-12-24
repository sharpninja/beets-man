using Xunit;

namespace BeetsMan.Testing;

/// <summary>Checks the ordered, authenticated local recovery of one prepared Registered Host operation.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation and TEST-LIBRARYREPLICA-001#ac-mock-then-bind.</remarks>
internal static class RegisteredHostNativeRecoveryAssertions
{
    internal sealed record Scope(Guid Library, Guid Agreement, Guid Author, Guid Operation, Guid Catalog, Guid Snapshot, long Position);

    internal sealed record Expected(Scope Owner, string OriginalFingerprint, string HostApprovalDigest, long OriginalFeedHead,
        bool AlreadyApplied);

    internal sealed record WorkerCall(string Operation, Guid Library, Guid Agreement, Guid Author, Guid OperationId, string ApprovalDigest);

    internal sealed record Observation(
        int DecodeCalls, Scope? ClaimedSource, string? ReadSourceFingerprint, WorkerCall[] WorkerCalls, int NativeEffects,
        long FeedHead, int PublishedReceipts, Scope? ReceiptScope, bool AuthorizationClaimCreated, int RequestsToAuthor);

    internal sealed record PhysicalOwner(string ConfigurationPath, string CatalogPath, string MusicRoot);

    internal sealed record PhysicalRecovery(PhysicalOwner? PinnedOwner, string ApprovalDigest, bool IsPrepared,
        PhysicalOwner[] WorkerOwners, int NativeEffects, long FeedHead, int PublishedReceipts);

    /// <summary>Rejects all native calls and preserves exact proof while its physical owner is unavailable.</summary>
    /// <remarks>2026-12-06: FR-LIBRARYREPLICA-001#ac-durable-reconciliation holds an older unpinned approval and a changed owner.</remarks>
    internal static void HoldsOriginalPhysicalOwner(PhysicalRecovery actual, PhysicalOwner? owner, string approvalDigest, long feedHead)
    {
        Assert.True(actual.IsPrepared && actual.PinnedOwner == owner && actual.ApprovalDigest == approvalDigest,
            "A blocked recovery must retain the original owner and approved preparation.");
        Assert.True(actual.WorkerOwners.Length == 0 && actual.NativeEffects == 0,
            "A blocked recovery must make no worker calls against a different or unproven owner.");
        Assert.True(actual.FeedHead == feedHead && actual.PublishedReceipts == 0,
            "A blocked recovery must leave feed and receipts unchanged.");
    }

    /// <summary>Verifies that only the restored original owner receives the single effect and publication.</summary>
    /// <remarks>2026-12-06: TEST-LIBRARYREPLICA-001#ac-mock-then-bind observes the actual worker path in the same order as recovery.</remarks>
    internal static void ReplaysOnRestoredPhysicalOwner(PhysicalRecovery actual, PhysicalOwner owner, string approvalDigest, long feedHead)
    {
        Assert.True(!actual.IsPrepared && actual.PinnedOwner == owner && actual.ApprovalDigest == approvalDigest,
            "Successful recovery must preserve the exact original approval and physical owner.");
        Assert.True(actual.WorkerOwners.SequenceEqual(new[] { owner, owner }) && actual.NativeEffects == 1,
            "Only the restored owner may be read and receive one physical effect.");
        Assert.True(actual.FeedHead == feedHead + 1 && actual.PublishedReceipts == 1,
            "The restored owner must publish one verified receipt.");
    }

    /// <summary>Requires the restored exact source and its verified local effect before one durable publication.</summary>
    /// <remarks>2026-12-05: A lost response can resume from actual stock readback without another native mutation.</remarks>
    internal static void ReplaysPreparedWithoutNewSource(Observation actual, Expected expected)
    {
        Assert.True(actual.RequestsToAuthor == 0, "The Host must reopen the prepared submission without sender resend.");
        Assert.True(!actual.AuthorizationClaimCreated, "Recovery cannot create a new baseline claim.");
        Assert.True(actual.ClaimedSource == expected.Owner && actual.ReadSourceFingerprint == expected.OriginalFingerprint,
            "Recovery must read the exact full authenticated source envelope.");
        var scope = expected.Owner;
        var read = new WorkerCall("ReadOutcome", scope.Library, scope.Agreement, scope.Author, scope.Operation, expected.HostApprovalDigest);
        var expectedCalls = expected.AlreadyApplied ? new[] { read } : new[] { read, read with { Operation = "Apply" } };
        Assert.True(expectedCalls.SequenceEqual(actual.WorkerCalls), "The exact prior owning effect must be read before any new native write.");
        Assert.True(actual.NativeEffects == (expected.AlreadyApplied ? 0 : 1), "An independently verified existing effect cannot be repeated.");
        Assert.True(actual.FeedHead == expected.OriginalFeedHead + 1 && actual.PublishedReceipts == 1 && actual.ReceiptScope == scope,
            "Only the exact verified owning transaction can advance the feed and publish one receipt.");
    }

    /// <summary>Rejects missing, malformed, foreign and no-longer-authorized durable source evidence without effects.</summary>
    /// <remarks>2026-12-05: The current Host claim is a precondition, including when prior approval proof exists.</remarks>
    internal static void ProtectsHeldPreparation(Observation actual, long originalFeedHead, bool decodeForbidden)
    {
        Assert.True(actual.RequestsToAuthor == 0, "Recovery must never ask the sender for a replacement approval.");
        Assert.True(!actual.AuthorizationClaimCreated, "Recovery cannot create a new baseline claim.");
        Assert.True(!decodeForbidden || actual.DecodeCalls == 0, "Reject unsupported or missing versions before decoding.");
        Assert.True(actual.WorkerCalls.Length == 0 && actual.NativeEffects == 0, "Unverified source or stale authority must not touch the native owner.");
        Assert.True(actual.FeedHead == originalFeedHead && actual.PublishedReceipts == 0 && actual.ReceiptScope is null,
            "A held or foreign preparation must leave publication and acknowledgment unchanged.");
    }
}
