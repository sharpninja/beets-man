using System.Text.Json;
using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.ReviewedDiscRipRecoveryAssertions;

namespace BeetsMan.Desktop.Tests;

public sealed partial class ReviewedDiscRipRecoveryMockTests
{
    /// <summary>Settles both kinds of Cancel and restart despite the exact typed native cleanup refusal.</summary>
    /// <remarks>2026-12-13: TEST-MEDIAWORKFLOW-001#ac-mock-then-bind independently reopens the receipt and import owner.</remarks>
    [Theory]
    [InlineData("active-cancel", "cancelled")]
    [InlineData("idle-cancel", "cancelled")]
    [InlineData("resume", "published")]
    public void OpticalCleanupIdentityRejectionPreservesTerminalAndDraftOutcome(string route, string terminal)
    {
        using var owner = new MockCleanupIdentityOwner();
        var observed = owner.Observe(route, "");
        VerifyOpticalCleanupIdentityRejection(observed, terminal, owner.Approved,
            route == "resume" ? owner.ApprovedDraft : null, owner.UnrelatedDigest);
    }

    /// <summary>Rejects a failed reply, incomplete published state, wrong draft, missing typed warning and unrelated edits.</summary>
    [Theory]
    [InlineData("active-cancel", "cancelled", "fails-command", OpticalIdentityCleanupReplyGuard)]
    [InlineData("resume", "published", "stops-before-published", OpticalIdentityCleanupStateGuard)]
    [InlineData("idle-cancel", "cancelled", "exposes-cancelled-draft", OpticalIdentityCleanupDraftGuard)]
    [InlineData("resume", "published", "loses-native-warning", OpticalIdentityCleanupWarningGuard)]
    [InlineData("idle-cancel", "cancelled", "changes-unrelated", OpticalIdentityCleanupPreservationGuard)]
    public void OpticalCleanupIdentityRejectionRejectsWrongOwnerEffects(string route, string terminal, string fault, string guard)
    {
        using var owner = new MockCleanupIdentityOwner();
        var observed = owner.Observe(route, fault);
        var rejection = Assert.ThrowsAny<XunitException>(() => VerifyOpticalCleanupIdentityRejection(observed, terminal,
            owner.Approved, route == "resume" ? owner.ApprovedDraft : null, owner.UnrelatedDigest));
        Assert.Contains(guard, rejection.Message, StringComparison.Ordinal);
    }

    /// <summary>Keeps the typed cleanup exception local to cleanup and preserves unrelated exception paths.</summary>
    [Theory]
    [InlineData("admission", typeof(InvalidDataException))]
    [InlineData("cancellation", typeof(OperationCanceledException))]
    [InlineData("programming", typeof(InvalidOperationException))]
    public void OpticalCleanupIdentityRejectionDoesNotSwallowOutsideScope(string fault, Type exceptionType)
    {
        using var owner = new MockCleanupIdentityOwner();
        var error = Record.Exception(() => owner.Observe("resume", fault));
        Assert.IsType(exceptionType, error);
    }

    private sealed record MockCleanupCheckpoint(string State, bool Pending, OpticalFileReceipt[] Files);

    /// <summary>Supplies independent filesystem and durable replay observations around a typed owner refusal.</summary>
    private sealed class MockCleanupIdentityOwner : IDisposable
    {
        private const string Stage = "private/captured.flac";
        private const string Alias = "observer/counted-name.flac";
        private const string Unrelated = "observer/unrelated.bin";
        private const string Final = "output/approved.flac";
        private const string Journal = "private/job.json";
        private static readonly byte[] Capture = [42, 1, 174, 9];
        private static readonly byte[] UnrelatedBytes = [96, 28, 13];
        private readonly string root = Directory.CreateTempSubdirectory("beets-optical-cleanup-identity-mock-").FullName;
        private readonly Guid library = Guid.Parse("20e53732-d5ae-4cb9-8473-bc32272415fd");
        private readonly Guid catalog = Guid.Parse("f920329d-1989-43d2-9688-ac22b5d248b4");

        internal MockCleanupIdentityOwner()
        {
            foreach (var entry in new[] { "private", "observer", "output" })
                Directory.CreateDirectory(At(entry));
            File.WriteAllBytes(At(Stage), Capture);
            File.WriteAllBytes(At(Alias), Capture);
            File.WriteAllBytes(At(Final), Capture);
            File.WriteAllBytes(At(Unrelated), UnrelatedBytes);
        }

        internal OpticalDestination Approved => new(new(Path.GetFileName(Final), Digest(Capture)), "owned-final");
        internal OpticalCleanupDraft ApprovedDraft => new(Approved.File, library, catalog);
        internal string UnrelatedDigest => Digest(UnrelatedBytes);

        internal OpticalCleanupIdentityObservation Observe(string route, string fault)
        {
            if (fault == "admission")
                throw new InvalidDataException("An admission identity fault must still surface.");

            var commandCompleted = true;
            var warned = false;
            var state = string.Equals(route, "resume", StringComparison.Ordinal) ? "running" : "cancelled";
            Save(new(state, false, [Approved.File]));
            try
            {
                CheckCleanupIdentity(fault);
            }
            catch (InvalidDataException error)
            {
                warned = fault != "loses-native-warning" && error.Message == "The test owner refused shared identity.";
                if (fault == "fails-command")
                    commandCompleted = false;
            }

            if (route == "resume" && fault != "stops-before-published")
                Save(new("published", false, [Approved.File]));
            if (fault == "changes-unrelated")
                File.WriteAllBytes(At(Unrelated), [0]);
            var reopened = JsonSerializer.Deserialize<MockCleanupCheckpoint>(File.ReadAllBytes(At(Journal)))!;
            var draft = reopened.State == "published" || fault == "exposes-cancelled-draft" ? ApprovedDraft : null;
            return new(commandCompleted, reopened.State, new(new(Path.GetFileName(Final), Digest(File.ReadAllBytes(At(Final)))),
                    "owned-final"), reopened.Files, reopened.Pending, 0, warned, draft,
                draft is null ? "media-import-unavailable" : null, Digest(File.ReadAllBytes(At(Stage))),
                Digest(File.ReadAllBytes(At(Alias))), Digest(File.ReadAllBytes(At(Unrelated))));
        }

        private static void CheckCleanupIdentity(string fault)
        {
            if (fault == "cancellation")
                throw new OperationCanceledException();
            if (fault == "programming")
                throw new InvalidOperationException("Unexpected fixture failure.");
            throw new InvalidDataException("The test owner refused shared identity.");
        }

        private void Save(MockCleanupCheckpoint state) => File.WriteAllBytes(At(Journal), JsonSerializer.SerializeToUtf8Bytes(state));
        private string At(string relative) => Path.Combine(root, relative);
        public void Dispose() => Directory.Delete(root, recursive: true);
    }
}
