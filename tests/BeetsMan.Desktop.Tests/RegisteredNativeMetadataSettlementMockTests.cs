using Xunit;

namespace BeetsMan.Desktop.Tests;

/// <summary>Detached behavior cases for the two Registered native metadata conflict owners.</summary>
/// <remarks>2026-12-05: TEST-LIBRARYREPLICA-001#ac-mock-then-bind expects separately observed native owner state, issued receipts and progress.</remarks>
public sealed class RegisteredNativeMetadataSettlementMockTests
{
    public enum HeldAt { Host, Desktop }
    public enum Choice { KeepHost, KeepLocal }
    public enum Case { Edit, Removal }

    /// <summary>Settles the reviewed winning value once while preserving the correct independent position and physical audio.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation distinguishes author acknowledgments from already published Host positions.</remarks>
    [Theory]
    [InlineData(HeldAt.Host, Choice.KeepHost, Case.Edit, true, 0, 1, 5, 17, 16)]
    [InlineData(HeldAt.Host, Choice.KeepLocal, Case.Edit, true, 1, 0, 5, 18, 16)]
    [InlineData(HeldAt.Desktop, Choice.KeepHost, Case.Edit, true, 0, 1, 4, 17, 17)]
    [InlineData(HeldAt.Desktop, Choice.KeepLocal, Case.Edit, true, 1, 0, 4, 18, 17)]
    [InlineData(HeldAt.Host, Choice.KeepHost, Case.Removal, true, 0, 1, 5, 17, 16)]
    [InlineData(HeldAt.Host, Choice.KeepLocal, Case.Removal, false, 1, 0, 5, 18, 16)]
    [InlineData(HeldAt.Desktop, Choice.KeepHost, Case.Removal, false, 0, 1, 4, 17, 17)]
    [InlineData(HeldAt.Desktop, Choice.KeepLocal, Case.Removal, true, 1, 0, 4, 18, 17)]
    public void ApprovedMetadataDecisionConvergesWithoutFileEffects(HeldAt heldAt, Choice choice, Case operation,
        bool expectedPresent, int hostWrites, int desktopWrites, long expectedAuthor, long expectedGlobal, long expectedReceiver)
    {
        using var fixture = new ReplicaFixture(heldAt, operation);
        var approval = fixture.MakeApproval(choice);
        var service = fixture.Open();

        var result = service.Settle(approval);
        var replay = fixture.Open().Settle(approval);

        var accepted = Assert.IsType<Settlement>(result);
        Assert.Equal(accepted, replay);
        Assert.Equal(expectedPresent, fixture.Host.Observe().Present);
        Assert.Equal(expectedPresent, fixture.Desktop.Observe().Present);
        Assert.Equal(expectedPresent ? choice == Choice.KeepHost ? "Host value" : "Desktop value" : null, fixture.Host.Observe().Title);
        Assert.Equal(fixture.Host.Observe().Title, fixture.Desktop.Observe().Title);
        Assert.Equal((hostWrites, desktopWrites), (fixture.Host.Writes, fixture.Desktop.Writes));
        Assert.Equal((expectedAuthor, expectedGlobal, expectedReceiver), fixture.ReadPositions());
        Assert.Equal(heldAt == HeldAt.Host ? 5L : null, accepted.SettledAuthorPosition);
        Assert.Equal(heldAt == HeldAt.Desktop ? 17L : null, accepted.SettledHostPosition);
        Assert.Equal(choice == Choice.KeepLocal ? 18L : null, accepted.PublishedPosition);
        Assert.Equal(fixture.Review.OriginalOperation, accepted.OriginalOperation);
        Assert.Equal(approval.Operation, accepted.ResolutionOperation);
        Assert.NotEqual(accepted.OriginalOperation, accepted.ResolutionOperation);
        Assert.Single(fixture.Durable.Completed);
        if (accepted.PublishedPosition is { } position)
            Assert.Equal(new HostEvent(approval.Operation, fixture.Host.Observe()), fixture.Durable.HostFeed[position]);
        else
            Assert.Single(fixture.Durable.HostFeed);
        fixture.AssertProtectedAudio();
    }

    /// <summary>Recovers only the exact original prepared approval and attributable owning decision after a lost worker reply.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation does not turn a same-value result without a worker marker into an acknowledgment.</remarks>
    [Theory]
    [InlineData(HeldAt.Host, Choice.KeepHost, Case.Edit, true)]
    [InlineData(HeldAt.Host, Choice.KeepLocal, Case.Removal, false)]
    [InlineData(HeldAt.Host, Choice.KeepLocal, Case.Removal, true)]
    [InlineData(HeldAt.Desktop, Choice.KeepHost, Case.Removal, false)]
    [InlineData(HeldAt.Desktop, Choice.KeepHost, Case.Removal, true)]
    [InlineData(HeldAt.Desktop, Choice.KeepLocal, Case.Edit, true)]
    public void ReopenNeedsOriginalWorkerAttribution(HeldAt heldAt, Choice choice, Case operation, bool retainWorkerMarker)
    {
        using var fixture = new ReplicaFixture(heldAt, operation);
        var approval = fixture.MakeApproval(choice);
        var destination = choice == Choice.KeepHost ? fixture.Desktop : fixture.Host;
        destination.LoseNextReply = true;
        destination.RetainWorkerMarker = retainWorkerMarker;
        Assert.Null(fixture.Open().Settle(approval));
        Assert.Equal((4L, 17L, 16L), fixture.ReadPositions());
        Assert.Equal(1, destination.Writes);
        Assert.Null(fixture.Durable.Completed.GetValueOrDefault(approval.Operation));

        var recovered = fixture.Open().Resume(approval.Operation);

        Assert.Equal(1, destination.Writes);
        if (retainWorkerMarker)
        {
            Assert.NotNull(recovered);
            Assert.Equal(approval.Operation, recovered.ResolutionOperation);
            Assert.Equal((heldAt == HeldAt.Host ? 5L : 4L, choice == Choice.KeepLocal ? 18L : 17L, heldAt == HeldAt.Desktop ? 17L : 16L),
                fixture.ReadPositions());
        }
        else
        {
            Assert.Null(recovered);
            Assert.Equal((4L, 17L, 16L), fixture.ReadPositions());
            Assert.True(fixture.Durable.Prepared.ContainsKey(approval.Operation));
        }
        fixture.AssertProtectedAudio();
    }

    /// <summary>Accepts a numeric native key reused by the exact reviewed restoration and refuses a competing owner with its own birth identity.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract preserves the stable Item and original tombstone reservation without aliasing a foreign row.</remarks>
    [Theory]
    [InlineData(HeldAt.Host, Choice.KeepHost, false)]
    [InlineData(HeldAt.Host, Choice.KeepHost, true)]
    [InlineData(HeldAt.Desktop, Choice.KeepLocal, false)]
    [InlineData(HeldAt.Desktop, Choice.KeepLocal, true)]
    public void RestorationUsesStableItemEvenWhenTheNumericKeyIsReused(HeldAt heldAt, Choice choice, bool foreignOwner)
    {
        using var fixture = new ReplicaFixture(heldAt, Case.Removal);
        var approval = fixture.MakeApproval(choice);
        var destination = choice == Choice.KeepHost ? fixture.Desktop : fixture.Host;
        var reservation = destination.Observe();
        Assert.False(reservation.Present);
        if (foreignOwner)
            destination.ReplaceWithoutApproval(reservation with { Present = true, Title = "Different owner", Identity = Guid.NewGuid() });
        var before = destination.Observe();

        var result = fixture.Open().Settle(approval);

        var after = destination.Observe();
        Assert.Equal(reservation.NumericKey, after.NumericKey);
        Assert.NotEqual(reservation.Identity, after.Identity);
        if (foreignOwner)
        {
            Assert.Null(result);
            Assert.Equal(before, after);
            Assert.Equal(0, destination.Writes);
            Assert.Equal((4L, 17L, 16L), fixture.ReadPositions());
        }
        else
        {
            var verified = Assert.IsType<Settlement>(result);
            Assert.True(after.Present);
            Assert.Equal(fixture.Review.StableItem, after.StableItem);
            Assert.Equal(reservation, destination.ReadWorkerMarker(verified.ResolutionOperation)?.Previous);
            Assert.Equal(after, destination.ReadWorkerMarker(verified.ResolutionOperation)?.Current);
        }
        fixture.AssertProtectedAudio();
    }

    /// <summary>Requires an exact reviewed role, positions and native edition even when the apparent values are unchanged.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment and ac-durable-reconciliation reject readdressed or stale choices.</remarks>
    [Theory]
    [InlineData("actor")]
    [InlineData("snapshot")]
    [InlineData("swapped-positions")]
    [InlineData("same-value-new-revision")]
    [InlineData("catalog-rebound")]
    [InlineData("revoked")]
    [InlineData("cursor-changed")]
    public void StaleOrCrossScopeReviewPreservesBothOwners(string fault)
    {
        using var fixture = new ReplicaFixture(HeldAt.Desktop, Case.Edit);
        var approval = fixture.MakeApproval(Choice.KeepLocal);
        switch (fault)
        {
            case "actor":
                approval = approval with { Review = approval.Review with { Scope = approval.Review.Scope with { Recipient = Guid.NewGuid() } } };
                break;
            case "snapshot":
                approval = approval with { Review = approval.Review with { Scope = approval.Review.Scope with { Snapshot = Guid.NewGuid() } } };
                break;
            case "swapped-positions":
                approval = approval with { Review = approval.Review with { AuthorPosition = 17, HostPosition = 5 } };
                break;
            case "same-value-new-revision":
                fixture.Host.ReplaceWithoutApproval(fixture.Host.Observe() with { Revision = fixture.Host.Observe().Revision + 1 });
                break;
            case "catalog-rebound":
                fixture.Durable.Active = fixture.Durable.Active with { DesktopCatalog = Guid.NewGuid() };
                break;
            case "revoked":
                fixture.Durable.Revoked = true;
                break;
            case "cursor-changed":
                fixture.Durable.RecipientThrough++;
                break;
        }
        var host = fixture.Host.Observe();
        var desktop = fixture.Desktop.Observe();
        var positions = fixture.ReadPositions();

        Assert.Null(fixture.Open().Settle(approval));

        Assert.Equal(host, fixture.Host.Observe());
        Assert.Equal(desktop, fixture.Desktop.Observe());
        Assert.Equal((0, 0), (fixture.Host.Writes, fixture.Desktop.Writes));
        Assert.Equal(positions, fixture.ReadPositions());
        Assert.Empty(fixture.Durable.Completed);
        fixture.AssertProtectedAudio();
    }

    /// <summary>Records positive current absence separately from an unattributed prior removal.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation requires explicit approval before a verified observation can resolve a held tombstone.</remarks>
    [Fact]
    public void BothAlreadyAbsentSettleOnlyAsAnExplicitVerifiedObservation()
    {
        using var fixture = new ReplicaFixture(HeldAt.Desktop, Case.Removal, bothAlreadyAbsent: true);
        Assert.Null(fixture.Open().Resume(Guid.NewGuid()));
        Assert.Equal((4L, 17L, 16L), fixture.ReadPositions());
        var approved = fixture.MakeApproval(Choice.KeepHost);

        var resolved = Assert.IsType<Settlement>(fixture.Open().Settle(approved));

        Assert.Equal(ProofKind.Observed, resolved.Proof);
        Assert.Null(fixture.Desktop.ReadWorkerMarker(resolved.ResolutionOperation));
        Assert.Equal((0, 0), (fixture.Host.Writes, fixture.Desktop.Writes));
        Assert.Equal((4L, 17L, 17L), fixture.ReadPositions());
        fixture.AssertProtectedAudio();
    }

    /// <summary>Preserves a committed original author disposition if only the successful transport reply was lost.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation distinguishes a persisted author acknowledgment from global feed and recipient mutations.</remarks>
    [Fact]
    public void LostSettlementReplyReopensOriginalAuthorSlotWithoutAnotherPublication()
    {
        using var fixture = new ReplicaFixture(HeldAt.Host, Case.Edit);
        var approval = fixture.MakeApproval(Choice.KeepLocal);
        var transport = new LostSettlementReply(fixture.Open());
        Assert.Null(transport.Submit(approval));
        var actual = fixture.Durable.Completed[approval.Operation];
        Assert.Equal((5L, 18L, 16L), fixture.ReadPositions());

        Assert.Equal(actual, fixture.Open().Resume(approval.Operation));

        Assert.Equal((1, 0), (fixture.Host.Writes, fixture.Desktop.Writes));
        Assert.Equal(2, fixture.Durable.HostFeed.Count);
        Assert.Equal(approval.Operation, fixture.Durable.HostFeed[18].Operation);
        fixture.AssertProtectedAudio();
    }

    /// <summary>Publishes an independently verified Host winner when it has no original global feed proof.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation exposes verified authority to all enrolled replicas without impersonating the original edit.</remarks>
    [Fact]
    public void UnpublishedHostWinnerUsesAnObservationEventWithoutAHostWrite()
    {
        using var fixture = new ReplicaFixture(HeldAt.Host, Case.Edit, hostWinnerPublished: false);
        var approved = fixture.MakeApproval(Choice.KeepHost);

        var actual = Assert.IsType<Settlement>(fixture.Open().Settle(approved));

        Assert.Equal(18L, actual.PublishedPosition);
        Assert.Equal(0, fixture.Host.Writes);
        Assert.Equal(1, fixture.Desktop.Writes);
        Assert.Equal(new HostEvent(approved.Operation, fixture.Host.Observe()), fixture.Durable.HostFeed[18]);
        Assert.Equal((5L, 18L, 16L), fixture.ReadPositions());
        fixture.AssertProtectedAudio();
    }

    /// <summary>Refuses to jump a recipient across a prior unrelated Host publication when returning a new settlement position.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation keeps the held position independent from the successor's global head.</remarks>
    [Fact]
    public void LocalSuccessorDoesNotSkipAnUnrelatedHostPublication()
    {
        using var fixture = new ReplicaFixture(HeldAt.Desktop, Case.Edit);
        var unrelated = new HostEvent(Guid.NewGuid(), fixture.Host.Observe() with { StableItem = Guid.NewGuid() });
        fixture.Durable.HostFeed.Add(++fixture.Durable.HostHead, unrelated);
        var approved = fixture.MakeApproval(Choice.KeepLocal);

        var actual = Assert.IsType<Settlement>(fixture.Open().Settle(approved));

        Assert.Equal(19L, actual.PublishedPosition);
        Assert.Equal(unrelated, fixture.Durable.HostFeed[18]);
        Assert.Equal((4L, 19L, 17L), fixture.ReadPositions());
        Assert.Equal(fixture.Review.OriginalOperation, fixture.Durable.HostFeed[17].Operation);
        fixture.AssertProtectedAudio();
    }

    private enum ProofKind { Applied, Observed }
    private sealed record Scope(Guid Library, Guid Agreement, Guid Snapshot, Guid Recipient, Guid DesktopCatalog);
    private sealed record Edition(Guid StableItem, int NumericKey, Guid Identity, long Revision, bool Present, string? Title);
    private sealed record Review(Scope Scope, HeldAt HeldAt, Guid Conflict, Guid OriginalOperation, Guid StableItem,
        long? AuthorPosition, long? HostPosition, Edition Host, Edition Desktop);
    private sealed record Approval(Review Review, Guid Operation, Choice Choice);
    private sealed record WorkerProof(Guid Operation, Edition Previous, Edition Current);
    private sealed record HostEvent(Guid Operation, Edition Readback);
    private sealed record Settlement(Guid OriginalOperation, Guid ResolutionOperation, ProofKind Proof, long? SettledAuthorPosition,
        long? SettledHostPosition, long? PublishedPosition);

    private sealed class LostSettlementReply(SettlementService service)
    {
        internal Settlement? Submit(Approval choice)
        {
            _ = service.Settle(choice);
            return null;
        }
    }

    private sealed class NativeOwner(Edition initial)
    {
        private Edition current = initial;
        private readonly Dictionary<Guid, WorkerProof> markers = [];
        internal int Writes { get; private set; }
        internal bool LoseNextReply { get; set; }
        internal bool RetainWorkerMarker { get; set; } = true;
        internal Edition Observe() => current;
        internal void ReplaceWithoutApproval(Edition external) => current = external;
        internal WorkerProof? ReadWorkerMarker(Guid operation) => markers.GetValueOrDefault(operation);

        internal WorkerProof? Apply(Guid operation, Edition expected, Edition desired)
        {
            if (current != expected)
                return null;
            var before = current;
            PrivatelyApply();
            var actual = new WorkerProof(operation, before, Observe());
            if (RetainWorkerMarker)
                markers.Add(operation, actual);
            if (!LoseNextReply)
                return actual;
            LoseNextReply = false;
            return null;

            void PrivatelyApply()
            {
                current = before with
                {
                    Present = desired.Present, Title = desired.Title, Revision = before.Revision + 1,
                    Identity = !before.Present && desired.Present ? Guid.NewGuid() : before.Identity
                };
                Writes++;
            }
        }
    }

    private sealed class DurableState(Review held)
    {
        internal Review Held { get; } = held;
        internal Scope Active { get; set; } = held.Scope;
        internal bool Revoked { get; set; }
        internal long AuthorThrough { get; set; } = 4;
        internal long HostHead { get; set; } = 17;
        internal long RecipientThrough { get; set; } = 16;
        internal Dictionary<long, HostEvent> HostFeed { get; } = [];
        internal Dictionary<Guid, Approval> Prepared { get; } = [];
        internal Dictionary<Guid, Settlement> Completed { get; } = [];
    }

    private sealed class SettlementService(DurableState state, NativeOwner host, NativeOwner desktop)
    {
        internal Settlement? Resume(Guid operation) =>
            state.Prepared.TryGetValue(operation, out var choice) ? Settle(choice) : null;

        internal Settlement? Settle(Approval approved)
        {
            var review = approved.Review;
            if (state.Revoked || state.Active != review.Scope || state.Held != review)
                return null;
            if (state.Prepared.TryGetValue(approved.Operation, out var original) && original != approved)
                return null;
            if (state.Completed.TryGetValue(approved.Operation, out var earlier))
                return earlier;
            if (state.Prepared.Keys.Any(operation => operation != approved.Operation))
                return null;
            if (review.AuthorPosition is { } author && author != state.AuthorThrough + 1 ||
                review.HostPosition is { } hostPosition && hostPosition != state.RecipientThrough + 1)
                return null;
            var keepHost = approved.Choice == Choice.KeepHost;
            var winner = keepHost ? host : desktop;
            var loser = keepHost ? desktop : host;
            var desired = keepHost ? review.Host : review.Desktop;
            var expected = keepHost ? review.Desktop : review.Host;
            if (winner.Observe() != desired)
                return null;
            var priorProof = loser.ReadWorkerMarker(approved.Operation);
            if (priorProof is null && loser.Observe() != expected)
                return null;
            state.Prepared.TryAdd(approved.Operation, approved);
            var kind = SameValue(expected, desired) ? ProofKind.Observed : ProofKind.Applied;
            var proof = kind == ProofKind.Applied ? priorProof ?? loser.Apply(approved.Operation, expected, desired) : null;
            if (kind == ProofKind.Applied && (proof is null || proof.Operation != approved.Operation || proof.Previous != expected ||
                proof.Current != loser.Observe() || !SameValue(proof.Current, desired)))
                return null;
            if (kind == ProofKind.Observed && loser.Observe() != expected)
                return null;
            if (review.AuthorPosition is { } stillAuthor && stillAuthor != state.AuthorThrough + 1 ||
                review.HostPosition is { } stillHost && stillHost != state.RecipientThrough + 1)
                return null;
            if (review.AuthorPosition is { } consumedAuthor)
                state.AuthorThrough = consumedAuthor;
            if (review.HostPosition is { } consumedHost)
                state.RecipientThrough = consumedHost;
            var publish = !keepHost && kind == ProofKind.Applied ||
                state.HostFeed.Values.All(entry => entry.Readback != host.Observe());
            long? published = publish ? ++state.HostHead : null;
            if (published is { } newPosition)
                state.HostFeed.Add(newPosition, new(approved.Operation, host.Observe()));
            var receipt = new Settlement(review.OriginalOperation, approved.Operation, kind, review.AuthorPosition, review.HostPosition, published);
            state.Completed.Add(approved.Operation, receipt);
            return receipt;
        }

        private static bool SameValue(Edition first, Edition second) =>
            first.StableItem == second.StableItem && first.Present == second.Present && first.Title == second.Title;
    }

    private sealed class ReplicaFixture : IDisposable
    {
        private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("beets-registered-metadata-review-mock-");
        private readonly byte[] hostBytes = [2, 5, 0, 7];
        private readonly byte[] desktopBytes = [4, 1, 5];
        private string HostAudio => Path.Combine(root.FullName, "host.flac");
        private string DesktopAudio => Path.Combine(root.FullName, "desktop.flac");

        internal ReplicaFixture(HeldAt heldAt, Case operation, bool bothAlreadyAbsent = false, bool hostWinnerPublished = true)
        {
            var stable = Guid.NewGuid();
            var hostPresent = !bothAlreadyAbsent && (operation == Case.Edit || heldAt == HeldAt.Host);
            var desktopPresent = !bothAlreadyAbsent && (operation == Case.Edit || heldAt == HeldAt.Desktop);
            var host = new Edition(stable, 31, Guid.NewGuid(), 12, hostPresent, hostPresent ? "Host value" : null);
            var desktop = new Edition(stable, 31, Guid.NewGuid(), 19, desktopPresent, desktopPresent ? "Desktop value" : null);
            Review = new(new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid()), heldAt, Guid.NewGuid(), Guid.NewGuid(),
                stable, heldAt == HeldAt.Host ? 5 : null, heldAt == HeldAt.Desktop ? 17 : null, host, desktop);
            Durable = new(Review);
            if (hostWinnerPublished)
                Durable.HostFeed.Add(17, new(Review.OriginalOperation, host));
            Host = new(host);
            Desktop = new(desktop);
            File.WriteAllBytes(HostAudio, hostBytes);
            File.WriteAllBytes(DesktopAudio, desktopBytes);
        }

        internal Review Review { get; }
        internal DurableState Durable { get; }
        internal NativeOwner Host { get; }
        internal NativeOwner Desktop { get; }
        internal SettlementService Open() => new(Durable, Host, Desktop);
        internal Approval MakeApproval(Choice choice) => new(Review, Guid.NewGuid(), choice);
        internal (long Author, long Host, long Receiver) ReadPositions() => (Durable.AuthorThrough, Durable.HostHead, Durable.RecipientThrough);
        internal void AssertProtectedAudio()
        {
            Assert.Equal(hostBytes, File.ReadAllBytes(HostAudio));
            Assert.Equal(desktopBytes, File.ReadAllBytes(DesktopAudio));
        }

        public void Dispose() => root.Delete(recursive: true);
    }
}
