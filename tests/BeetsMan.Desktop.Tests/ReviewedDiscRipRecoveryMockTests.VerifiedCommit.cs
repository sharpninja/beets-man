using System.Text.Json;
using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.ReviewedDiscRipRecoveryAssertions;

namespace BeetsMan.Desktop.Tests;

public sealed partial class ReviewedDiscRipRecoveryMockTests
{
    /// <summary>Proves the exact held object's first visible file effect and retains a pre-existing final unchanged.</summary>
    /// <remarks>2026-12-13: TEST-MEDIAWORKFLOW-001#ac-mock-then-bind independently checks the protected file and destination commit.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OpticalCommitUsesVerifiedObjectAndNeverReplacesDestination(bool hasIncumbent)
    {
        using var fixture = new OpticalOwnershipFixture();
        var observed = fixture.Commit(hasIncumbent, "");
        VerifyOpticalCommit(observed, fixture.Expected, hasIncumbent ? fixture.Foreign : null, publishes: !hasIncumbent);
    }

    /// <summary>Rejects a path-based commit, wrong visible bytes, and an overwritten incumbent.</summary>
    [Theory]
    [InlineData(false, "closed-object", OpticalProtectedCommitGuard)]
    [InlineData(false, "substituted-object", OpticalCommitBytesGuard)]
    [InlineData(true, "replaces-final", OpticalNoReplaceGuard)]
    public void OpticalCommitRejectsWrongFirstVisibleEffect(bool hasIncumbent, string fault, string expectedGuard)
    {
        using var fixture = new OpticalOwnershipFixture();
        var observed = fixture.Commit(hasIncumbent, fault);
        var rejection = Assert.ThrowsAny<XunitException>(() =>
            VerifyOpticalCommit(observed, fixture.Expected, hasIncumbent ? fixture.Foreign : null, publishes: !hasIncumbent));
        Assert.Contains(expectedGuard, rejection.Message, StringComparison.Ordinal);
    }

    /// <summary>Recovers a committed output while preserving separately owned data and tolerating optional cleanup failure.</summary>
    [Theory]
    [InlineData("resume", true, false)]
    [InlineData("active-cancel", true, false)]
    [InlineData("idle-cancel", true, false)]
    [InlineData("resume", false, true)]
    [InlineData("active-cancel", false, true)]
    [InlineData("idle-cancel", false, true)]
    [InlineData("resume", true, true)]
    [InlineData("active-cancel", true, true)]
    [InlineData("idle-cancel", true, true)]
    public void OpticalRecoveryKeepsOwnedFinalDespiteRetiredNameOrCleanup(string route, bool retiredReused, bool cleanupFault)
    {
        using var fixture = new OpticalOwnershipFixture();
        var actual = fixture.Recover(route, retiredReused, cleanupFault, "");
        VerifyOwnedOpticalRecovery(actual, fixture.Expected);
    }

    /// <summary>Rejects skipping verification, losing the receipt on cleanup fault, or touching another entry.</summary>
    [Theory]
    [InlineData("resume", true, false, "old-name-blocks-receipt", OpticalCommittedRecoveryGuard)]
    [InlineData("active-cancel", true, false, "old-name-blocks-receipt", OpticalCommittedRecoveryGuard)]
    [InlineData("idle-cancel", true, false, "old-name-blocks-receipt", OpticalCommittedRecoveryGuard)]
    [InlineData("resume", false, true, "cleanup-blocks-receipt", OpticalCleanupRecoveryGuard)]
    [InlineData("active-cancel", false, true, "cleanup-blocks-receipt", OpticalCleanupRecoveryGuard)]
    [InlineData("idle-cancel", false, true, "cleanup-blocks-receipt", OpticalCleanupRecoveryGuard)]
    [InlineData("resume", true, false, "removes-foreign", OpticalOldNamePreservedGuard)]
    public void OpticalRecoveryRejectsLostReceiptOrForeignCleanup(string route, bool retiredReused, bool cleanupFault,
        string fault, string expectedGuard)
    {
        using var fixture = new OpticalOwnershipFixture();
        var observed = fixture.Recover(route, retiredReused, cleanupFault, fault);
        var rejection = Assert.ThrowsAny<XunitException>(() => VerifyOwnedOpticalRecovery(observed, fixture.Expected));
        Assert.Contains(expectedGuard, rejection.Message, StringComparison.Ordinal);
    }

    private sealed record OwnershipJournal(bool Pending, string Route, OpticalFileReceipt[] Final);

    /// <summary>Uses test-owned files, an observed protected object, and a distinct persisted receipt for each trial.</summary>
    private sealed class OpticalOwnershipFixture : IDisposable
    {
        private const string Target = "output/track.flac";
        private const string Retired = "output/.retired.part";
        private const string Protected = "private/verified-copy.flac";
        private const string State = "private/receipt.json";
        private const string ApprovedBirth = "owned-object";
        private const string ForeignBirth = "other-object";
        private static readonly byte[] ByteFixture = [7, 100, 9, 130];
        private static readonly byte[] UnrelatedByteFixture = [8, 11, 12, 44];
        private readonly string root = Directory.CreateTempSubdirectory("beets-r3-optical-owned-mock-").FullName;

        internal OpticalOwnershipFixture()
        {
            Directory.CreateDirectory(At("private"));
            Directory.CreateDirectory(At("output"));
            File.WriteAllBytes(At(Protected), ByteFixture);
            Persist(new(true, "", []));
        }

        internal OpticalDestination Expected => new(new(Path.GetFileName(Target), Digest(ByteFixture)), ApprovedBirth);
        internal OpticalDestination Foreign => new(new(Path.GetFileName(Target), Digest(UnrelatedByteFixture)), ForeignBirth);

        internal OpticalCommit Commit(bool hasIncumbent, string fault)
        {
            if (hasIncumbent)
                File.WriteAllBytes(At(Target), UnrelatedByteFixture);
            using var verified = new FileStream(At(Protected), FileMode.Open, FileAccess.Read, FileShare.Read);
            var digest = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(verified));
            verified.Position = 0;
            var handle = verified.SafeFileHandle;
            if (fault == "closed-object")
                verified.Dispose();
            var held = !handle.IsClosed;
            var birth = hasIncumbent ? ForeignBirth : ApprovedBirth;
            var effects = new List<OpticalDestination>();
            if (held && (!hasIncumbent || fault == "replaces-final"))
            {
                using (var completed = new FileStream(At(Target), hasIncumbent ? FileMode.Truncate : FileMode.CreateNew))
                {
                    if (fault == "substituted-object")
                    {
                        completed.Write(UnrelatedByteFixture);
                        birth = ForeignBirth;
                    }
                    else
                    {
                        verified.CopyTo(completed);
                        birth = ApprovedBirth;
                    }
                }
                effects.Add(Observe(Target, birth));
            }
            return new(ApprovedBirth, digest, held, [.. effects], File.Exists(At(Target)) ? Observe(Target, birth) : null, effects.Count);
        }

        internal OpticalRecovery Recover(string route, bool retiredReused, bool cleanupFault, string fault)
        {
            Assert.Equal(Expected, Commit(hasIncumbent: false, "").ObservedFinal);
            if (retiredReused)
                File.WriteAllBytes(At(Retired), UnrelatedByteFixture);
            var priorOccupant = ObserveRetired();
            var final = Observe(Target, ApprovedBirth);
            var saved = Reopen();
            Assert.True(saved.Pending);
            var logged = false;
            try
            {
                if (cleanupFault)
                    throw new IOException("Fixture-owned scratch cleanup is temporarily unavailable.");
                if (fault == "removes-foreign")
                    File.Delete(At(Retired));
            }
            catch (IOException)
            {
                logged = fault != "cleanup-blocks-receipt";
            }

            if ((fault != "old-name-blocks-receipt" || priorOccupant is null) && (!cleanupFault || logged))
                Persist(new(false, route, [final.File]));
            var reopened = Reopen();
            return new(final, priorOccupant, ObserveRetired(), cleanupFault, 0, reopened.Route == route ? 1 : 0,
                reopened.Pending, reopened.Final, logged);
        }

        private OpticalDestination? ObserveRetired() => File.Exists(At(Retired)) ? Observe(Retired, ForeignBirth) : null;
        private OpticalDestination Observe(string relative, string identity) => new(
            new(Path.GetFileName(relative), Digest(File.ReadAllBytes(At(relative)))), identity);
        private OwnershipJournal Reopen() => JsonSerializer.Deserialize<OwnershipJournal>(File.ReadAllBytes(At(State)))!;
        private void Persist(OwnershipJournal receipt) => File.WriteAllBytes(At(State), JsonSerializer.SerializeToUtf8Bytes(receipt));
        private string At(string relative) => Path.Combine(root, relative);

        public void Dispose() => Directory.Delete(root, recursive: true);
    }
}
