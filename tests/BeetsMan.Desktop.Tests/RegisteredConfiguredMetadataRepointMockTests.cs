using System.Security.Cryptography;
using System.Text.Json;
using Xunit;
using static BeetsMan.Testing.RegisteredConfiguredMetadataRepointAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Exercises configured Item publication without using production adapters or an audio file operation.</summary>
/// <remarks>2026-12-05: TEST-NATIVELIBRARY-001 and TEST-LIBRARYREPLICA-001 mock-first coverage distinguishes transferring verified metadata from applying author configuration on another catalog.</remarks>
public sealed class RegisteredConfiguredMetadataRepointMockTests
{
    private const string Previous = "old/31.flac";
    private const string Reviewed = "approved/31.flac";
    private const string Inherited = "album/31.flac";
    private static readonly Position Start = new(4, 17, 17);
    private static readonly Position Complete = new(5, 18, 18);

    [Theory]
    [InlineData("override", Reviewed)]
    [InlineData("inherited", Inherited)]
    [InlineData(null, Previous)]
    public void AppliesExactAcceptedEditionAcrossDifferentDestinationSettings(string? configured, string expectedPath)
    {
        var fixture = new Replica(configured, expectedPath);
        Assert.NotEqual(fixture.Host.PathRule, fixture.Recipient.PathRule);
        var original = fixture.InitialPublication;
        var hostBefore = fixture.Host.Observe();
        var recipientBefore = fixture.Recipient.Observe();

        var published = Assert.IsType<Proof>(fixture.Open().Publish(original));
        Assert.Equal(new(5, 18, 17), fixture.Positions);
        Assert.Equal((1, 0), (fixture.Host.Writes, fixture.Recipient.Writes));
        var accepted = Assert.IsType<Proof>(fixture.Open().Receive(published));
        Assert.Equal(published, fixture.Open().Publish(original));
        Assert.Equal(accepted, fixture.Open().Receive(published));

        Assert.Equal(expectedPath, accepted.Accepted.Path);
        Assert.Equal("Reviewed native title", accepted.Accepted.Title);
        ReplicatesOnce(original.Readback, published, accepted, hostBefore, fixture.Host.Observe(),
            recipientBefore, fixture.Recipient.Observe(), fixture.Positions, Complete);
        Assert.Single(fixture.Host.Positions);
        Assert.Single(fixture.Recipient.Positions);
    }

    [Theory]
    [InlineData("ordinary repoint")]
    [InlineData("unapproved source")]
    [InlineData("changed digest")]
    [InlineData("changed operation")]
    [InlineData("changed stable Item")]
    [InlineData("changed Album context")]
    [InlineData("changed accepted path")]
    [InlineData("changed accepted title")]
    [InlineData("other actor")]
    [InlineData("other snapshot")]
    [InlineData("other agreement")]
    [InlineData("changed approval scope")]
    [InlineData("revoked")]
    [InlineData("invalid path")]
    [InlineData("file operation")]
    public void InvalidSourceNeverChangesEitherOwnerOrPosition(string fault)
    {
        var fixture = new Replica(fault == "ordinary repoint" ? null : "override",
            fault == "invalid path" ? "../escaped.flac" : Reviewed, fileEffect: fault == "file operation");
        var publication = fixture.InitialPublication;
        publication = fault switch
        {
            "unapproved source" => publication,
            "changed digest" => publication with { Readback = publication.Readback with { AuthorApproval = new string('A', 64) } },
            "changed operation" => publication with { Readback = publication.Readback with { Operation = Guid.NewGuid() } },
            "changed stable Item" => publication.ChangeReadback(item => item with { StableItem = Guid.NewGuid() }),
            "changed Album context" => publication.ChangeReadback(item => item with { StableAlbum = Guid.NewGuid() }),
            "changed accepted path" => publication.ChangeReadback(item => item with { Path = "alternate/31.flac" }),
            "changed accepted title" => publication.ChangeReadback(item => item with { Title = "Another title" }),
            "other actor" => publication with { AuthenticatedAuthor = Guid.NewGuid() },
            "other snapshot" => publication with { Scope = publication.Scope with { Snapshot = Guid.NewGuid() } },
            "other agreement" => publication with { Scope = publication.Scope with { Agreement = Guid.NewGuid() } },
            "changed approval scope" => publication with { Scope = publication.Scope with { ApprovalRevision = 4 } },
            _ => publication
        };
        if (fault == "unapproved source")
            fixture.AuthorReceipts.Clear();
        fixture.ActiveEnrollment = fault != "revoked";
        var host = fixture.Host.Observe();
        var recipient = fixture.Recipient.Observe();

        Assert.Null(fixture.Open().Publish(publication));
        PreservesOwner(host, fixture.Host.Observe());
        PreservesOwner(recipient, fixture.Recipient.Observe());
        PreservesPositions(Start, fixture.Positions);
        Assert.Empty(fixture.Host.Positions);
        Assert.Empty(fixture.Recipient.Positions);
    }

    [Theory]
    [InlineData(true, Previous)]
    [InlineData(true, Reviewed)]
    [InlineData(false, Previous)]
    [InlineData(false, Reviewed)]
    public void HoldsIfEitherReceivingPathOwnsBytes(bool atHost, string occupiedPath)
    {
        var fixture = new Replica("override", Reviewed);
        var destination = atHost ? fixture.Host : fixture.Recipient;
        destination.Media[occupiedPath] = [8, 3, 7];
        var before = destination.Observe();
        var published = fixture.Open().Publish(fixture.InitialPublication);
        if (atHost)
            Assert.Null(published);
        else
            Assert.Null(fixture.Open().Receive(Assert.IsType<Proof>(published)));

        PreservesOwner(before, destination.Observe());
        PreservesPositions(atHost ? Start : new(5, 18, 17), fixture.Positions);
        Assert.Empty(destination.Positions);
        Assert.Equal([8, 3, 7], destination.Media[occupiedPath]);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public void ReopenRequiresTheExactOwningMarkerBeforeAcknowledging(bool atHost, bool retainMarker)
    {
        var fixture = new Replica("inherited", Inherited);
        var hostBefore = fixture.Host.Observe();
        var recipientBefore = fixture.Recipient.Observe();
        var destination = atHost ? fixture.Host : fixture.Recipient;
        destination.LoseReply = true;
        destination.RetainMarker = retainMarker;
        var host = fixture.Open().Publish(fixture.InitialPublication);
        if (atHost)
            Assert.Null(host);
        else
            Assert.Null(fixture.Open().Receive(Assert.IsType<Proof>(host)));
        var interrupted = atHost ? Start : new Position(5, 18, 17);
        Assert.Equal(interrupted, fixture.Positions);
        Assert.Equal(1, destination.Writes);
        Assert.Empty(destination.Positions);

        host = fixture.Open().Publish(fixture.InitialPublication);
        var recipient = host is null ? null : fixture.Open().Receive(host);
        if (retainMarker)
        {
            ReplicatesOnce(fixture.InitialPublication.Readback, Assert.IsType<Proof>(host), Assert.IsType<Proof>(recipient),
                hostBefore, fixture.Host.Observe(), recipientBefore, fixture.Recipient.Observe(), fixture.Positions, Complete);
        }
        else
        {
            Assert.Null(recipient);
            PreservesPositions(interrupted, fixture.Positions);
            Assert.Empty(destination.Positions);
        }
        Assert.Equal(1, destination.Writes);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public void AReusedNumericKeyOrChangedBeforeValueDoesNotAuthorizeRepoint(bool atHost, bool sameVisibleValues)
    {
        var fixture = new Replica("override", Reviewed);
        var destination = atHost ? fixture.Host : fixture.Recipient;
        destination.Current = sameVisibleValues ? destination.Current with { NativeIdentity = "replacement" } :
            destination.Current with { Title = "Changed locally" };
        var before = destination.Observe();
        var published = fixture.Open().Publish(fixture.InitialPublication);
        if (atHost)
            Assert.Null(published);
        else
            Assert.Null(fixture.Open().Receive(Assert.IsType<Proof>(published)));

        PreservesOwner(before, destination.Observe());
        PreservesPositions(atHost ? Start : new(5, 18, 17), fixture.Positions);
    }

    [Theory]
    [InlineData("path")]
    [InlineData("title")]
    [InlineData("operation")]
    public void RejectsASubstitutedHostPublicationBeforeChangingRecipient(string value)
    {
        var fixture = new Replica("override", Reviewed);
        var published = Assert.IsType<Proof>(fixture.Open().Publish(fixture.InitialPublication));
        var wrong = value switch
        {
            "path" => published with { Accepted = published.Accepted with { Path = "substitute/31.flac" } },
            "title" => published with { Accepted = published.Accepted with { Title = "Substituted title" } },
            _ => published with { Operation = Guid.NewGuid() }
        };
        var before = fixture.Recipient.Observe();
        Assert.Null(fixture.Open().Receive(wrong));
        PreservesOwner(before, fixture.Recipient.Observe());
        PreservesPositions(new(5, 18, 17), fixture.Positions);
    }

    [Fact]
    public void ReusesTheOriginalHostPublicationAfterTransportLosesItsReceipt()
    {
        var fixture = new Replica("override", Reviewed) { LoseHostReceipt = true };
        var hostBefore = fixture.Host.Observe();
        var recipientBefore = fixture.Recipient.Observe();
        Assert.Null(fixture.Open().Publish(fixture.InitialPublication));
        PreservesPositions(new(4, 18, 17), fixture.Positions);
        Assert.Single(fixture.Host.Positions);
        var original = fixture.Host.Positions[18];
        var replayed = Assert.IsType<Proof>(fixture.Open().Publish(fixture.InitialPublication));
        Assert.Equal(original, replayed);
        var recipient = Assert.IsType<Proof>(fixture.Open().Receive(replayed));
        ReplicatesOnce(fixture.InitialPublication.Readback, replayed, recipient, hostBefore, fixture.Host.Observe(),
            recipientBefore, fixture.Recipient.Observe(), fixture.Positions, Complete);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SharedAssertionsDetectTheReceiverReevaluatingItsOwnConfiguration(bool atHost)
    {
        var fixture = new Replica("override", Reviewed);
        var hostBefore = fixture.Host.Observe();
        var recipientBefore = fixture.Recipient.Observe();
        var destination = atHost ? fixture.Host : fixture.Recipient;
        destination.ReevaluateConfiguration = true;
        var publication = Assert.IsType<Proof>(fixture.Open().Publish(fixture.InitialPublication));
        var recipient = Assert.IsType<Proof>(fixture.Open().Receive(publication));
        Assert.Equal(1, destination.ConfigurationEvaluations);
        Assert.NotEqual(Reviewed, destination.Current.Path);
        var rejection = Record.Exception(() => ReplicatesOnce(fixture.InitialPublication.Readback, publication, recipient,
            hostBefore, fixture.Host.Observe(), recipientBefore, fixture.Recipient.Observe(), fixture.Positions, Complete));
        Assert.IsAssignableFrom<Xunit.Sdk.XunitException>(rejection);
    }

    private sealed record Enrollment(Guid Library, Guid Agreement, Guid Snapshot, Guid Author, long ApprovalRevision);
    private sealed record Approved(Guid Operation, Enrollment Scope, Item Before, Item Proposed, string? Configuration,
        bool PhysicalEffect, long AuthorPosition);
    private sealed record Publication(Enrollment Scope, Guid AuthenticatedAuthor, Approved Intent, Proof Readback)
    {
        internal Publication ChangeReadback(Func<Item, Item> transform) =>
            this with { Readback = Readback with { Accepted = transform(Readback.Accepted) } };
    }

    private sealed class Replica
    {
        private readonly Enrollment active = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 3);
        internal Destination Host { get; }
        internal Destination Recipient { get; }
        internal Publication InitialPublication { get; }
        internal Dictionary<Guid, Proof> AuthorReceipts { get; } = [];
        internal bool ActiveEnrollment { get; set; } = true;
        internal bool LoseHostReceipt { get; set; }
        internal Position Positions { get; set; } = Start;
        internal Replica(string? configured, string path, bool fileEffect = false)
        {
            var author = new Item(Guid.NewGuid(), Guid.NewGuid(), 31, "author-birth", "Before", Previous);
            var proposed = author with { Title = "Reviewed native title", Path = path };
            var intended = new Approved(Guid.NewGuid(), active, author, proposed, configured, fileEffect, 5);
            InitialPublication = new(active, active.Author, intended, new(intended.Operation, Digest(intended), proposed));
            AuthorReceipts.Add(intended.Operation, InitialPublication.Readback);
            Host = new(author with { NativeKey = 131, NativeIdentity = "host-birth" }, "host/$title");
            Recipient = new(author with { NativeKey = 231, NativeIdentity = "recipient-birth" }, "recipient/$album");
        }
        internal Exchange Open() => new(this, active);
    }

    private sealed class Exchange(Replica state, Enrollment active)
    {
        internal Proof? Publish(Publication publication)
        {
            var intent = publication.Intent;
            var repoint = intent.Before.Path != intent.Proposed.Path;
            if (!state.ActiveEnrollment || publication.Scope != active || intent.Scope != active || publication.AuthenticatedAuthor != active.Author ||
                !state.AuthorReceipts.TryGetValue(intent.Operation, out var independent) || independent != publication.Readback ||
                publication.Readback.Operation != intent.Operation || publication.Readback.AuthorApproval != Digest(intent) ||
                publication.Readback.Accepted != intent.Proposed || intent.PhysicalEffect ||
                repoint && (intent.Configuration is null || !SafePath(intent.Before.Path) || !SafePath(intent.Proposed.Path)))
                return null;
            if (state.Host.Positions.TryGetValue(18, out var authorship))
            {
                if (authorship.AuthorApproval != publication.Readback.AuthorApproval)
                    return null;
                state.Positions = state.Positions with { AuthorAcknowledged = 5 };
                return authorship;
            }
            if (intent.AuthorPosition != state.Positions.AuthorAcknowledged + 1)
                return null;

            var result = state.Host.Apply(intent.Before, publication.Readback);
            if (result is not null)
            {
                state.Host.Positions.Add(18, result);
                state.Positions = state.Positions with { HostPublication = 18 };
                if (state.LoseHostReceipt)
                {
                    state.LoseHostReceipt = false;
                    return null;
                }
                state.Positions = state.Positions with { AuthorAcknowledged = 5 };
            }
            return result;
        }

        internal Proof? Receive(Proof publication)
        {
            if (!state.ActiveEnrollment || !state.Host.Positions.TryGetValue(18, out var authored) || publication != authored)
                return null;
            if (state.Recipient.Positions.TryGetValue(18, out var accepted))
                return accepted;
            if (state.Positions.RecipientCursor != 17)
                return null;
            var applied = state.Recipient.Apply(state.InitialPublication.Intent.Before, authored);
            if (applied is not null)
            {
                state.Recipient.Positions.Add(18, applied);
                state.Positions = state.Positions with { RecipientCursor = 18 };
            }
            return applied;
        }

        private static bool SafePath(string path) => !Path.IsPathRooted(path) &&
            path.Split('/').All(segment => segment.Length != 0 && segment is not "." and not ".." && !segment.Contains('\\'));
    }

    private sealed class Destination(Item original, string rule)
    {
        private readonly Item initial = original;
        private readonly Dictionary<Guid, Proof> markers = [];
        internal string PathRule { get; } = rule;
        internal Item Current { get; set; } = original;
        internal int Writes { get; private set; }
        internal int ConfigurationEvaluations { get; private set; }
        internal bool ReevaluateConfiguration { get; set; }
        internal bool LoseReply { get; set; }
        internal bool RetainMarker { get; set; } = true;
        internal Dictionary<long, Proof> Positions { get; } = [];
        internal Dictionary<string, byte[]> Media { get; } = new(StringComparer.Ordinal) { ["unrelated.flac"] = [1, 2, 3] };
        internal Owner Observe() => new(Current, Writes, ConfigurationEvaluations,
            [.. Media.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => $"{pair.Key}:{Convert.ToHexString(SHA256.HashData(pair.Value))}")]);

        internal Proof? Apply(Item before, Proof source)
        {
            if (markers.TryGetValue(source.Operation, out var prior))
                return prior.AuthorApproval == source.AuthorApproval && prior.Accepted == Current ? prior : null;
            if (Current != (before with { NativeKey = initial.NativeKey, NativeIdentity = initial.NativeIdentity }) ||
                before.Path != source.Accepted.Path && (Media.ContainsKey(before.Path) || Media.ContainsKey(source.Accepted.Path)))
                return null;

            var accepted = source.Accepted;
            if (ReevaluateConfiguration)
            {
                ConfigurationEvaluations++;
                accepted = accepted with { Path = $"{PathRule}/recomputed.flac" };
            }
            Current = accepted with { NativeKey = initial.NativeKey, NativeIdentity = initial.NativeIdentity };
            Writes++;
            var read = source with { Accepted = Current };
            if (RetainMarker)
                markers.Add(source.Operation, read);
            if (!LoseReply)
                return read;
            LoseReply = false;
            return null;
        }
    }

    private static string Digest(Approved approved) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(approved)));
}
