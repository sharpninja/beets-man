using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.RegisteredHostRevocationFenceAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Proves the independent observations for both orders at the Registered Host effect boundary.</summary>
/// <remarks>2026-12-06: FR-LIBRARYREPLICA-001#ac-mutual-enrollment covers revocation concurrent with a prepared edit.</remarks>
public sealed class RegisteredHostRevocationFenceMockTests
{
    private static readonly Guid Operation = new("1c064ed5-d920-436a-9175-ee5ff71f6c52");
    private const string Original = "Before";
    private const string Approved = "After reviewed mutation";
    private const string FileDigest = "independently pinned digest";

    /// <summary>Checks both permitted orders and independently rejects invalid persisted results.</summary>
    /// <param name="revokeFirst">Whether revocation owns the boundary before the native operation.</param>
    /// <param name="defect">The independently altered observation.</param>
    /// <param name="rejection">The exact assertion expected to reject the altered observation.</param>
    [Theory]
    [InlineData(true, "none", null)]
    [InlineData(false, "none", null)]
    [InlineData(true, "write after revoke", "the exact physical effect was applied only when authorized")]
    [InlineData(false, "revokes through lease", "revocation respected the native authority boundary")]
    [InlineData(false, "drops receipt", "the verified owning receipt was settled exactly once")]
    [InlineData(false, "duplicates effect", "the exact physical effect was applied only when authorized")]
    [InlineData(true, "advances feed", "the feed checkpoint preserved the verified order")]
    [InlineData(true, "wrong title", "the owning catalog has the authorized title")]
    [InlineData(false, "changes bytes", "the native edit preserved the owned audio bytes")]
    public void RegisteredRevokeAndNativeEffectHaveOneDurableOrder(bool revokeFirst, string defect, string? rejection)
    {
        var observed = revokeFirst ? new Outcome(true, true, false, [], [], 43, Original, FileDigest) :
            new Outcome(false, true, true, [Operation], [Operation], 44, Approved, FileDigest);
        observed = defect switch
        {
            "write after revoke" => observed with { NativeEffects = [Operation] },
            "revokes through lease" => observed with { RevocationCommittedWhilePaused = true },
            "drops receipt" => observed with { VerifiedReceipts = [] },
            "duplicates effect" => observed with { NativeEffects = [Operation, Operation] },
            "advances feed" => observed with { PublishedThrough = 44 },
            "wrong title" => observed with { Title = Approved },
            "changes bytes" => observed with { FileDigest = "different digest" },
            _ => observed
        };

        if (rejection is null)
        {
            Verify(observed, revokeFirst, Operation, 43, Original, Approved, FileDigest);
            return;
        }

        var error = Assert.ThrowsAny<XunitException>(() => Verify(observed, revokeFirst, Operation, 43, Original, Approved, FileDigest));
        Assert.Contains(rejection, error.Message, StringComparison.Ordinal);
    }

    /// <summary>Rejects incorrect observations of an authenticated replay after revocation.</summary>
    /// <remarks>2026-12-12: FR-LIBRARYREPLICA-001#ac-mutual-enrollment tests the exact retained pending operation at the reopened receiving Desktop.</remarks>
    [Theory]
    [InlineData("none", null)]
    [InlineData("missing retry", "both authenticated attempts carried the exact approved edit")]
    [InlineData("foreign scope", "both authenticated attempts carried the exact approved edit")]
    [InlineData("changed payload", "both authenticated attempts carried the exact approved edit")]
    [InlineData("wrong denial", "the Host forbade the raced submission and the reopened retry")]
    [InlineData("missing pending", "the reopened outbox retained the exact pending edit")]
    [InlineData("different pending", "the reopened outbox retained the exact pending edit")]
    [InlineData("acknowledged", "the reopened outbox retained no Host acknowledgment")]
    [InlineData("advanced cursor", "the reopened Desktop cursor did not advance")]
    [InlineData("unapproved title", "the reopened native owner retained the approved local title")]
    [InlineData("changed catalog", "the reopened native owner and private files retained their exact bytes")]
    [InlineData("changed private", "the reopened native owner and private files retained their exact bytes")]
    public void RegisteredRevocationRetainsTheExactReopenedDesktopEffect(string defect, string? rejection)
    {
        var expected = new RevokedEdit(new("7fb2718b-7779-4003-940f-ba0379d70fdb"), new("9d22fc6a-b805-4979-93d5-0b524d8671a7"),
            new("bf2c6078-9a26-4e46-bf96-2b82e20adeef"), new("7185b203-353b-4011-a6d7-69672c140235"), Operation,
            new("5cc04f28-a265-49cf-84c3-785f02aab087"), new("edbc64c3-17ce-47f8-82c7-a1620c701622"), 1, new('A', 64), new('D', 64));
        var original = new RecipientFiles("config before", "catalog before", "audio before", "private before");
        var forbidden = new SubmissionAttempt(expected, 403);
        var actual = new ReopenedRecipient([forbidden, forbidden], expected, null, 43, Approved, original);
        actual = defect switch
        {
            "missing retry" => actual with { Attempts = [forbidden] },
            "foreign scope" => actual with { Attempts = [forbidden, forbidden with { Edit = expected with { Snapshot = Guid.Empty } }] },
            "changed payload" => actual with { Attempts = [forbidden, forbidden with { Edit = expected with { PayloadDigest = new('E', 64) } }] },
            "wrong denial" => actual with { Attempts = [forbidden, forbidden with { Status = 401 }] },
            "missing pending" => actual with { Pending = null },
            "different pending" => actual with { Pending = expected with { ApprovalDigest = new('B', 64) } },
            "acknowledged" => actual with { AcceptedRevision = 42 },
            "advanced cursor" => actual with { Cursor = 44 },
            "unapproved title" => actual with { Title = Original },
            "changed catalog" => actual with { Files = original with { Catalog = "different catalog" } },
            "changed private" => actual with { Files = original with { PrivateFile = "different private file" } },
            _ => actual
        };

        if (rejection is null)
        {
            VerifyReopenedRecipient(actual, expected, 43, Approved, original);
            return;
        }

        var error = Assert.ThrowsAny<XunitException>(() => VerifyReopenedRecipient(actual, expected, 43, Approved, original));
        Assert.Contains(rejection, error.Message, StringComparison.Ordinal);
    }
}
