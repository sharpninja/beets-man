using System.Text.Json;
using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.ReviewedDiscRipRecoveryAssertions;

namespace BeetsMan.Desktop.Tests;

public sealed partial class ReviewedDiscRipRecoveryMockTests
{
    /// <summary>Checks both callers before rename and after rename with either private-copy state.</summary>
    /// <remarks>2026-12-13: TEST-MEDIAWORKFLOW-001#ac-mock-then-bind uses independent file and journal readback for active and idle cancellation.</remarks>
    /// <remarks>2026-12-16: TEST-MEDIAWORKFLOW-001#ac-mock-then-bind keeps named and unnamed pause evidence separate from terminal cleanup.</remarks>
    [Theory]
    [InlineData(true, nameof(CancelBoundary.BeforeRename), true)]
    [InlineData(true, nameof(CancelBoundary.BeforeRename), false)]
    [InlineData(true, nameof(CancelBoundary.RenamedPrivateRetained), false)]
    [InlineData(true, nameof(CancelBoundary.RenamedPrivateRemoved), false)]
    [InlineData(false, nameof(CancelBoundary.BeforeRename), false)]
    [InlineData(false, nameof(CancelBoundary.RenamedPrivateRetained), false)]
    [InlineData(false, nameof(CancelBoundary.RenamedPrivateRemoved), false)]
    public void OpticalCancellationSettlesOnlyTheCommittedEffect(bool active, string checkpoint, bool namedReservationAtPause)
    {
        var boundary = Enum.Parse<CancelBoundary>(checkpoint);
        using var fixture = new MockOpticalSettlement();
        var observed = fixture.Cancel(active, boundary, namedReservationAtPause, "");
        VerifyOpticalSettlement(observed, active, boundary, fixture.Approved, fixture.Other, namedReservationAtPause);
    }

    /// <summary>Rejects well-typed terminal outcomes that violate one independently witnessed cancellation boundary.</summary>
    [Theory]
    [InlineData(true, nameof(CancelBoundary.RenamedPrivateRetained), "private-file-short-circuit", OpticalReceiptGuard)]
    [InlineData(false, nameof(CancelBoundary.RenamedPrivateRemoved), "dropped-owned-ack", OpticalReceiptGuard)]
    [InlineData(true, nameof(CancelBoundary.BeforeRename), "premature-acknowledgment", OpticalReceiptGuard)]
    [InlineData(false, nameof(CancelBoundary.BeforeRename), "premature-acknowledgment", OpticalReceiptGuard)]
    [InlineData(true, nameof(CancelBoundary.RenamedPrivateRetained), "replacement-same-bytes", OpticalIdentityGuard)]
    [InlineData(false, nameof(CancelBoundary.RenamedPrivateRemoved), "tamper-output", OpticalDigestGuard)]
    [InlineData(true, nameof(CancelBoundary.RenamedPrivateRemoved), "two-checkpoints", OpticalTerminalWriteGuard)]
    [InlineData(true, nameof(CancelBoundary.RenamedPrivateRetained), "stale-cancel", StaleOpticalCancelGuard)]
    [InlineData(false, nameof(CancelBoundary.RenamedPrivateRetained), "drops-other-track", OpticalRetainedSubsetGuard)]
    [InlineData(true, nameof(CancelBoundary.BeforeRename), "missing-reservation-at-pause", OpticalReservationAtPauseGuard)]
    [InlineData(true, nameof(CancelBoundary.BeforeRename), "abandoned-reservation-after-cancel", OpticalReservationCleanupGuard)]
    public void OpticalCancellationRejectsWrongTerminalEffect(bool active, string checkpoint, string fault, string guard)
    {
        var boundary = Enum.Parse<CancelBoundary>(checkpoint);
        using var fixture = new MockOpticalSettlement();
        var namedReservationAtPause = active && boundary == CancelBoundary.BeforeRename;
        var observed = fixture.Cancel(active, boundary, namedReservationAtPause, fault);
        var rejection = Assert.ThrowsAny<XunitException>(() =>
            VerifyOpticalSettlement(observed, active, boundary, fixture.Approved, fixture.Other, namedReservationAtPause));
        Assert.Contains(guard, rejection.Message, StringComparison.Ordinal);
    }

    private sealed record MockTerminalOpticalJob(long Revision, string Phase, bool Pending, OpticalFileReceipt[] Published);

    /// <summary>Uses an independent persisted job, filesystem effects and fixture-owned birth identity observation.</summary>
    private sealed class MockOpticalSettlement : IDisposable
    {
        private const string FirstFile = "track-one.flac";
        private const string OtherFile = "track-two.flac";
        private const string FirstStage = "private/track-one.flac";
        private const string OtherStage = "private/track-two.flac";
        private const string ReservedPath = "destination/.approved.part";
        private const string FinalPath = "destination/track-one.flac";
        private readonly string root = Directory.CreateTempSubdirectory("beets-optical-active-mock-").FullName;
        private readonly CancellationTokenSource activeCancellation = new();
        private int writes;
        private int renames;
        private string? finalIdentity;

        internal MockOpticalSettlement()
        {
            Directory.CreateDirectory(At("private"));
            Directory.CreateDirectory(At("destination"));
            Directory.CreateDirectory(At("native"));
            File.WriteAllBytes(At(FirstStage), [7, 16, 29, 39]);
            File.WriteAllBytes(At(OtherStage), [11, 21, 34, 55]);
            File.Copy(At(FirstStage), At(ReservedPath));
            Approved = new(new(FirstFile, Digest([7, 16, 29, 39])), "fixture-owned-first");
            Other = new(OtherFile, Digest([11, 21, 34, 55]));
            Save(new(4, "running", true, []));
        }

        internal OpticalDestination Approved { get; }
        internal OpticalFileReceipt Other { get; }

        internal OpticalSettlement Cancel(bool active, CancelBoundary boundary, bool namedReservationAtPause, string fault)
        {
            if (boundary != CancelBoundary.BeforeRename)
            {
                File.Move(At(ReservedPath), At(FinalPath), overwrite: false);
                finalIdentity = "fixture-owned-first";
                renames++;
            }
            if (boundary == CancelBoundary.RenamedPrivateRemoved)
                File.Delete(At(FirstStage));
            if (boundary == CancelBoundary.BeforeRename && (!namedReservationAtPause || fault == "missing-reservation-at-pause"))
                File.Delete(At(ReservedPath));
            var privateBefore = File.Exists(At(FirstStage));
            var transferBefore = File.Exists(At(ReservedPath));
            var before = Read();
            var beforeWrites = writes;
            var stale = !RequestCancel(before.Revision - 1, active, fault) && !activeCancellation.IsCancellationRequested;
            Assert.True(RequestCancel(before.Revision, active, fault));

            if (active)
            {
                try { activeCancellation.Token.ThrowIfCancellationRequested(); }
                catch (OperationCanceledException) { PersistStop(fault); }
            }
            else
                PersistStop(fault);

            var terminal = Read();
            Assert.True(RequestCancel(terminal.Revision, active: false, fault));
            return new(activeCancellation.IsCancellationRequested, stale, terminal.Phase, before.Revision, terminal.Revision,
                Read().Revision, writes - beforeWrites, privateBefore, transferBefore, File.Exists(At(FirstStage)),
                terminal.Pending, renames, terminal.Published,
                File.Exists(At(FinalPath)) ? [new(ReadFile(FinalPath), finalIdentity!)] : [],
                Directory.GetFiles(At("destination")).Select(Path.GetFileName).Select(name => name!).ToArray(),
                Directory.GetFiles(At("private")).Where(path => Path.GetFileName(path) == OtherFile)
                    .Select(path => ReadFile(OtherStage)).ToArray(),
                Directory.GetFiles(At("native")));
        }

        private bool RequestCancel(long revision, bool active, string fault)
        {
            var current = Read();
            if (current.Revision != revision && fault != "stale-cancel")
                return false;
            if (active && current.Phase == "running")
                activeCancellation.Cancel();
            return true;
        }

        private void PersistStop(string fault)
        {
            var original = Read();
            var committed = !File.Exists(At(ReservedPath)) && File.Exists(At(FinalPath));
            var stillPrivate = File.Exists(At(FirstStage));
            if (committed)
                File.Delete(At(FirstStage));
            else if (fault != "abandoned-reservation-after-cancel")
                File.Delete(At(ReservedPath));
            if (fault == "replacement-same-bytes")
            {
                File.Move(At(FinalPath), At("original.flac"), overwrite: false);
                File.Copy(At("original.flac"), At(FinalPath));
                finalIdentity = "fixture-foreign-same-bytes";
            }
            if (fault == "tamper-output")
                File.WriteAllBytes(At(FinalPath), [1, 99]);
            if (fault == "drops-other-track")
                File.Delete(At(OtherStage));
            var acknowledge = committed && fault != "dropped-owned-ack" && (fault != "private-file-short-circuit" || !stillPrivate);
            var published = acknowledge || fault == "premature-acknowledgment"
                ? new[] { Approved.File } : [];
            if (fault == "two-checkpoints")
            {
                original = original with { Revision = original.Revision + 1, Published = published };
                Save(original);
            }
            Save(new(original.Revision + 1, "cancelled", !committed, published));
        }

        private OpticalFileReceipt ReadFile(string path) => new(Path.GetFileName(path), Digest(File.ReadAllBytes(At(path))));
        private string At(string relative) => Path.Combine(root, relative);

        private MockTerminalOpticalJob Read() => JsonSerializer.Deserialize<MockTerminalOpticalJob>(File.ReadAllBytes(At("job.json")))!;

        private void Save(MockTerminalOpticalJob value)
        {
            File.WriteAllBytes(At("job.json"), JsonSerializer.SerializeToUtf8Bytes(value));
            writes++;
        }

        public void Dispose()
        {
            activeCancellation.Dispose();
            Directory.Delete(root, recursive: true);
        }
    }
}
