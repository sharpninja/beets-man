using Xunit;
using Xunit.Sdk;
using static BeetsMan.Desktop.Tests.TrackRatingAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Exercises the shared rating assertions with a scripted catalog and independent operation receipts.</summary>
/// <remarks>2026-11-27: Establish the mock gate and deliberate rejections for TEST-LIBRARY-005 and FR-LIBRARY-003#ac-track-rating and ac-rating-batch.</remarks>
public sealed class TrackRatingMockTests
{
    /// <summary>Checks set, keyboard activation, stale and range rejection, and clearing.</summary>
    [Fact]
    public void TrackRating_MatchesContract() => VerifyDirect(ObserveDirect());

    /// <summary>Checks the same ordered batch in standalone and connected modes.</summary>
    /// <remarks>2026-12-04: Read the independent publication boundary for FR-MUSICGRID-001#ac-rating-batch.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TrackRatingBatch_MatchesContract(bool connected)
    {
        var observed = ObserveBatch(connected);
        VerifyBatch(observed.Batch);
        VerifyBatchPublication(connected, observed.Publication);
    }

    /// <summary>Rejects peer publication for an otherwise correct durable standalone batch.</summary>
    /// <remarks>2026-12-04: Distinguish local success from a peer publication attempt for TEST-MUSICGRID-001.</remarks>
    [Fact]
    public void StandalonePublicationRejectsWrongFixture()
    {
        var observed = ObserveBatch(connected: false, leakPublication: true);
        VerifyBatch(observed.Batch);
        var rejection = Assert.ThrowsAny<XunitException>(() => VerifyBatchPublication(false, observed.Publication));
        Assert.Contains("must never request peer publication", rejection.Message, StringComparison.Ordinal);
    }

    /// <summary>Proves the direct assertions reject a misaddressed, stale, or destructive result.</summary>
    [Theory]
    [InlineData("wrong track")]
    [InlineData("stale overwrites")]
    [InlineData("clear is zero")]
    [InlineData("replay increments")]
    [InlineData("duplicate leaves old rating")]
    [InlineData("queue reordered")]
    [InlineData("audio changed")]
    public void DirectAssertionsRejectBrokenBehavior(string defect)
    {
        var observed = ObserveDirect();
        var broken = defect switch
        {
            "wrong track" => observed with { Set = observed.Set with { TrackId = Guid.Empty } },
            "stale overwrites" => observed with { Stale = observed.Stale with { Rejection = null, VisibleRating = 3, TrackRevision = 15 } },
            "clear is zero" => observed with { ReopenedRating = 0 },
            "replay increments" => observed with { Replay = observed.Replay with { TrackRevision = 16 } },
            "duplicate leaves old rating" => observed with { DuplicateOccurrenceRatings = [5, null, 4] },
            "queue reordered" => observed with { QueueOrder = Occurrences },
            "audio changed" => observed with { AudioUnchanged = false },
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };
        Assert.ThrowsAny<XunitException>(() => VerifyDirect(broken));
    }

    /// <summary>Proves the batch assertions reject lost staging, premature publication and wrong review order.</summary>
    [Theory]
    [InlineData("restart loses stage")]
    [InlineData("missing intermediate rating")]
    [InlineData("cancel reverts")]
    [InlineData("revert leaves changed rating")]
    [InlineData("peer sees unapproved")]
    [InlineData("approval makes two revisions")]
    [InlineData("standalone fails to persist")]
    public void BatchAssertionsRejectBrokenBehavior(string defect)
    {
        var observed = ObserveBatch(defect is not "standalone fails to persist").Batch;
        var broken = defect switch
        {
            "restart loses stage" => observed with { ReopenedWhileStaged = 2 },
            "missing intermediate rating" => observed with { Review = [observed.Review[^1]] },
            "cancel reverts" => observed with { LocalAfterCancel = 2 },
            "revert leaves changed rating" => observed with { LocalAfterRevert = 4 },
            "peer sees unapproved" => observed with { PeerBeforeApproval = 4 },
            "approval makes two revisions" => observed with { PeerRevisionStep = 2 },
            "standalone fails to persist" => observed with { ReopenedAfterCommit = 2 },
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };
        Assert.ThrowsAny<XunitException>(() => VerifyBatch(broken));
    }

    private static Direct ObserveDirect()
    {
        var script = new ScriptedCatalog();
        var set = script.Write("pointer", 12, 4);
        var keyboard = script.Write("keyboard", 13, 5);
        var stale = script.Write("stale", 13, 3);
        var invalid = script.Write("invalid", 14, 6);
        int?[] duplicates = [script.Rating, null, script.Rating];
        var clear = script.Write("clear", 14, null);
        var reopened = script.Reopen();
        var replay = reopened.Write("clear", 14, null);
        var changedIntent = reopened.Write("clear", 14, 1);
        return new(set, keyboard, stale, invalid, clear, replay, changedIntent, reopened.Rating, duplicates,
            [Occurrences[0], Occurrences[1], Occurrences[2]], [Occurrences[2], Occurrences[1], Occurrences[0]], true, true, Occurrences[2]);
    }

    internal static void VerifyBatchPublication(bool connected, BatchPublication publication)
    {
        Assert.Equal(0, publication.AttemptsBeforeApproval);
        Assert.Equal(0, publication.AttemptsAfterRevert);
        if (connected)
        {
            Assert.Equal(1, publication.AttemptsAfterApproval);
            Assert.Equal(new[] { new Publication(Track, 4, 13), new Publication(Track, null, 14) }, publication.Attempts);
        }
        else
        {
            Assert.True(publication.AttemptsAfterApproval == 0 && publication.Attempts.Length == 0,
                "A durable local commit in standalone mode must never request peer publication.");
        }
    }

    private static (Batch Batch, BatchPublication Publication) ObserveBatch(bool connected, bool leakPublication = false)
    {
        var peer = new PeerPublicationProbe();
        Action<Publication>? requestPublication = connected || leakPublication ? peer.Publish : null;
        var catalog = new ScriptedCatalog(requestPublication);
        catalog.Stage(3);
        catalog.Stage(4);
        var staged = catalog.Rating;
        var reopened = catalog.Reopen();
        var reopenedWhileStaged = reopened.Rating;
        var review = reopened.Pending.ToArray();
        int? beforeApproval = connected ? peer.Rating : null;
        var attemptsBeforeApproval = peer.Attempts.Count;
        var afterCancel = reopened.Rating;
        reopened.Pending.Clear();
        var localAfterRevert = reopened.Rating;
        int? peerAfterRevert = connected ? peer.Rating : null;
        var attemptsAfterRevert = peer.Attempts.Count;
        reopened.Stage(3);
        reopened.Stage(4);
        var beforeRevision = peer.Revision;
        reopened.Commit();
        var afterCommit = reopened.Rating;
        int? afterPeerCommit = connected ? peer.Rating : null;
        var attemptsAfterApproval = peer.Attempts.Count;
        long? revisionStep = connected ? peer.Revision - beforeRevision : null;
        var afterRestart = reopened.Reopen();
        var reopenedAfterCommit = afterRestart.Rating;
        afterRestart.Stage(null);
        afterRestart.Commit();
        return (new(connected, staged, reopenedWhileStaged, review, beforeApproval, afterCancel, localAfterRevert, peerAfterRevert,
            afterCommit, afterPeerCommit, revisionStep, reopenedAfterCommit, afterRestart.Reopen().Rating, true, true),
            new(attemptsBeforeApproval, attemptsAfterRevert, attemptsAfterApproval, [.. peer.Attempts]));
    }

    internal sealed record Publication(Guid TrackId, int? Rating, long Revision);
    internal sealed record BatchPublication(int AttemptsBeforeApproval, int AttemptsAfterRevert, int AttemptsAfterApproval, Publication[] Attempts);

    private sealed class PeerPublicationProbe
    {
        public List<Publication> Attempts { get; } = [];
        public int? Rating { get; private set; } = 2;
        public long Revision { get; private set; } = InitialRevision;

        public void Publish(Publication request)
        {
            Attempts.Add(request);
            Rating = request.Rating;
            Revision = request.Revision;
        }
    }

    /// <summary>Provides isolated accepted state, persistent receipts and unpublished changes for the mock gate.</summary>
    private sealed class ScriptedCatalog(Action<Publication>? requestPublication = null)
    {
        private readonly Dictionary<string, Edit> receipts = new(StringComparer.Ordinal);
        internal List<Reviewed> Pending { get; } = [];
        internal int? Committed { get; private set; } = 2;
        internal long Revision { get; private set; } = 12;
        internal int? Rating => Pending.Count == 0 ? Committed : Pending[^1].After;

        internal Edit Write(string operation, long version, int? rating)
        {
            if (receipts.TryGetValue(operation, out var previous))
                return previous.Requested == rating && previous.ExpectedRevision == version
                    ? previous
                    : Rejection("operation-intent-mismatch");
            if (rating is < 1 or > 5)
                return Rejection("invalid-track-rating");
            if (version != Revision)
                return Rejection("stale-track-rating");
            Committed = rating;
            Revision++;
            var accepted = new Edit(Track, version, rating, null, Committed, Revision);
            receipts.Add(operation, accepted);
            return accepted;

            Edit Rejection(string code) => new(Track, version, rating, code, Rating, Revision);
        }

        internal void Stage(int? rating) => Pending.Add(new(Track, Revision, Rating, rating));

        internal void Commit()
        {
            Committed = Rating;
            Pending.Clear();
            Revision++;
            requestPublication?.Invoke(new(Track, Committed, Revision));
        }

        internal ScriptedCatalog Reopen()
        {
            var reopened = new ScriptedCatalog(requestPublication) { Committed = Committed, Revision = Revision };
            reopened.Pending.AddRange(Pending);
            foreach (var entry in receipts)
                reopened.receipts.Add(entry.Key, entry.Value);
            return reopened;
        }
    }
}
