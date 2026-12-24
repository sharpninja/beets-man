using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace BeetsMan.Desktop.Tests;

public sealed class RegisteredNativeMetadataLineageMockTests
{
    public enum Choice { KeepHost, KeepLocal }
    public enum Changed { HostAdvanced, HostIndependentlyChanged, WrongRoot, WrongEntity, IncompleteChain, ChangedSource }

    /// <summary>Adopts a newly reviewed current value while consuming only the held original until later positions arrive in order.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation subsequent same-entity events require exact retained lineage and unrelated positions are applied individually.</remarks>
    [Theory]
    [InlineData(Choice.KeepHost, 21L, 1, 0)]
    [InlineData(Choice.KeepLocal, 22L, 0, 1)]
    public void ReopensSameEntityAndFollowsEveryPositionAfterLostReply(Choice choice, long final, int expectedDesktopWrites, int expectedHostWrites)
    {
        var fixture = new Owner();
        var review = fixture.Review();
        Assert.Equal(17, review.Original);
        Assert.Equal([19L, 21L], review.SameEntity.Select(entry => entry.Position));
        Assert.Equal("current host", review.Host.Value);
        var operation = Guid.NewGuid();
        Assert.Throws<IOException>(() => fixture.Resolve(review, choice, operation, loseReply: true));
        Assert.Equal(17, fixture.Cursor);
        var receipt = Assert.IsType<Receipt>(fixture.Resolve(review, choice, operation));
        Assert.Equal(receipt, fixture.Resolve(review, choice, operation));
        Assert.Equal((17L, final), (receipt.Original, receipt.LineageThrough));
        Assert.Equal((expectedDesktopWrites, expectedHostWrites), (fixture.DesktopWrites, fixture.HostWrites));
        Assert.Equal(choice == Choice.KeepHost ? "current host" : "competing desktop", fixture.Host.Value);
        Assert.Equal(fixture.Host.Value, fixture.Desktop.Value);
        Assert.Equal(0, fixture.FollowingAccepted);
        Assert.False(fixture.Receive(fixture.Events[19]));
        Assert.Equal(17, fixture.Cursor);
        for (var next = 18L; next <= final; next++)
        {
            Assert.True(fixture.Receive(fixture.Events[next]));
            Assert.Equal(next, fixture.Cursor);
        }
        Assert.Equal([18L, 20L], fixture.AppliedUnrelated);
        Assert.Equal((expectedDesktopWrites, expectedHostWrites), (fixture.DesktopWrites, fixture.HostWrites));
    }

    /// <summary>Proves that re-review and approval reject unverified or changed same-entity evidence at the original cursor.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract the current winner is bound to immutable proof of every included position in the correct scope.</remarks>
    [Theory]
    [InlineData(Changed.HostAdvanced)]
    [InlineData(Changed.HostIndependentlyChanged)]
    [InlineData(Changed.WrongRoot)]
    [InlineData(Changed.WrongEntity)]
    [InlineData(Changed.IncompleteChain)]
    [InlineData(Changed.ChangedSource)]
    public void RejectsAChangedOrIncompleteLineageBeforeWriting(Changed changed)
    {
        var fixture = new Owner();
        var reviewed = fixture.Review();
        switch (changed)
        {
            case Changed.HostAdvanced:
                fixture.AppendNewHostEdition("newly published");
                var current = fixture.Review();
                Assert.Equal(reviewed.Original, current.Original);
                Assert.Equal("newly published", current.Host.Value);
                Assert.NotEqual(reviewed.Digest, current.Digest);
                break;
            case Changed.HostIndependentlyChanged:
                fixture.ChangeHostWithoutPublication();
                Assert.Throws<InvalidOperationException>(fixture.Review);
                break;
            case Changed.WrongRoot:
                reviewed = reviewed with { Original = 19 };
                break;
            case Changed.WrongEntity:
                reviewed = reviewed with { Entity = Guid.NewGuid() };
                break;
            case Changed.IncompleteChain:
                reviewed = reviewed with { SameEntity = [reviewed.SameEntity[^1]] };
                break;
            case Changed.ChangedSource:
                reviewed = reviewed with { SameEntity = [reviewed.SameEntity[0] with { Operation = Guid.NewGuid() }, reviewed.SameEntity[1]] };
                break;
        }
        Assert.Null(fixture.Resolve(reviewed, Choice.KeepHost, Guid.NewGuid()));
        Assert.Null(fixture.Resolve(reviewed, Choice.KeepLocal, Guid.NewGuid()));
        Assert.Equal(16, fixture.Cursor);
        Assert.Equal((0, 0), (fixture.DesktopWrites, fixture.HostWrites));
    }

    /// <summary>A same-value substitute cannot stand in for the exact lineage or actual accepted Desktop ownership.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation the held position does not advance on a mismatched source or same textual value written by another owner.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void KeepsTheNextPositionHeldWhenSourceOrLocalAttributionChanges(bool changedLocalOwner)
    {
        var fixture = new Owner();
        var review = fixture.Review();
        Assert.NotNull(fixture.Resolve(review, Choice.KeepHost, Guid.NewGuid()));
        Assert.True(fixture.Receive(fixture.Events[18]));
        var candidate = fixture.Events[19];
        if (changedLocalOwner)
            fixture.OverwriteDesktopWithSameValue();
        else
            candidate = candidate with { Operation = Guid.NewGuid() };
        Assert.False(fixture.Receive(candidate));
        Assert.Equal(18, fixture.Cursor);
        Assert.Equal(1, fixture.DesktopWrites);
    }

    /// <summary>Unrelated content added after review does not alter the latest edition and remains independently ordered.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation reviews through matching native stable identity while retaining all global positions.</remarks>
    [Fact]
    public void AnUnrelatedLaterPublicationDoesNotInvalidateTheExactReview()
    {
        var fixture = new Owner();
        var before = fixture.Review();
        fixture.AppendUnrelated();
        Assert.Equal(before.Digest, fixture.Review().Digest);
        Assert.NotNull(fixture.Resolve(before, Choice.KeepHost, Guid.NewGuid()));
        for (var next = 18L; next <= 22; next++)
            Assert.True(fixture.Receive(fixture.Events[next]));
        Assert.Equal([18L, 20L, 22L], fixture.AppliedUnrelated);
    }

    private sealed record Edition(string Value, long Revision, Guid Identity);
    private sealed record FeedEntry(long Position, Guid Entity, Guid Operation, Edition Previous, Edition Accepted);
    private sealed record ReviewToken(Guid Library, Guid Agreement, Guid Entity, long Original, string OriginalProof, Edition Host, Edition Desktop,
        ImmutableArray<FeedEntry> SameEntity)
    {
        internal string Digest => Hash(FormattableString.Invariant($"{Library:N}/{Agreement:N}/{Entity:N}/{Original}/{OriginalProof}/{Stamp(Host)}/{Stamp(Desktop)}/{string.Join("/", SameEntity.Select(Proof))}"));
    }

    private sealed record Receipt(Guid Operation, string Intent, long Original, long LineageThrough, Edition Verified, ImmutableArray<FeedEntry> SameEntity);

    private sealed class Owner
    {
        private readonly Guid library = Guid.NewGuid();
        private readonly Guid agreement = Guid.NewGuid();
        private readonly Guid wanted = Guid.NewGuid();
        private readonly Dictionary<Guid, Receipt> completed = [];
        private Receipt? settled;

        internal Owner()
        {
            Host = new("before host", 3, Guid.NewGuid());
            Desktop = new("competing desktop", 9, Guid.NewGuid());
            AppendNewHostEdition("original host");
            AppendUnrelated();
            AppendNewHostEdition("intermediate host");
            AppendUnrelated();
            AppendNewHostEdition("current host");
        }

        internal Edition Host { get; private set; }
        internal Edition Desktop { get; private set; }
        internal int DesktopWrites { get; private set; }
        internal int HostWrites { get; private set; }
        internal long Cursor { get; private set; } = 16;
        internal int FollowingAccepted { get; private set; }
        internal List<long> AppliedUnrelated { get; } = [];
        internal SortedDictionary<long, FeedEntry> Events { get; } = [];

        internal void AppendNewHostEdition(string value)
        {
            var position = Events.Keys.DefaultIfEmpty(16).Max() + 1;
            var next = Host with { Value = value, Revision = Host.Revision + 1 };
            Events.Add(position, new(position, wanted, Guid.NewGuid(), Host, next));
            Host = next;
        }

        internal void AppendUnrelated()
        {
            var position = Events.Keys.Max() + 1;
            var before = new Edition("other", 1, Guid.NewGuid());
            Events.Add(position, new(position, Guid.NewGuid(), Guid.NewGuid(), before, before with { Revision = 2 }));
        }

        internal void ChangeHostWithoutPublication() => Host = Host with { Revision = Host.Revision + 1 };
        internal void OverwriteDesktopWithSameValue() => Desktop = Desktop with { Revision = Desktop.Revision + 1, Identity = Guid.NewGuid() };

        /// <summary>Reads both owners and validates every matching descendant against the anchored immutable source.</summary>
        /// <remarks>2026-12-05: TEST-LIBRARYREPLICA-001#ac-mock-then-bind holds unexplained stock edits even when human-readable values happen to match.</remarks>
        internal ReviewToken Review()
        {
            var root = Events[17];
            var descendants = Events.Values.Where(value => value.Position > root.Position && value.Entity == wanted).ToImmutableArray();
            var previous = root.Accepted;
            foreach (var next in descendants)
            {
                if (next.Previous != previous || next.Accepted.Revision <= previous.Revision)
                    throw new InvalidOperationException("stock owner lost its exact lineage");
                previous = next.Accepted;
            }
            if (Host != previous)
                throw new InvalidOperationException("stock owner changed without authenticated publication");
            return new(library, agreement, wanted, root.Position, Proof(root), Host, Desktop, descendants);
        }

        /// <summary>Performs only the explicitly approved owner effect and advances the single held cursor.</summary>
        /// <remarks>2026-12-05: TEST-LIBRARYREPLICA-001#ac-mock-then-bind separate completion survives retry and chronological feeds remain immutable.</remarks>
        internal Receipt? Resolve(ReviewToken token, Choice choice, Guid operation, bool loseReply = false)
        {
            var intent = token.Digest + '/' + choice;
            if (completed.TryGetValue(operation, out var old))
                return old.Intent == intent ? old : null;
            ReviewToken current;
            try { current = Review(); }
            catch (InvalidOperationException) { return null; }
            if (token.Digest != current.Digest || Cursor != token.Original - 1)
                return null;
            var remaining = current.SameEntity;
            if (choice == Choice.KeepHost)
            {
                Desktop = Desktop with { Value = Host.Value, Revision = Desktop.Revision + 1 };
                DesktopWrites++;
            }
            else
            {
                HostWrites++;
                var prior = Host;
                var head = Events.Keys.Max() + 1;
                Host = Host with { Value = Desktop.Value, Revision = Host.Revision + 1 };
                var successor = new FeedEntry(head, wanted, operation, prior, Host);
                Events.Add(head, successor);
                remaining = remaining.Add(successor);
            }
            Cursor = token.Original;
            var accepted = new Receipt(operation, intent, Cursor, remaining[^1].Position, Desktop, remaining);
            completed.Add(operation, accepted);
            settled = accepted;
            if (loseReply)
                throw new IOException("lost response after the durable exact receipt");
            return accepted;
        }

        /// <summary>Accepts only an exact one-at-a-time remaining effect and positive unchanged local owning evidence.</summary>
        /// <remarks>2026-12-05: TEST-LIBRARYREPLICA-001#ac-mock-then-bind never skips an unrelated position or falsely observes a foreign equivalent edit.</remarks>
        internal bool Receive(FeedEntry incoming)
        {
            if (incoming.Position != Cursor + 1 || !Events.TryGetValue(incoming.Position, out var authentic) || Proof(authentic) != Proof(incoming))
                return false;
            if (incoming.Entity == wanted)
            {
                if (settled is not { } decision || !decision.SameEntity.Any(proof => Proof(proof) == Proof(incoming)) || decision.Verified != Desktop)
                    return false;
                FollowingAccepted++;
            }
            else
            {
                AppliedUnrelated.Add(incoming.Position);
            }
            Cursor++;
            return true;
        }
    }

    private static string Proof(FeedEntry effect) => Hash(FormattableString.Invariant($"{effect.Position}/{effect.Entity:N}/{effect.Operation:N}/{Stamp(effect.Previous)}/{Stamp(effect.Accepted)}"));
    private static string Stamp(Edition edition) => edition.Revision.ToString(CultureInfo.InvariantCulture) + '/' + edition.Identity.ToString("N") + '/' + edition.Value;
    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
