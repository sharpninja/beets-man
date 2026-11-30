using System.Security.Cryptography;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.Persistence;
using LiteDB;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Exercises persisted direct peer consent across real desktop database lifetimes.</summary>
/// <remarks>2026-11-29: Bind durable agreement and rollback for FR-PEERSYNC-001#ac-mutual-agreement and TR-PEERSYNC-ARCH-001#ac-scoped-effects.</remarks>
public sealed partial class DirectPeerAgreementPersistenceTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("beets-direct-peer-");
    private readonly CancellationToken token = TestContext.Current.CancellationToken;

    /// <summary>Reopens one-sided consent, then a reciprocal agreement, then revocation at their exact revisions.</summary>
    [Fact]
    public async Task SignedDecisionsAndRevocationSurviveDesktopRestart()
    {
        using var peers = new PeerFixture();
        var path = Path.Combine(directory.FullName, "desktop.db");
        var proposal = peers.Transcript.ProposalId;
        using (var store = LiteDbDesktopPlaylistStore.Open(path, allowCreate: true))
        {
            var journal = new DirectPeerAgreementJournal(store, peers.Clock);
            var opened = Accepted(await journal.OpenAsync(peers.Transcript, peers.Initiator, peers.Responder, token));
            var first = Accepted(await journal.RecordAsync(proposal, peers.Initiator, peers.SignInitiator(DirectPeerProofKind.Approve), opened.Revision, token));
            Assert.False(first.IsActive);
            Assert.Equal(2, first.Revision);
        }

        using (var store = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false))
        {
            var journal = new DirectPeerAgreementJournal(store, peers.Clock);
            var pending = await ReadAsync(journal, proposal);
            Assert.True(pending.Describe(peers.Initiator.InstanceId, peers.Clock.GetUtcNow()).Review.LocallyApproved);
            Assert.False(pending.IsActive);
            var proof = peers.SignResponder(DirectPeerProofKind.Approve);
            Assert.IsType<Outcome<DirectPeerAgreementState>.Conflict>(await journal.RecordAsync(proposal, peers.Responder, proof, 1, token));
            var active = Accepted(await journal.RecordAsync(proposal, peers.Responder, proof, pending.Revision, token));
            Assert.True(active.IsActive);
            Assert.Equal(3, active.Revision);
        }

        peers.Clock.UtcNow = peers.Transcript.ExpiresAtUtc.AddMinutes(1);
        using (var store = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false))
        {
            var journal = new DirectPeerAgreementJournal(store, peers.Clock);
            var active = await ReadAsync(journal, proposal);
            Assert.True(active.AllowsPeer(proposal, peers.Initiator, peers.Responder, peers.Digest));
            var revoked = Accepted(await journal.RecordAsync(proposal, peers.Responder, peers.SignResponder(DirectPeerProofKind.Revoke), active.Revision, token));
            Assert.False(revoked.IsActive);
            Assert.Equal(4, revoked.Revision);
        }

        using (var store = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false))
        {
            var journal = new DirectPeerAgreementJournal(store, peers.Clock);
            var revoked = await ReadAsync(journal, proposal);
            Assert.NotNull(revoked.Revocation);
            Assert.False(revoked.AllowsPeer(proposal, peers.Initiator, peers.Responder, peers.Digest));
            var replay = await journal.RecordAsync(proposal, peers.Responder, peers.SignResponder(DirectPeerProofKind.Approve), null, token);
            Assert.Equal("agreement-revoked", Assert.Single(Assert.IsType<Outcome<DirectPeerAgreementState>.Invalid>(replay).Issues).Code);
        }
    }

    /// <summary>Forces a transaction rejection after both collection writes and verifies neither effect remains.</summary>
    [Fact]
    public async Task AgreementPublicationRollsBackWithItsDecisions()
    {
        using var peers = new PeerFixture();
        var path = Path.Combine(directory.FullName, "desktop.db");
        using (var store = LiteDbDesktopPlaylistStore.Open(path, allowCreate: true))
        {
            var journal = new DirectPeerAgreementJournal(store, peers.Clock);
            var opened = Accepted(await journal.OpenAsync(peers.Transcript, peers.Initiator, peers.Responder, token));
            var oneSided = Accepted(opened.Apply(peers.Initiator, peers.SignInitiator(DirectPeerProofKind.Approve), peers.Clock.GetUtcNow()));
            var approved = Accepted(oneSided.Apply(peers.Responder, peers.SignResponder(DirectPeerProofKind.Approve), peers.Clock.GetUtcNow()));
            var responderFirst = Accepted(opened.Apply(peers.Responder, peers.SignResponder(DirectPeerProofKind.Approve), peers.Clock.GetUtcNow()));
            var replacement = Accepted(responderFirst.Apply(peers.Initiator, peers.SignInitiator(DirectPeerProofKind.Refuse), peers.Clock.GetUtcNow()));
            var writes = (IWriteUnitOfWork<IDirectPeerAgreementRepository>)store;
            var failed = await writes.ExecuteAsync<bool>(repository =>
            {
                Assert.True(repository.TrySave(oneSided));
                Assert.False(repository.TrySave(replacement));
                Assert.True(repository.TrySave(approved));
                return new Outcome<bool>.Conflict("fixture-store-rejection", opened.Revision);
            }, token);
            Assert.IsType<Outcome<bool>.Conflict>(failed);
        }

        using var reopened = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false);
        var restored = await ReadAsync(new(reopened, peers.Clock), peers.Transcript.ProposalId);
        Assert.False(restored.IsActive);
        Assert.Null(restored.InitiatorDecision);
        Assert.Null(restored.ResponderDecision);
        Assert.Equal(1, restored.Revision);
    }

    /// <summary>Preserves an early revocation through restart, preventing a delayed approval from publishing an agreement.</summary>
    [Fact]
    public async Task RevocationBeforeReciprocalConsentSurvivesRestart()
    {
        using var peers = new PeerFixture();
        var path = Path.Combine(directory.FullName, "desktop.db");
        var proposal = peers.Transcript.ProposalId;
        using (var store = LiteDbDesktopPlaylistStore.Open(path, allowCreate: true))
        {
            var journal = new DirectPeerAgreementJournal(store, peers.Clock);
            var opened = Accepted(await journal.OpenAsync(peers.Transcript, peers.Initiator, peers.Responder, token));
            var oneSided = Accepted(await journal.RecordAsync(proposal, peers.Initiator, peers.SignInitiator(DirectPeerProofKind.Approve), opened.Revision, token));
            var revoked = Accepted(await journal.RecordAsync(proposal, peers.Responder, peers.SignResponder(DirectPeerProofKind.Revoke), oneSided.Revision, token));
            Assert.False(revoked.HasReciprocalConsent);
        }

        using var reopened = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false);
        var restored = new DirectPeerAgreementJournal(reopened, peers.Clock);
        var revokedState = await ReadAsync(restored, proposal);
        Assert.NotNull(revokedState.Revocation);
        var delayed = await restored.RecordAsync(proposal, peers.Responder, peers.SignResponder(DirectPeerProofKind.Approve), null, token);
        Assert.Equal("agreement-revoked", Assert.Single(Assert.IsType<Outcome<DirectPeerAgreementState>.Invalid>(delayed).Issues).Code);
        Assert.False((await ReadAsync(restored, proposal)).IsActive);
    }

    /// <summary>Rejects stored state when the agreement header or a signed decision is inconsistent.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AgreementReadFailsClosedWhenStoredAuthorityIsInconsistent(bool removeHeader)
    {
        using var peers = new PeerFixture();
        var path = Path.Combine(directory.FullName, "desktop.db");
        var proposal = peers.Transcript.ProposalId;
        using (var store = LiteDbDesktopPlaylistStore.Open(path, allowCreate: true))
        {
            var journal = new DirectPeerAgreementJournal(store, peers.Clock);
            Assert.IsType<Outcome<DirectPeerAgreementState>.Success>(await journal.OpenAsync(peers.Transcript, peers.Initiator, peers.Responder, token));
            Assert.IsType<Outcome<DirectPeerAgreementState>.Success>(await journal.RecordAsync(proposal, peers.Initiator, peers.SignInitiator(DirectPeerProofKind.Approve), 1, token));
            Assert.IsType<Outcome<DirectPeerAgreementState>.Success>(await journal.RecordAsync(proposal, peers.Responder, peers.SignResponder(DirectPeerProofKind.Approve), 2, token));
        }

        using (var testDatabase = new LiteDatabase(path))
        {
            if (removeHeader)
            {
                Assert.True(testDatabase.GetCollection<BsonDocument>("direct_peer_agreements").Delete(proposal));
            }
            else
            {
                var proposals = testDatabase.GetCollection<BsonDocument>("direct_peer_proposals");
                var stored = proposals.FindById(proposal);
                stored["Decisions"].AsDocument["ResponderDecision"].AsDocument["Signature"] = Array.Empty<byte>();
                Assert.True(proposals.Update(stored));
            }
        }

        using var reopened = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false);
        var result = await new DirectPeerAgreementJournal(reopened, peers.Clock).ReadAsync(proposal, token);
        Assert.Equal("direct-peer-store-invalid", Assert.IsType<Outcome<DirectPeerAgreementState?>.DependencyFailure>(result).Code);
    }

    /// <inheritdoc />
    public void Dispose() => directory.Delete(recursive: true);

    private static DirectPeerAgreementState Accepted(Outcome<DirectPeerAgreementState> result) =>
        Assert.IsType<Outcome<DirectPeerAgreementState>.Success>(result).Value;

    private async Task<DirectPeerAgreementState> ReadAsync(DirectPeerAgreementJournal journal, Guid proposal) =>
        Assert.IsType<DirectPeerAgreementState>(Assert.IsType<Outcome<DirectPeerAgreementState?>.Success>(await journal.ReadAsync(proposal, token)).Value);

    /// <summary>Owns separate ephemeral approval keys for the two fixture desktops.</summary>
    private sealed class PeerFixture : IDisposable
    {
        private readonly ECDsa initiatorKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        private readonly ECDsa responderKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        public PeerFixture(Guid? library = null)
        {
            Initiator = new(Guid.NewGuid(), [.. initiatorKey.ExportSubjectPublicKeyInfo()]);
            Responder = new(Guid.NewGuid(), [.. responderKey.ExportSubjectPublicKeyInfo()]);
            Transcript = new(Guid.NewGuid(), Initiator, Responder, [.. RandomNumberGenerator.GetBytes(32)], [.. RandomNumberGenerator.GetBytes(32)],
                new(library ?? Guid.NewGuid(), Initiator.InstanceId, DirectPeerRecordKinds.Catalog | DirectPeerRecordKinds.Playlist,
                    DirectPeerDirections.InitiatorToResponder | DirectPeerDirections.ResponderToInitiator, DirectPeerDirections.None), Clock.GetUtcNow().AddMinutes(2));
            Digest = DirectPeerAgreementProof.GetTermsDigest(Transcript);
        }

        internal PairingClock Clock { get; } = new();
        internal DirectPeerPublicIdentity Initiator { get; }
        internal DirectPeerPublicIdentity Responder { get; }
        internal DirectPeerProposalTranscript Transcript { get; }
        internal string Digest { get; }

        internal DirectPeerSignedProof SignInitiator(DirectPeerProofKind kind) => Sign(initiatorKey, Initiator.InstanceId, kind);
        internal DirectPeerSignedProof SignResponder(DirectPeerProofKind kind) => Sign(responderKey, Responder.InstanceId, kind);

        private DirectPeerSignedProof Sign(ECDsa signer, Guid signerId, DirectPeerProofKind kind) => new(signerId, kind, Digest,
            [.. signer.SignData(DirectPeerAgreementProof.EncodeProof(Digest, signerId, kind), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)]);

        public void Dispose()
        {
            initiatorKey.Dispose();
            responderKey.Dispose();
        }
    }

    /// <summary>Supplies deterministic proposal expiry across journal restarts.</summary>
    private sealed class PairingClock : TimeProvider
    {
        internal DateTimeOffset UtcNow { get; set; } = new(2026, 11, 29, 21, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }
}
