using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

/// <summary>Verifies the observable direct peer discovery and agreement contracts.</summary>
/// <remarks>2026-11-29: Establish independent mock evidence for TEST-PEERSYNC-001,
/// FR-PEERSYNC-001#ac-discovery and FR-PEERSYNC-001#ac-mutual-agreement before production binding.</remarks>
public sealed partial class DirectPeerSyncAcceptanceTests
{
    private static readonly Guid Linux = new("4435dda0-9448-454d-8601-84822dcec1dd");
    private static readonly Guid Windows = new("77d96dae-3f9b-4eac-b7b7-a5b81a8eb430");
    private static readonly Guid WindowsDuplicate = new("bc1ce3d4-4221-444e-91b9-90cf91fc030b");
    private static readonly Guid Library = new("a0ca16ef-9cd3-4b77-b417-ddf7ae552628");
    private static readonly Guid Proposal = new("cdaad058-b847-44bb-99de-3c220e2abce8");
    private const string WindowsAddress = "192.0.2.20";
    private const string UpdatedAddress = "192.0.2.23";

    /// <summary>Verifies opt-in, duplicate names, changes in reachability, and discovery without data access.</summary>
    [Fact]
    public void Discovery_MatchesContract() => VerifyDiscovery(ObserveDiscovery());

    /// <summary>Verifies mutual approval, durable identity, scope rejection, and revocation after reconnect.</summary>
    [Fact]
    public void MutualAgreement_MatchesContract() => VerifyAgreement(ObserveAgreement());

    /// <summary>Checks that the discovery assertions detect bad discovery and authorization responses.</summary>
    [Theory]
    [InlineData("enabled by default")]
    [InlineData("lost duplicate")]
    [InlineData("never discovered")]
    [InlineData("stale endpoint")]
    [InlineData("expired candidate still present")]
    [InlineData("advertisement grants data access")]
    public void DiscoveryRejectsInvalidObservations(string defect)
    {
        var good = ObserveDiscovery();
        var broken = defect switch
        {
            "enabled by default" => good with { AnnouncingBeforeEnable = true },
            "lost duplicate" => good with { LinuxCandidates = [good.LinuxCandidates[0]] },
            "never discovered" => good with { WindowsCandidates = [] },
            "stale endpoint" => good with { Updated = good.Updated with { Address = WindowsAddress } },
            "expired candidate still present" => good with { AfterExpiry = good.LinuxCandidates },
            "advertisement grants data access" => good with { DataAccesses = 1 },
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };

        Assert.ThrowsAny<XunitException>(() => VerifyDiscovery(broken));
    }

    /// <summary>Checks that the agreement assertions reject unauthorized activation and loss of durable decisions.</summary>
    [Theory]
    [InlineData("different scope")]
    [InlineData("one-sided activation")]
    [InlineData("data before agreement")]
    [InlineData("refusal grants access")]
    [InlineData("expired approval grants access")]
    [InlineData("edited terms reuse approval")]
    [InlineData("changed identity grants access")]
    [InlineData("late approval reopens agreement")]
    [InlineData("restart loses peer key")]
    [InlineData("replay creates second agreement")]
    [InlineData("revoked session commits")]
    [InlineData("reconnect grants old permissions")]
    public void AgreementRejectsInvalidObservations(string defect)
    {
        var good = ObserveAgreement();
        var broken = defect switch
        {
            "different scope" => good with { WindowsReview = good.WindowsReview with { ReceiveAudio = false } },
            "one-sided activation" => good with { AfterLocalDecision = Proposal },
            "data before agreement" => good with { RecordWritesBeforeAgreement = 1 },
            "refusal grants access" => good with { Refused = null },
            "expired approval grants access" => good with { Expired = null },
            "edited terms reuse approval" => good with { TermsChanged = null },
            "changed identity grants access" => good with { IdentityChanged = null },
            "late approval reopens agreement" => good with { PastApproval = null },
            "restart loses peer key" => good with { Reopened = good.Reopened with { PeerKey = "new-key" } },
            "replay creates second agreement" => good with { Replay = good.Replay with { Id = Library } },
            "revoked session commits" => good with { AfterRevocation = "written" },
            "reconnect grants old permissions" => good with { AfterReconnect = "available" },
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };

        Assert.ThrowsAny<XunitException>(() => VerifyAgreement(broken));
    }

    private static void VerifyDiscovery(Discovery actual)
    {
        Assert.False(actual.AnnouncingBeforeEnable);
        Assert.True(actual.AnnouncingAfterEnable);
        VerifyInitialCandidates(actual.LinuxCandidates, actual.WindowsCandidates);
        VerifyUpdatedCandidate(actual.Updated);
        VerifyExpiredCandidates(actual.AfterExpiry);
        Assert.Equal(0, actual.DataAccesses);
        Assert.False(actual.AnnouncingAfterDisable);
    }

    private static void VerifyInitialCandidates(IEnumerable<Candidate> linuxCandidates, IEnumerable<Candidate> windowsCandidates)
    {
        Assert.Collection(linuxCandidates.OrderBy(peer => peer.ObservationId),
            peer => Assert.Equal(new Candidate(Windows, "Listening Room", WindowsAddress, false), peer),
            peer => Assert.Equal(new Candidate(WindowsDuplicate, "Listening Room", "192.0.2.21", false), peer));
        Assert.Equal(new Candidate(Linux, "Studio", "192.0.2.18", false), Assert.Single(windowsCandidates));
    }

    private static void VerifyUpdatedCandidate(Candidate updated) =>
        Assert.Equal(new Candidate(Windows, "Listening Room", UpdatedAddress, false), updated);

    private static void VerifyExpiredCandidates(IEnumerable<Candidate> remaining) =>
        Assert.Equal(WindowsDuplicate, Assert.Single(remaining).ObservationId);

    private static void VerifyAgreement(Agreement actual)
    {
        Assert.Equal(new Review(Proposal, Linux, Windows, Library, "terms-01", true, true), actual.LinuxReview);
        Assert.Equal(actual.LinuxReview, actual.WindowsReview);
        Assert.Null(actual.AfterLocalDecision);
        Assert.Equal(0, actual.RecordWritesBeforeAgreement);
        Assert.Equal("refused", actual.Refused);
        Assert.Equal("expired", actual.Expired);
        Assert.Equal("terms-mismatch", actual.TermsChanged);
        Assert.Equal("identity-mismatch", actual.IdentityChanged);
        Assert.Equal("agreement-revoked", actual.PastApproval);
        Assert.Equal(new ActiveAgreement(Proposal, Library, Windows, "windows-key-01", "terms-01"), actual.Activated);
        Assert.Equal(actual.Activated, actual.Reopened);
        Assert.Equal(actual.Activated, actual.Replay);
        Assert.Equal("agreement-revoked", actual.AfterRevocation);
        Assert.Equal("agreement-revoked", actual.AfterReconnect);
    }

    private static Discovery ObserveDiscovery()
    {
        Candidate linux = new(Linux, "Studio", "192.0.2.18", false);
        Candidate windows = new(Windows, "Listening Room", WindowsAddress, false);
        Candidate duplicate = new(WindowsDuplicate, "Listening Room", "192.0.2.21", false);
        Candidate addressChanged = windows with { Address = UpdatedAddress };
        var peer = new ScriptedPeer(
            new("Read discovery state", false), new("Enable discovery", true), new("Browse from Linux", new[] { windows, duplicate }),
            new("Browse from Windows", new[] { linux }), new("Observe the Windows address change", addressChanged),
            new("Expire the first Windows observation", new[] { duplicate }), new("Try record reads and writes without agreement", 0),
            new("Disable discovery", false));
        return new(peer.Apply<bool>("Read discovery state"), peer.Apply<bool>("Enable discovery"),
            peer.Apply<Candidate[]>("Browse from Linux"), peer.Apply<Candidate[]>("Browse from Windows"),
            peer.Apply<Candidate>("Observe the Windows address change"), peer.Apply<Candidate[]>("Expire the first Windows observation"),
            peer.Apply<int>("Try record reads and writes without agreement"), peer.Apply<bool>("Disable discovery"));
    }

    private static Agreement ObserveAgreement()
    {
        Review initiator = new(Proposal, Linux, Windows, Library, "terms-01", true, true);
        Review responder = new(Proposal, Linux, Windows, Library, "terms-01", true, true);
        ActiveAgreement persisted = new(Proposal, Library, Windows, "windows-key-01", "terms-01");
        var peer = new ScriptedPeer(
            new("Review from Linux", initiator), new("Review from Windows", responder), new("Approve on Linux only", null),
            new("Attempt early record write", 0), new("Approve a refused proposal", "refused"), new("Approve an expired proposal", "expired"),
            new("Approve with the previous terms", "terms-mismatch"), new("Approve from another identity", "identity-mismatch"),
            new("Approve matching terms on Windows", persisted), new("Restart Linux and read agreement", persisted with { }),
            new("Retry the accepted approval", persisted with { }), new("Attempt write on revoked session", "agreement-revoked"),
            new("Reconnect and retry write", "agreement-revoked"), new("Replay approval after revocation", "agreement-revoked"));
        var linuxReview = peer.Apply<Review>("Review from Linux");
        var windowsReview = peer.Apply<Review>("Review from Windows");
        var afterLocalDecision = peer.Apply<Guid?>("Approve on Linux only");
        var earlyEffects = peer.Apply<int>("Attempt early record write");
        var refused = peer.Apply<string>("Approve a refused proposal");
        var expired = peer.Apply<string>("Approve an expired proposal");
        var termsChanged = peer.Apply<string>("Approve with the previous terms");
        var identityChanged = peer.Apply<string>("Approve from another identity");
        var activated = peer.Apply<ActiveAgreement>("Approve matching terms on Windows");
        var reopened = peer.Apply<ActiveAgreement>("Restart Linux and read agreement");
        var replay = peer.Apply<ActiveAgreement>("Retry the accepted approval");
        var revokedWrite = peer.Apply<string>("Attempt write on revoked session");
        var reconnectedWrite = peer.Apply<string>("Reconnect and retry write");
        var lateApproval = peer.Apply<string>("Replay approval after revocation");
        return new(linuxReview, windowsReview, afterLocalDecision, earlyEffects, refused, expired, termsChanged, identityChanged,
            lateApproval, activated, reopened, replay, revokedWrite, reconnectedWrite);
    }

    /// <summary>Records the independent discovery result at each lifecycle transition.</summary>
    private sealed record Discovery(bool AnnouncingBeforeEnable, bool AnnouncingAfterEnable, Candidate[] LinuxCandidates,
        Candidate[] WindowsCandidates, Candidate Updated, Candidate[] AfterExpiry, int DataAccesses, bool AnnouncingAfterDisable);

    /// <summary>Records untrusted browse metadata.</summary>
    private sealed record Candidate(Guid ObservationId, string Name, string Address, bool GrantsAccess);

    /// <summary>Records both copies of the proposal and status across activation, retry and revocation.</summary>
    private sealed record Agreement(Review LinuxReview, Review WindowsReview, Guid? AfterLocalDecision,
        int RecordWritesBeforeAgreement, string? Refused, string? Expired, string? TermsChanged, string? IdentityChanged,
        string? PastApproval, ActiveAgreement Activated, ActiveAgreement Reopened, ActiveAgreement Replay,
        string AfterRevocation, string AfterReconnect);

    /// <summary>Captures the identity pair and local operator-visible terms.</summary>
    private sealed record Review(Guid Id, Guid Initiator, Guid Responder, Guid LibraryId, string Digest, bool ExchangeRecords, bool ReceiveAudio);

    /// <summary>Captures the durable agreement identity, authenticated peer key and scope.</summary>
    private sealed record ActiveAgreement(Guid Id, Guid LibraryId, Guid PeerId, string PeerKey, string Digest);

    /// <summary>Provides replies for the expected request sequence without loading production discovery or storage.</summary>
    private sealed class ScriptedPeer(params Reply[] replies)
    {
        private readonly Queue<Reply> replies = new(replies);

        internal T Apply<T>(string request)
        {
            var reply = replies.Dequeue();
            Assert.Equal(reply.Request, request);
            return reply.Value is null ? default! : Assert.IsType<T>(reply.Value);
        }
    }

    /// <summary>Binds the scripted result to the request that must have produced it.</summary>
    private sealed record Reply(string Request, object? Value);
}
