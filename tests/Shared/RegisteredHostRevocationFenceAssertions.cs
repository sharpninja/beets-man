using Xunit;

namespace BeetsMan.Testing;

/// <summary>Verifies the ordering between Registered Host revocation and a physical native edit.</summary>
/// <remarks>2026-12-06: FR-LIBRARYREPLICA-001#ac-mutual-enrollment protects the native owner and verified feed.</remarks>
internal static class RegisteredHostRevocationFenceAssertions
{
    internal sealed record Outcome(bool RevocationCommittedWhilePaused, bool Revoked, bool Accepted, Guid[] NativeEffects,
        Guid[] VerifiedReceipts, long PublishedThrough, string Title, string FileDigest);

    internal sealed record RevokedEdit(Guid Library, Guid Agreement, Guid Origin, Guid Host, Guid Operation,
        Guid Catalog, Guid Snapshot, long Position, string ApprovalDigest, string PayloadDigest);

    internal sealed record SubmissionAttempt(RevokedEdit Edit, int Status);
    internal sealed record RecipientFiles(string Configuration, string Catalog, string Audio, string PrivateFile);
    internal sealed record ReopenedRecipient(SubmissionAttempt[] Attempts, RevokedEdit? Pending, long? AcceptedRevision,
        long Cursor, string Title, RecipientFiles Files);

    /// <summary>Verifies a consistent outcome across revocation, native apply and publication.</summary>
    /// <param name="actual">Independent observations of the owner, receipt and delivery feed.</param>
    /// <param name="revokeFirst">Whether revocation controls the boundary before the physical effect is admitted.</param>
    /// <param name="operation">The exact approved operation identity.</param>
    /// <param name="baseline">The prior published feed position.</param>
    /// <param name="oldTitle">The approved before value.</param>
    /// <param name="approvedTitle">The accepted value when the native effect owns the boundary first.</param>
    /// <param name="fileDigest">The independently pinned audio digest.</param>
    internal static void Verify(Outcome actual, bool revokeFirst, Guid operation, long baseline, string oldTitle, string approvedTitle,
        string fileDigest)
    {
        Guid[] expected = revokeFirst ? [] : [operation];
        Assert.True(actual.Revoked, "the exact agreement was durably revoked");
        Assert.True(actual.RevocationCommittedWhilePaused == revokeFirst, "revocation respected the native authority boundary");
        Assert.True(actual.Accepted == !revokeFirst, "result matched the effect admission");
        Assert.True(actual.NativeEffects.SequenceEqual(expected), "the exact physical effect was applied only when authorized");
        Assert.True(actual.VerifiedReceipts.SequenceEqual(expected), "the verified owning receipt was settled exactly once");
        Assert.True(actual.PublishedThrough == baseline + expected.Length, "the feed checkpoint preserved the verified order");
        Assert.True(actual.Title == (revokeFirst ? oldTitle : approvedTitle), "the owning catalog has the authorized title");
        Assert.True(actual.FileDigest == fileDigest, "the native edit preserved the owned audio bytes");
    }

    /// <summary>Verifies both denied wire submissions and the same local owning state after reopening.</summary>
    /// <remarks>2026-12-12: FR-LIBRARYREPLICA-001#ac-mutual-enrollment preserves the private accepted change when its Host agreement is revoked.</remarks>
    internal static void VerifyReopenedRecipient(ReopenedRecipient actual, RevokedEdit approved,
        long startingCursor, string localTitle, RecipientFiles original)
    {
        Assert.True(actual.Attempts.Length == 2 && actual.Attempts.All(attempt => attempt.Edit == approved),
            "both authenticated attempts carried the exact approved edit");
        Assert.True(actual.Attempts.All(attempt => attempt.Status == 403), "the Host forbade the raced submission and the reopened retry");
        Assert.True(actual.Pending == approved, "the reopened outbox retained the exact pending edit");
        Assert.True(actual.AcceptedRevision is null, "the reopened outbox retained no Host acknowledgment");
        Assert.True(actual.Cursor == startingCursor, "the reopened Desktop cursor did not advance");
        Assert.True(string.Equals(actual.Title, localTitle, StringComparison.Ordinal), "the reopened native owner retained the approved local title");
        Assert.True(actual.Files == original, "the reopened native owner and private files retained their exact bytes");
    }
}
