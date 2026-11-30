using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Tests;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Verifies the real control exchange across two authenticated peers and their separate LiteDB stores.</summary>
/// <remarks>2026-11-29: Bind the TEST-PEERSYNC-001 pairing assertions to production TLS and persistence.</remarks>
public sealed partial class DirectPeerControlChannelTests
{
    /// <summary>Exchanges a shared proposal and proofs, then verifies replay and revocation across a pinned reconnect.</summary>
    [Fact]
    public async Task PairingOverControl_MatchesContract()
    {
        using var responderCertificate = CreateCertificate();
        using var initiatorCertificate = CreateCertificate();
        using var otherCertificate = CreateCertificate();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var directory = Directory.CreateTempSubdirectory("beets-peer-control-");
        try
        {
            using var initiatorStore = LiteDbDesktopPlaylistStore.Open(Path.Combine(directory.FullName, "initiator.db"), allowCreate: true);
            using var responderStore = LiteDbDesktopPlaylistStore.Open(Path.Combine(directory.FullName, "responder.db"), allowCreate: true);
            var initiatorJournal = new DirectPeerAgreementJournal(initiatorStore, TimeProvider.System);
            var responderJournal = new DirectPeerAgreementJournal(responderStore, TimeProvider.System);
            var initiator = new DirectPeerPublicIdentity(Guid.NewGuid(), Key(initiatorCertificate));
            var responder = new DirectPeerPublicIdentity(Guid.NewGuid(), Key(responderCertificate));
            var other = new DirectPeerPublicIdentity(Guid.NewGuid(), Key(otherCertificate));
            var proposalId = Guid.NewGuid();
            var terms = new DirectPeerTerms(Guid.NewGuid(), initiator.InstanceId, DirectPeerRecordKinds.Catalog | DirectPeerRecordKinds.Playlist,
                DirectPeerDirections.InitiatorToResponder | DirectPeerDirections.ResponderToInitiator, DirectPeerDirections.ResponderToInitiator);

            var initial = await WithPairAsync(responderCertificate, initiatorCertificate, default, default, OpenAndApproveAsync, token);
            var otherRejected = await WithPairAsync(otherCertificate, initiatorCertificate, default, default, RejectDifferentEndpointAsync, token);
            var reconnect = await WithPairAsync(responderCertificate, initiatorCertificate, initiator.SubjectPublicKeyInfo,
                responder.SubjectPublicKeyInfo, ReconnectAndRevokeAsync, token);
            DirectPeerPairingAssertions.Verify(new(initial.SameReview, initial.Pending, initial.Active, initial.WrongSigner && otherRejected,
                initial.AlteredTerms, reconnect.Replay, reconnect.Revoked, reconnect.LateRejected));

            async Task<InitialPairing> OpenAndApproveAsync(DirectPeerControlChannel server, DirectPeerControlChannel client, CancellationToken cancellation)
            {
                var (left, right) = await OpenSessionsAsync(server, client, null, null, cancellation).ConfigureAwait(false);
                var offered = VerifyAccepted(await left.OfferAsync(proposalId, terms, DateTimeOffset.UtcNow.AddMinutes(2), Guid.NewGuid(), cancellation).ConfigureAwait(false));
                var reviewed = VerifyAccepted(await right.ReceiveOfferAsync(cancellation).ConfigureAwait(false));
                var same = offered.Transcript.Terms == terms && reviewed.Transcript.Terms == terms && offered.Transcript.ProposalId == reviewed.Transcript.ProposalId &&
                    string.Equals(offered.TermsDigest, reviewed.TermsDigest, StringComparison.Ordinal);
                var first = Sign(initiatorCertificate, initiator.InstanceId, offered.TermsDigest, DirectPeerProofKind.Approve);
                var second = Sign(responderCertificate, responder.InstanceId, reviewed.TermsDigest, DirectPeerProofKind.Approve);
                var leftPending = VerifyAccepted(await left.SendProofAsync(proposalId, first, offered.Revision, Guid.NewGuid(), cancellation).ConfigureAwait(false));
                var rightPending = VerifyAccepted(await right.ReceiveProofAsync(proposalId, cancellation).ConfigureAwait(false));
                var pending = !leftPending.IsActive && !rightPending.IsActive && leftPending.Revision == rightPending.Revision;
                var rightActive = VerifyAccepted(await right.SendProofAsync(proposalId, second, rightPending.Revision, Guid.NewGuid(), cancellation).ConfigureAwait(false));
                var leftActive = VerifyAccepted(await left.ReceiveProofAsync(proposalId, cancellation).ConfigureAwait(false));
                var active = rightActive.IsActive && leftActive.IsActive && rightActive.Revision == leftActive.Revision;
                await server.WriteAsync(new(DirectPeerControlKind.Decision, proposalId, Guid.NewGuid(), RawApproval(first)), cancellation).ConfigureAwait(false);
                var wrongSigner = Rejects(await left.ReceiveProofAsync(proposalId, cancellation).ConfigureAwait(false), "direct-peer-invalid-proof");
                var altered = Sign(initiatorCertificate, initiator.InstanceId, new string('0', 64), DirectPeerProofKind.Approve);
                await client.WriteAsync(new(DirectPeerControlKind.Decision, proposalId, Guid.NewGuid(), RawApproval(altered)), cancellation).ConfigureAwait(false);
                var wrongTerms = Rejects(await right.ReceiveProofAsync(proposalId, cancellation).ConfigureAwait(false), "direct-peer-invalid-proof");
                return new(same, pending, active, wrongSigner, wrongTerms, first, leftActive.Revision);
            }

            async Task<bool> RejectDifferentEndpointAsync(DirectPeerControlChannel server, DirectPeerControlChannel client, CancellationToken cancellation)
            {
                var left = DirectPeerPairingSession.OpenAsync(client, initiatorJournal, initiator, other, cancellation);
                var otherSide = DirectPeerPairingSession.OpenAsync(server, responderJournal, other, initiator, cancellation);
                await Task.WhenAll(left, otherSide).ConfigureAwait(false);
                return Rejects(await left.Result.SendProofAsync(proposalId, initial.Approval, initial.Revision, Guid.NewGuid(), cancellation).ConfigureAwait(false),
                    "direct-peer-identity-mismatch");
            }

            async Task<ReconnectPairing> ReconnectAndRevokeAsync(DirectPeerControlChannel server, DirectPeerControlChannel client, CancellationToken cancellation)
            {
                var (left, right) = await OpenSessionsAsync(server, client, responder, initiator, cancellation).ConfigureAwait(false);
                var retried = VerifyAccepted(await left.SendProofAsync(proposalId, initial.Approval, initial.Revision - 1, Guid.NewGuid(), cancellation).ConfigureAwait(false));
                var repeated = VerifyAccepted(await right.ReceiveProofAsync(proposalId, cancellation).ConfigureAwait(false));
                var replay = retried.Revision == initial.Revision && repeated.Revision == initial.Revision;
                var revocation = Sign(responderCertificate, responder.InstanceId, repeated.TermsDigest, DirectPeerProofKind.Revoke);
                var rightRevoked = VerifyAccepted(await right.SendProofAsync(proposalId, revocation, repeated.Revision, Guid.NewGuid(), cancellation).ConfigureAwait(false));
                var leftRevoked = VerifyAccepted(await left.ReceiveProofAsync(proposalId, cancellation).ConfigureAwait(false));
                await client.WriteAsync(new(DirectPeerControlKind.Decision, proposalId, Guid.NewGuid(), RawApproval(initial.Approval)), cancellation).ConfigureAwait(false);
                var late = Rejects(await right.ReceiveProofAsync(proposalId, cancellation).ConfigureAwait(false), "agreement-revoked");
                return new(replay, !rightRevoked.IsActive && !leftRevoked.IsActive &&
                    rightRevoked.Revision == initial.Revision + 1 && leftRevoked.Revision == initial.Revision + 1, late);
            }

            async Task<(DirectPeerPairingSession Initiator, DirectPeerPairingSession Responder)> OpenSessionsAsync(DirectPeerControlChannel server,
                DirectPeerControlChannel client, DirectPeerPublicIdentity? expectedResponder, DirectPeerPublicIdentity? expectedInitiator,
                CancellationToken cancellation)
            {
                var left = DirectPeerPairingSession.OpenAsync(client, initiatorJournal, initiator, expectedResponder, cancellation);
                var right = DirectPeerPairingSession.OpenAsync(server, responderJournal, responder, expectedInitiator, cancellation);
                await Task.WhenAll(left, right).ConfigureAwait(false);
                return (left.Result, right.Result);
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    /// <summary>Verifies that a failed transmission leaves the exact local approval available for retry.</summary>
    [Fact]
    public async Task ApprovalSurvivesAClosedControlConnection()
    {
        using var responderCertificate = CreateCertificate();
        using var initiatorCertificate = CreateCertificate();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var directory = Directory.CreateTempSubdirectory("beets-peer-control-failure-");
        try
        {
            using var initiatorStore = LiteDbDesktopPlaylistStore.Open(Path.Combine(directory.FullName, "initiator.db"), allowCreate: true);
            using var responderStore = LiteDbDesktopPlaylistStore.Open(Path.Combine(directory.FullName, "responder.db"), allowCreate: true);
            var initiatorJournal = new DirectPeerAgreementJournal(initiatorStore, TimeProvider.System);
            var responderJournal = new DirectPeerAgreementJournal(responderStore, TimeProvider.System);
            var initiator = new DirectPeerPublicIdentity(Guid.NewGuid(), Key(initiatorCertificate));
            var responder = new DirectPeerPublicIdentity(Guid.NewGuid(), Key(responderCertificate));
            var proposalId = Guid.NewGuid();
            await WithPairAsync(responderCertificate, initiatorCertificate, default, default, InterruptAsync, deadline.Token);

            async Task<bool> InterruptAsync(DirectPeerControlChannel server, DirectPeerControlChannel client, CancellationToken cancellation)
            {
                var left = DirectPeerPairingSession.OpenAsync(client, initiatorJournal, initiator, responder, cancellation);
                var right = DirectPeerPairingSession.OpenAsync(server, responderJournal, responder, initiator, cancellation);
                await Task.WhenAll(left, right).ConfigureAwait(false);
                var terms = new DirectPeerTerms(Guid.NewGuid(), initiator.InstanceId, DirectPeerRecordKinds.Catalog,
                    DirectPeerDirections.InitiatorToResponder | DirectPeerDirections.ResponderToInitiator, DirectPeerDirections.None);
                var offered = VerifyAccepted(await left.Result.OfferAsync(proposalId, terms, DateTimeOffset.UtcNow.AddMinutes(2), Guid.NewGuid(), cancellation).ConfigureAwait(false));
                VerifyAccepted(await right.Result.ReceiveOfferAsync(cancellation).ConfigureAwait(false));
                var signed = Sign(initiatorCertificate, initiator.InstanceId, offered.TermsDigest, DirectPeerProofKind.Approve);
                await client.DisposeAsync().ConfigureAwait(false);
                await Assert.ThrowsAsync<ObjectDisposedException>(() => left.Result.SendProofAsync(proposalId, signed, offered.Revision,
                    Guid.NewGuid(), cancellation)).ConfigureAwait(false);
                var stored = Assert.IsType<Outcome<DirectPeerAgreementState?>.Success>(await initiatorJournal.ReadAsync(proposalId, cancellation).ConfigureAwait(false)).Value;
                var saved = Assert.IsType<DirectPeerAgreementState>(stored);
                var retained = Assert.IsType<DirectPeerSignedProof>(saved.InitiatorDecision);
                Assert.True(retained.Signature.AsSpan().SequenceEqual(signed.Signature.AsSpan()));
                Assert.False(saved.IsActive);
                return true;
            }
        }
        finally { directory.Delete(recursive: true); }
    }

    private static bool Rejects(Outcome<DirectPeerAgreementState> result, string code) => result is Outcome<DirectPeerAgreementState>.Invalid invalid &&
        string.Equals(Assert.Single(invalid.Issues).Code, code, StringComparison.Ordinal);

    private static DirectPeerAgreementState VerifyAccepted(Outcome<DirectPeerAgreementState> result) =>
        Assert.IsType<Outcome<DirectPeerAgreementState>.Success>(result).Value;

    private static DirectPeerSignedProof Sign(X509Certificate2 certificate, Guid signer, string digest, DirectPeerProofKind kind)
    {
        using var key = certificate.GetECDsaPrivateKey() ?? throw new InvalidDataException("Fixture certificate has no signing key.");
        return new(signer, kind, digest, [.. key.SignData(DirectPeerAgreementProof.EncodeProof(digest, signer, kind),
            HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)]);
    }

    private static ImmutableArray<byte> RawApproval(DirectPeerSignedProof proof) =>
        [.. proof.SignerId.ToByteArray(bigEndian: true), (byte)DirectPeerProofKind.Approve, .. Convert.FromHexString(proof.TermsDigest), .. proof.Signature];

    private sealed record InitialPairing(bool SameReview, bool Pending, bool Active, bool WrongSigner, bool AlteredTerms,
        DirectPeerSignedProof Approval, long Revision);
    private sealed record ReconnectPairing(bool Replay, bool Revoked, bool LateRejected);
}
