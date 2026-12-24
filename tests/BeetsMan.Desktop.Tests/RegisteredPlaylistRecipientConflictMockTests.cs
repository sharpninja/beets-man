using System.Security.Cryptography;
using System.Text.Json;
using Xunit;

namespace BeetsMan.Desktop.Tests;

/// <summary>Exercises recipient-only Registered playlist competition against independent durable mock owners.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation and TEST-LIBRARYREPLICA-001#ac-mock-then-bind require exact scoped whole-group review and contiguous replay.</remarks>
public sealed class RegisteredPlaylistRecipientConflictMockTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void SettlementReopensAndKeepsEveryExactHostPosition(bool keepLocal, bool laterSamePlaylist)
    {
        using var fixture = new Replica();
        var original = fixture.Seed();
        var originalLocal = fixture.Desktop.Editions;
        var originalHost = fixture.Host.Editions;
        Assert.False(fixture.Consume(original));
        Assert.Equal(44, fixture.Desktop.Through);
        Assert.Equal(Replica.Digest(originalLocal), Replica.Digest(fixture.Desktop.Editions));
        Assert.Equal(Replica.Digest(originalHost), Replica.Digest(fixture.Host.Editions));
        Assert.Equal(Replica.Digest(original), Replica.Digest(fixture.Desktop.Held!.Publication));
        Assert.Equal(2, fixture.Desktop.Held!.Observed.Length);

        var unrelated = fixture.Append(new Edition("third", 1, "Unrelated", [new("third-occurrence", "c", null)]));
        var later = laterSamePlaylist ? fixture.Append(original.Changes[0].Accepted with { Revision = 4, Name = "Later Host A" }) : null;
        var request = Assert.IsType<Decision>(fixture.Review(keepLocal));
        Assert.True(fixture.Prepare(request));
        Assert.Equal(44, fixture.Desktop.Through);

        var lostResponse = Assert.IsType<Receipt>(fixture.Decide(request));
        Assert.Null(fixture.Desktop.Receipt);
        Assert.Equal(Replica.Digest(originalLocal), Replica.Digest(fixture.Desktop.Editions));
        var replay = Assert.IsType<Receipt>(fixture.Decide(request));
        Assert.Equal(Replica.Digest(lostResponse), Replica.Digest(replay));
        Assert.Equal(0, fixture.Host.AuthorSlots);
        Assert.Single(fixture.Host.Decisions);
        Assert.Equal(keepLocal ? 1 : 0, fixture.Host.ReplacementWrites);
        Assert.True(fixture.Accept(request, replay));
        Assert.True(fixture.Accept(request, replay));
        Assert.Equal(44, fixture.Desktop.Through);

        var accepted = replay.Accepted;
        Assert.Equal(originalLocal.SelectMany(edition => edition.Occurrences).Select(occurrence => occurrence.Id),
            accepted.SelectMany(edition => edition.Occurrences).Select(occurrence => occurrence.Id));
        Assert.Equal(keepLocal ? "Local A" : laterSamePlaylist ? "Later Host A" : "Host A", accepted[0].Name);
        Assert.Equal(keepLocal ? "Local B" : "Host B", accepted[1].Name);
        Assert.Equal(new Occurrence("a1", "a", "album-a"), accepted[0].Occurrences[0]);
        Assert.Equal(new Occurrence("a2", "a", null), accepted[0].Occurrences[1]);
        Assert.Equal(Replica.Digest(accepted), Replica.Digest(fixture.Desktop.Editions));

        Assert.False(fixture.Consume(unrelated));
        Assert.Equal(44, fixture.Desktop.Through);
        Assert.True(fixture.Consume(original));
        Assert.Equal(45, fixture.Desktop.Through);
        Assert.True(fixture.Consume(unrelated));
        Assert.Equal(46, fixture.Desktop.Through);
        Assert.Equal("Unrelated", fixture.Desktop.Editions.Single(edition => edition.Id == "third").Name);
        if (later is not null)
        {
            var altered = later with { Changes = [later.Changes[0] with { PreviousDigest = Replica.Digest(original.Changes[1].Accepted) }] };
            fixture.ChangeHostPublication(altered);
            Assert.False(fixture.Consume(altered));
            Assert.Equal(46, fixture.Desktop.Through);
            fixture.ChangeHostPublication(later);
            Assert.True(fixture.Consume(later));
        }
        if (keepLocal)
        {
            var replacement = fixture.Host.Feed[^1];
            Assert.False(fixture.Consume(replacement with { DecisionDigest = Replica.Digest(accepted) }));
            Assert.True(fixture.Consume(replacement));
            Assert.True(fixture.Consume(replacement));
            Assert.Equal(replay.Through, fixture.Desktop.Through);
        }
        Assert.Equal(Replica.Digest(accepted), Replica.Digest(fixture.Desktop.Editions.Where(edition => edition.Id != "third").ToArray()));
        Assert.Null(fixture.Desktop.Held);
    }

    /// <summary>Retains the absent local member until an approved Host group restores it.</summary>
    /// <remarks>2026-12-05: an absent recipient edition cannot authorize deleting a shared saved playlist.</remarks>
    [Fact]
    public void MissingLocalMemberAllowsApprovedHostRecoveryOnly()
    {
        using var fixture = new Replica();
        var original = fixture.Seed();
        fixture.RemoveLocal("first");
        Assert.False(fixture.Consume(original));
        var held = Assert.IsType<Hold>(fixture.Desktop.Held);
        Assert.Equal(2, held.Observed.Length);
        Assert.Null(held.Observed[0]);
        Assert.DoesNotContain(fixture.Desktop.Editions, edition => edition.Id == "first");
        Assert.Null(fixture.Review(keepLocal: true));

        var approved = Assert.IsType<Decision>(fixture.Review(keepLocal: false));
        Assert.Null(approved.Local[0]);
        Assert.True(fixture.Prepare(approved));
        var observed = Assert.IsType<Receipt>(fixture.Decide(approved));
        Assert.True(fixture.Accept(approved, observed));
        Assert.Equal(44, fixture.Desktop.Through);
        Assert.True(fixture.Consume(original));
        Assert.Equal(45, fixture.Desktop.Through);
        Assert.Equal("Host A", fixture.Desktop.Editions[0].Name);
        Assert.Equal(0, fixture.Host.ReplacementWrites);
        Assert.Equal(0, fixture.Host.AuthorSlots);
    }

    /// <summary>Checks that a changed owner, publication, receipt or consent cannot settle the stored review.</summary>
    /// <remarks>2026-12-05: pins positive side effects and separately checks each stale or forged boundary.</remarks>
    [Theory]
    [InlineData("changed host")]
    [InlineData("changed local")]
    [InlineData("changed publication")]
    [InlineData("changed local catalog")]
    [InlineData("changed snapshot")]
    [InlineData("changed recipient")]
    [InlineData("revoked")]
    [InlineData("forged receipt")]
    public void AChangedReviewOrReceiptKeepsTheOriginalHeld(string fault)
    {
        using var fixture = new Replica();
        var original = fixture.Seed();
        Assert.False(fixture.Consume(original));
        var approved = Assert.IsType<Decision>(fixture.Review(keepLocal: true));
        if (fault == "changed local")
        {
            var local = Assert.IsType<Edition>(approved.Local[0]);
            fixture.ChangeLocal(local with { Name = "Changed local A" });
            Assert.False(fixture.Prepare(approved));
        }
        else
        {
            Assert.True(fixture.Prepare(approved));
            switch (fault)
            {
                case "changed host":
                    fixture.Append(approved.Host[0] with { Name = "Changed Host A", Revision = approved.Host[0].Revision + 1 });
                    break;
                case "changed publication":
                    fixture.ChangeHostPublication(original with { Operation = "different-operation" });
                    break;
                case "changed local catalog":
                    approved = approved with { Scope = approved.Scope with { Catalog = "different-catalog" } };
                    break;
                case "changed snapshot":
                    approved = approved with { Scope = approved.Scope with { Snapshot = "different-snapshot" } };
                    break;
                case "changed recipient":
                    approved = approved with { Scope = approved.Scope with { Recipient = "different-recipient" } };
                    break;
                case "revoked":
                    fixture.Revoke();
                    break;
            }

            if (fault == "forged receipt")
            {
                var completed = Assert.IsType<Receipt>(fixture.Decide(approved));
                var forged = completed with { Accepted = [.. completed.Accepted.Reverse()] };
                Assert.False(fixture.Accept(approved, forged));
            }
            else
            {
                Assert.Null(fixture.Decide(approved));
                Assert.Empty(fixture.Host.Decisions);
                Assert.Equal(0, fixture.Host.ReplacementWrites);
            }
        }
        Assert.Equal(0, fixture.Host.AuthorSlots);
        Assert.Equal(44, fixture.Desktop.Through);
        Assert.NotNull(fixture.Desktop.Held);
        Assert.Null(fixture.Desktop.Receipt);
    }

    private sealed record Authority(string Library, string Agreement, string Snapshot, string Catalog, string Recipient, long Revision);
    private sealed record Occurrence(string Id, string Item, string? Album);
    private sealed record Edition(string Id, int Revision, string Name, Occurrence[] Occurrences);
    private sealed record Change(string? PreviousDigest, Edition Accepted);
    private sealed record Publication(long Position, string Operation, Change[] Changes, string? DecisionDigest = null);
    private sealed record Hold(Authority Scope, Publication Publication, Edition?[] Observed);
    private sealed record Decision(Authority Scope, string Id, string OriginalDigest, long OriginalPosition,
        Edition?[] Local, Edition[] Host, bool KeepLocal);
    private sealed record Receipt(Decision Decision, string DecisionDigest, long Through, Edition[] Accepted);
    private sealed record HostState(Authority Scope, Publication[] Feed, Edition[] Editions, Receipt[] Decisions,
        int AuthorSlots = 0, int ReplacementWrites = 0);
    private sealed record DesktopState(long Through, Edition[] Editions, Hold? Held = null, Decision? Prepared = null,
        Receipt? Receipt = null, Edition[]? HostLineage = null, Publication[]? Received = null);

    private sealed class Replica : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("registered-playlist-recipient-mock-");
        private readonly Authority scope = new("library", "agreement", "snapshot", "catalog", "desktop", 3);
        internal HostState Host => Read<HostState>("host.json");
        internal DesktopState Desktop => Read<DesktopState>("desktop.json");

        internal Publication Seed()
        {
            var beforeA = new Edition("first", 2, "Host Before A", [new("a1", "a", "album-a"), new("a2", "a", null)]);
            var beforeB = new Edition("second", 2, "Host Before B", [new("b1", "b", "album-b")]);
            var first = new Publication(45, "foreign-operation", [new(Digest(beforeA), beforeA with { Revision = 3, Name = "Host A" }),
                new(Digest(beforeB), beforeB with { Revision = 3, Name = "Host B" })]);
            var local = new[] { beforeA with { Name = "Local A" }, beforeB with { Name = "Local B" } };
            Write("host.json", new HostState(scope, [first], [.. first.Changes.Select(change => change.Accepted)], []));
            Write("desktop.json", new DesktopState(44, local));
            return first;
        }

        internal Publication Append(Edition edition)
        {
            var host = Host;
            var incoming = new Publication(host.Feed[^1].Position + 1, $"host-{edition.Id}-{edition.Revision}",
                [new(BeforeDigest(host.Editions, edition.Id), edition)]);
            Write("host.json", host with { Feed = [.. host.Feed, incoming], Editions = Replace(host.Editions, [edition]) });
            return incoming;
        }

        internal void ChangeHostPublication(Publication publication)
        {
            var host = Host;
            Write("host.json", host with { Feed = [.. host.Feed.Select(row => row.Position == publication.Position ? publication : row)] });
        }

        internal void ChangeLocal(Edition edition)
        {
            var desktop = Desktop;
            Write("desktop.json", desktop with { Editions = Replace(desktop.Editions, [edition]) });
        }

        internal void RemoveLocal(string id)
        {
            var desktop = Desktop;
            Write("desktop.json", desktop with { Editions = [.. desktop.Editions.Where(edition => edition.Id != id)] });
        }

        internal void Revoke() => Write("host.json", Host with { Scope = scope with { Revision = scope.Revision + 1 } });

        internal Decision? Review(bool keepLocal)
        {
            var desktop = Desktop;
            var host = Host;
            if (desktop.Held is not { } original || scope != host.Scope ||
                !host.Feed.Any(page => page.Position == original.Publication.Position && Digest(page) == Digest(original.Publication)))
                return null;
            var ids = original.Publication.Changes.Select(change => change.Accepted.Id).ToArray();
            var local = ids.Select(id => desktop.Editions.SingleOrDefault(edition => edition.Id == id)).ToArray();
            if (keepLocal && Array.Exists(local, edition => edition is null))
                return null;
            return new(scope, "recipient-review-decision", Digest(original.Publication), original.Publication.Position,
                local,
                [.. ids.Select(id => host.Editions.Single(edition => edition.Id == id))], keepLocal);
        }

        internal bool Prepare(Decision decision)
        {
            var desktop = Desktop;
            if (Review(decision.KeepLocal) is not { } latest || Digest(latest) != Digest(decision))
                return false;
            Write("desktop.json", desktop with { Prepared = decision });
            return true;
        }

        internal Receipt? Decide(Decision decision)
        {
            var host = Host;
            if (host.Scope != decision.Scope || !host.Feed.Any(page => page.Position == decision.OriginalPosition && Digest(page) == decision.OriginalDigest))
                return null;
            var decisionDigest = Digest(decision);
            if (host.Decisions.FirstOrDefault(receipt => receipt.Decision.Id == decision.Id) is { } previous)
                return previous.DecisionDigest == decisionDigest ? previous : null;
            if (decision.Host.Any(edition => BeforeDigest(host.Editions, edition.Id) != Digest(edition)) ||
                decision.KeepLocal && Array.Exists(decision.Local, edition => edition is null))
                return null;

            var accepted = decision.KeepLocal ? decision.Local.Zip(decision.Host, (local, previous) =>
                local! with { Revision = previous.Revision + 1 }).ToArray() : decision.Host;
            var receipt = new Receipt(decision, decisionDigest, host.Feed[^1].Position + (decision.KeepLocal ? 1 : 0), accepted);
            var replacement = new Publication(receipt.Through, decision.Id, [.. decision.Host.Zip(accepted, (before, after) =>
                new Change(Digest(before), after))], decisionDigest);
            Write("host.json", host with { Decisions = [.. host.Decisions, receipt], Editions = Replace(host.Editions, accepted),
                Feed = decision.KeepLocal ? [.. host.Feed, replacement] : host.Feed, ReplacementWrites = decision.KeepLocal ? 1 : 0 });
            return receipt;
        }

        internal bool Accept(Decision decision, Receipt receipt)
        {
            var desktop = Desktop;
            if (Host.Scope != scope || desktop.Held is null || desktop.Prepared is null || Digest(desktop.Prepared) != Digest(decision) ||
                !Host.Decisions.Any(recorded => Digest(recorded) == Digest(receipt)))
                return false;
            if (desktop.Receipt is { } replay)
                return Digest(replay) == Digest(receipt);
            if (decision.Local.Zip(decision.Host).Any(pair => BeforeDigest(desktop.Editions, pair.Second.Id) !=
                    (pair.First is { } local ? Digest(local) : null)))
                return false;
            Write("desktop.json", desktop with { Editions = Replace(desktop.Editions, receipt.Accepted), Receipt = receipt, HostLineage = [] });
            return receipt.Accepted.All(edition => BeforeDigest(Desktop.Editions, edition.Id) == Digest(edition));
        }

        internal bool Consume(Publication publication)
        {
            var desktop = Desktop;
            if (Host.Scope != scope)
                return false;
            var received = desktop.Received ?? [];
            if (publication.Position <= desktop.Through)
                return received.Any(prior => Digest(prior) == Digest(publication));
            if (publication.Position != desktop.Through + 1 ||
                !Host.Feed.Any(page => Digest(page) == Digest(publication)))
                return false;
            var selected = desktop.Editions;
            var lineage = desktop.HostLineage ?? [];
            var receipt = desktop.Receipt;
            var original = desktop.Held?.Publication;
            if (receipt is null && publication.Changes.Any(change => BeforeDigest(selected, change.Accepted.Id) != change.PreviousDigest))
            {
                var hold = new Hold(scope, publication, [.. publication.Changes.Select(change =>
                    selected.SingleOrDefault(edition => edition.Id == change.Accepted.Id))]);
                Write("desktop.json", desktop with { Held = desktop.Held ?? hold });
                return false;
            }
            if (receipt is { Decision.KeepLocal: true } && publication.Position == receipt.Through && publication.DecisionDigest != receipt.DecisionDigest)
                return false;
            foreach (var change in publication.Changes)
            {
                var id = change.Accepted.Id;
                if (receipt is not null && original is not null && receipt.Accepted.Any(edition => edition.Id == id))
                {
                    if (publication.Position != original.Position && BeforeDigest(lineage, id) != change.PreviousDigest)
                        return false;
                    lineage = Replace(lineage, [change.Accepted]);
                }
                else
                {
                    if (BeforeDigest(selected, id) != change.PreviousDigest)
                        return false;
                    selected = Replace(selected, [change.Accepted]);
                }
            }
            var closes = receipt?.Through == publication.Position;
            if (closes && receipt!.Accepted.Any(edition => BeforeDigest(lineage, edition.Id) != Digest(edition)))
                return false;
            Write("desktop.json", desktop with { Through = publication.Position, Editions = selected, Received = [.. received, publication],
                Held = closes ? null : desktop.Held, HostLineage = closes ? null : lineage });
            return true;
        }

        internal static string Digest<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

        private static string? BeforeDigest(Edition[] source, string id) =>
            source.FirstOrDefault(edition => edition.Id == id) is { } found ? Digest(found) : null;

        private static Edition[] Replace(Edition[] source, Edition[] changes) =>
            [.. source.Where(edition => Array.TrueForAll(changes, change => change.Id != edition.Id)).Concat(changes).OrderBy(edition => edition.Id, StringComparer.Ordinal)];

        private T Read<T>(string name) => JsonSerializer.Deserialize<T>(File.ReadAllBytes(Path.Combine(directory.FullName, name)))!;

        private void Write<T>(string name, T value) =>
            File.WriteAllBytes(Path.Combine(directory.FullName, name), JsonSerializer.SerializeToUtf8Bytes(value));

        public void Dispose() => directory.Delete(recursive: true);
    }
}
