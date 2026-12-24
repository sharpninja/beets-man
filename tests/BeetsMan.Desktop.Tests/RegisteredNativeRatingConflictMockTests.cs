using System.Text.Json;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

/// <summary>Models the independent owner effects of a reviewable Registered rating competition before binding production handlers.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation and TEST-LIBRARYREPLICA-001#ac-mock-then-bind preserve absent, cleared and rated values through a durable scoped choice.</remarks>
public sealed class RegisteredNativeRatingConflictMockTests
{
    [Theory]
    [InlineData(true, false, false, null)]
    [InlineData(true, false, true, null)]
    [InlineData(false, false, true, null)]
    [InlineData(false, true, false, null)]
    [InlineData(false, true, true, null)]
    [InlineData(false, true, true, "collapse absence")]
    [InlineData(true, false, false, "inherit an apply acknowledgment")]
    [InlineData(true, false, true, "skip an unrelated author position")]
    [InlineData(true, false, true, "reuse stale authority")]
    [InlineData(true, false, true, "duplicate verified replacement")]
    [InlineData(false, false, true, "advance before recipient verification")]
    public void HeldRegisteredRatingsOnlySettleTheirExactReviewedOwners(bool authored, bool missing, bool keepLocal, string? fault)
    {
        using var fixture = new RatingConflictFixture();
        const long heldHostPosition = 44;
        var local = new RatingEdition(missing ? null : new AcceptedRating(null, 42), 42);
        var host = new RatingEdition(new(5, 85), 85);
        var held = new RatingHold("library-a", "registered-native-agreement", "approved-snapshot", "local-catalog", "desktop-left", "track-1",
            heldHostPosition, authored ? "local-first" : null, authored ? 1 : null, "host-foreign", local, host);
        var approved = new RatingChoice("explicit-choice", held, keepLocal);
        fixture.Seed(local, host, previousHostPosition: 43, previousAuthorPosition: 0);
        fixture.Hold(held);
        var retained = fixture.Reopen();
        Assert.Equal(held, retained.Local.Held);
        Assert.Equal((host, local, 43L, 0L), (retained.Host.Value, retained.Local.Value, retained.Local.Through, retained.Host.AuthorThrough));
        Assert.Null(retained.Host.Proof);
        Assert.Null(retained.Local.Proof);

        fixture.AdvanceConsent();
        var refused = fixture.ApplyOnHost(approved, expectedConsent: 6, fault);
        fixture.RestoreConsent();
        fixture.Prepare(approved);
        var settled = Assert.IsType<RatingSettlement>(fixture.ApplyOnHost(approved, expectedConsent: 6, fault));
        var afterLostReply = fixture.Reopen();
        var reissue = fixture.ApplyOnHost(approved, expectedConsent: 6, fault);
        Assert.NotNull(reissue);
        fixture.AcceptHostReceipt(approved, reissue!);
        var finished = fixture.Reopen();

        void Verify()
        {
            Assert.True(refused is null, "A revoked or changed scope must not settle the original slot.");
            Assert.True(afterLostReply.Local.Through == 43 && afterLostReply.Local.Proof is null && afterLostReply.Local.Value == local,
                "Recipient progress requires its independent owning verification.");
            Assert.True(settled == reissue && finished.Host.Writes == (keepLocal ? 1 : 0) && finished.Host.Through == (keepLocal ? 45 : 44),
                "An approved choice emits at most one actual Host replacement after restart.");
            var expectedValue = keepLocal ? local.Accepted is { } clear ? new AcceptedRating(clear.Stars, 86) : null : host.Accepted;
            Assert.True(finished.Host.Value.Accepted == expectedValue && finished.Local.Value.Accepted == expectedValue,
                "An absent rating is distinct from an independently accepted clear.");
            Assert.True(finished.Host.AuthorThrough == (authored ? 1 : 0) && finished.Host.NextOtherAuthor == 2,
                "A decision cannot skip an unrelated author position.");
            Assert.True(finished.Local.Through == heldHostPosition && finished.Local.Proof == settled && !finished.Host.OriginalApplyAcknowledged,
                "A settlement cannot invent an original apply acknowledgment.");
        }

        var expectedFailure = fault switch
        {
            "collapse absence" => "An absent rating is distinct",
            "inherit an apply acknowledgment" => "cannot invent an original apply acknowledgment",
            "skip an unrelated author position" => "cannot skip an unrelated author position",
            "reuse stale authority" => "revoked or changed scope",
            "duplicate verified replacement" => "at most one actual Host replacement",
            "advance before recipient verification" => "requires its independent owning verification",
            _ => null
        };
        if (expectedFailure is null) Verify();
        else Assert.Contains(expectedFailure, Assert.ThrowsAny<XunitException>(Verify).Message, StringComparison.Ordinal);
    }

    private sealed record AcceptedRating(int? Stars, long Revision);
    private sealed record RatingEdition(AcceptedRating? Accepted, long ItemRevision);
    private sealed record RatingHold(string Library, string Agreement, string Snapshot, string LocalCatalog, string Recipient, string Track,
        long HostPosition, string? AuthorOperation, long? AuthorPosition, string HostOperation, RatingEdition Local, RatingEdition Host);
    private sealed record RatingChoice(string Id, RatingHold Held, bool KeepLocal);
    private sealed record RatingSettlement(RatingChoice Choice, RatingEdition OwnerReadback, long HostPosition);
    private sealed record HostOwner(RatingEdition Value, long Through, long AuthorThrough, long NextOtherAuthor, int Writes, int Consent,
        bool OriginalApplyAcknowledged = false, RatingSettlement? Proof = null);
    private sealed record RecipientOwner(RatingEdition Value, long Through, RatingHold? Held = null, RatingChoice? Approval = null, RatingSettlement? Proof = null);

    private sealed class RatingConflictFixture : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("beets-registered-rating-mock-");
        private string HostState => Path.Combine(directory.FullName, "host.json");
        private string ClientState => Path.Combine(directory.FullName, "recipient.json");

        internal void Seed(RatingEdition local, RatingEdition host, long previousHostPosition, long previousAuthorPosition)
        {
            Write(HostState, new HostOwner(host, previousHostPosition + 1, previousAuthorPosition, 2, 0, 6));
            Write(ClientState, new RecipientOwner(local, previousHostPosition));
        }

        internal (HostOwner Host, RecipientOwner Local) Reopen() => (Read<HostOwner>(HostState), Read<RecipientOwner>(ClientState));

        internal void Hold(RatingHold expected)
        {
            var (host, local) = Reopen();
            Assert.Equal(expected.Host, host.Value);
            Assert.Equal(local.Through + 1, expected.HostPosition);
            Assert.NotEqual(expected.Host.Accepted, local.Value.Accepted);
            Write(ClientState, local with { Held = expected });
        }

        internal void Prepare(RatingChoice approved)
        {
            var (_, local) = Reopen();
            Assert.Equal(local.Held, approved.Held);
            Assert.Equal(local.Value, approved.Held.Local);
            Write(ClientState, local with { Approval = approved });
        }

        internal void AdvanceConsent() => Write(HostState, Read<HostOwner>(HostState) with { Consent = 7 });
        internal void RestoreConsent() => Write(HostState, Read<HostOwner>(HostState) with { Consent = 6 });

        internal RatingSettlement? ApplyOnHost(RatingChoice request, int expectedConsent, string? fault)
        {
            var (host, local) = Reopen();
            if (fault == "reuse stale authority" && host.Consent != expectedConsent)
                return new RatingSettlement(request, host.Value, host.Through);
            if (host.Consent != expectedConsent || local.Approval != request)
                return null;
            if (host.Proof is { } prior && fault != "duplicate verified replacement")
                return prior.Choice == request ? prior : null;
            if (host.Proof is null && (host.Value != request.Held.Host || host.Through != request.Held.HostPosition ||
                request.Held.AuthorPosition is { } author && author != host.AuthorThrough + 1))
                return null;
            var chosen = ChosenOwner(request, host, fault);
            var proof = new RatingSettlement(request, chosen, host.Through + (request.KeepLocal ? 1 : 0));
            Write(HostState, host with
            {
                Value = chosen, Through = proof.HostPosition, Writes = host.Writes + (request.KeepLocal ? 1 : 0),
                AuthorThrough = fault == "skip an unrelated author position" ? 2 : request.Held.AuthorPosition ?? host.AuthorThrough,
                OriginalApplyAcknowledged = fault == "inherit an apply acknowledgment", Proof = proof
            });
            if (fault == "advance before recipient verification")
                Write(ClientState, local with { Through = request.Held.HostPosition });
            return proof;
        }

        private static RatingEdition ChosenOwner(RatingChoice request, HostOwner host, string? fault)
        {
            if (!request.KeepLocal) return host.Value;
            var accepted = request.Held.Local.Accepted;
            var revision = host.Value.ItemRevision + 1;
            return new(accepted is not null || fault == "collapse absence" ? new(accepted?.Stars, revision) : null, revision);
        }

        internal void AcceptHostReceipt(RatingChoice request, RatingSettlement proof)
        {
            var (host, local) = Reopen();
            Assert.Equal(request, local.Approval);
            Assert.Equal(request.Held.Local, local.Value);
            Assert.Equal(proof, host.Proof);
            Assert.Equal(proof.OwnerReadback, host.Value);
            Write(ClientState, local with { Through = request.Held.HostPosition, Value = proof.OwnerReadback, Proof = proof });
        }

        public void Dispose() => directory.Delete(recursive: true);

        private static T Read<T>(string path) => JsonSerializer.Deserialize<T>(File.ReadAllText(path))!;
        private static void Write<T>(string path, T value) => File.WriteAllText(path, JsonSerializer.Serialize(value));
    }
}
