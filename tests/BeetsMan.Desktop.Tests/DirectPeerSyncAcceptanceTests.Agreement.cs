using System.Security.Cryptography;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using Xunit;

namespace BeetsMan.Desktop.Tests;

/// <summary>Binds agreement and revocation observations to the production signed-proof boundary.</summary>
/// <remarks>2026-11-29: Bind FR-PEERSYNC-001#ac-mutual-agreement after the TEST-PEERSYNC-001 mock gate.</remarks>
public sealed partial class DirectPeerSyncAcceptanceTests
{
    private static readonly DateTimeOffset PairingTime = new(2026, 11, 29, 20, 0, 0, TimeSpan.Zero);

    /// <summary>Both independently verified decisions are required, and exact duplicate proofs produce no new state.</summary>
    [Fact]
    public void AgreementProof_RequiresMatchingDecisionsOnBothDesktops()
    {
        using var peers = new PairingFixture();
        var linuxState = OpenPairing(peers);
        var windowsState = Assert.IsType<Outcome<DirectPeerAgreementState>.Success>(
            DirectPeerAgreementState.Open(peers.Transcript, peers.WindowsIdentity, peers.LinuxIdentity, PairingTime)).Value;
        Assert.Equal(linuxState.TermsDigest, windowsState.TermsDigest);
        Assert.Equal(linuxState.Describe(Linux, PairingTime).Review.Fingerprint, windowsState.Describe(Windows, PairingTime).Review.Fingerprint);

        var approveLinux = PairingFixture.Sign(peers.LinuxKey, Linux, linuxState.TermsDigest, DirectPeerProofKind.Approve);
        var approveWindows = PairingFixture.Sign(peers.WindowsKey, Windows, windowsState.TermsDigest, DirectPeerProofKind.Approve);
        linuxState = ApplyProof(linuxState, peers.LinuxIdentity, approveLinux);
        windowsState = ApplyProof(windowsState, peers.WindowsIdentity, approveWindows);
        Assert.Null(linuxState.Describe(Linux, PairingTime).AgreementId);
        Assert.Null(windowsState.Describe(Windows, PairingTime).AgreementId);
        Assert.False(linuxState.AllowsPeer(Proposal, peers.LinuxIdentity, peers.WindowsIdentity, linuxState.TermsDigest));

        linuxState = ApplyProof(linuxState, peers.WindowsIdentity, approveWindows);
        windowsState = ApplyProof(windowsState, peers.LinuxIdentity, approveLinux);
        Assert.Equal(Proposal, linuxState.Describe(Linux, PairingTime).AgreementId);
        Assert.Equal(Proposal, windowsState.Describe(Windows, PairingTime).AgreementId);
        Assert.True(linuxState.AllowsPeer(Proposal, peers.LinuxIdentity, peers.WindowsIdentity, linuxState.TermsDigest));
        Assert.True(windowsState.AllowsPeer(Proposal, peers.WindowsIdentity, peers.LinuxIdentity, windowsState.TermsDigest));
        Assert.Same(linuxState, ApplyProof(linuxState, peers.WindowsIdentity, approveWindows));
        Assert.False(linuxState.AllowsPeer(Proposal, peers.LinuxIdentity, peers.WindowsIdentity, new string('0', 64)));
    }

    /// <summary>A proof cannot be applied with another TLS key, changed terms, edited intent or an expired proposal.</summary>
    [Fact]
    public void AgreementProof_RejectsIdentityScopeAndExpiryChanges()
    {
        using var peers = new PairingFixture();
        using var untrustedKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var agreement = OpenPairing(peers);
        var swappedPeer = new DirectPeerPublicIdentity(Windows, [.. untrustedKey.ExportSubjectPublicKeyInfo()]);
        var windowsApproval = PairingFixture.Sign(peers.WindowsKey, Windows, agreement.TermsDigest, DirectPeerProofKind.Approve);
        AssertRejected("direct-peer-identity-mismatch", agreement.Apply(swappedPeer, windowsApproval, PairingTime));
        AssertRejected("direct-peer-invalid-proof", agreement.Apply(peers.WindowsIdentity,
            PairingFixture.Sign(untrustedKey, Windows, agreement.TermsDigest, DirectPeerProofKind.Approve), PairingTime));
        var changed = peers.Transcript with { Terms = peers.Transcript.Terms with { AudioDirections = DirectPeerDirections.None } };
        var changedDigest = DirectPeerAgreementProof.GetTermsDigest(changed);
        Assert.NotEqual(changedDigest, agreement.TermsDigest);
        AssertRejected("direct-peer-invalid-proof", agreement.Apply(peers.WindowsIdentity, windowsApproval with { TermsDigest = changedDigest }, PairingTime));
        AssertRejected("direct-peer-invalid-proof", agreement.Apply(peers.WindowsIdentity, windowsApproval with { Kind = DirectPeerProofKind.Revoke }, PairingTime));
        AssertRejected("direct-peer-proposal-expired", agreement.Apply(peers.WindowsIdentity, windowsApproval, peers.Transcript.ExpiresAtUtc));
    }

    /// <summary>Refusal and revocation fence delayed approvals, including reconnect before the final proof arrives.</summary>
    [Fact]
    public void AgreementProof_FencesLateAndReplayedApproval()
    {
        using var peers = new PairingFixture();
        var agreement = OpenPairing(peers);
        var linuxApproval = PairingFixture.Sign(peers.LinuxKey, Linux, agreement.TermsDigest, DirectPeerProofKind.Approve);
        var windowsApproval = PairingFixture.Sign(peers.WindowsKey, Windows, agreement.TermsDigest, DirectPeerProofKind.Approve);
        var refusal = PairingFixture.Sign(peers.WindowsKey, Windows, agreement.TermsDigest, DirectPeerProofKind.Refuse);
        var revoke = PairingFixture.Sign(peers.WindowsKey, Windows, agreement.TermsDigest, DirectPeerProofKind.Revoke);

        var refused = ApplyProof(agreement, peers.WindowsIdentity, refusal);
        Assert.Equal(DirectPeerProposalStatus.Refused, refused.Describe(Linux, PairingTime).Review.Status);
        AssertRejected("direct-peer-proposal-refused", refused.Apply(peers.LinuxIdentity, linuxApproval, PairingTime));

        var localOnly = ApplyProof(agreement, peers.LinuxIdentity, linuxApproval);
        var active = ApplyProof(localOnly, peers.WindowsIdentity, windowsApproval);
        var revoked = ApplyProof(active, peers.WindowsIdentity, revoke);
        Assert.Equal(DirectPeerProposalStatus.Revoked, revoked.Describe(Linux, PairingTime).Review.Status);
        Assert.False(revoked.AllowsPeer(Proposal, peers.LinuxIdentity, peers.WindowsIdentity, agreement.TermsDigest));
        Assert.Same(revoked, ApplyProof(revoked, peers.WindowsIdentity, revoke));
        AssertRejected("agreement-revoked", revoked.Apply(peers.WindowsIdentity, windowsApproval, PairingTime));

        var reconnected = ApplyProof(localOnly, peers.WindowsIdentity, revoke);
        AssertRejected("agreement-revoked", reconnected.Apply(peers.WindowsIdentity, windowsApproval, PairingTime));
        Assert.Null(reconnected.Describe(Linux, PairingTime).AgreementId);
    }

    private static DirectPeerAgreementState OpenPairing(PairingFixture peers) => Assert.IsType<Outcome<DirectPeerAgreementState>.Success>(
        DirectPeerAgreementState.Open(peers.Transcript, peers.LinuxIdentity, peers.WindowsIdentity, PairingTime)).Value;

    private static DirectPeerAgreementState ApplyProof(DirectPeerAgreementState state, DirectPeerPublicIdentity signer, DirectPeerSignedProof proof) =>
        Assert.IsType<Outcome<DirectPeerAgreementState>.Success>(state.Apply(signer, proof, PairingTime)).Value;

    private static void AssertRejected(string code, Outcome<DirectPeerAgreementState> outcome) =>
        Assert.Equal(code, Assert.Single(Assert.IsType<Outcome<DirectPeerAgreementState>.Invalid>(outcome).Issues).Code);

    /// <summary>Provides independent ephemeral keys for two separate application identities.</summary>
    private sealed class PairingFixture : IDisposable
    {
        internal ECDsa LinuxKey { get; } = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        internal ECDsa WindowsKey { get; } = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        internal DirectPeerPublicIdentity LinuxIdentity => new(Linux, [.. LinuxKey.ExportSubjectPublicKeyInfo()]);
        internal DirectPeerPublicIdentity WindowsIdentity => new(Windows, [.. WindowsKey.ExportSubjectPublicKeyInfo()]);

        internal DirectPeerProposalTranscript Transcript => new(Proposal, LinuxIdentity, WindowsIdentity,
            [.. Enumerable.Repeat((byte)1, 32)], [.. Enumerable.Repeat((byte)2, 32)],
            new(Library, Linux, DirectPeerRecordKinds.Catalog | DirectPeerRecordKinds.Playlist | DirectPeerRecordKinds.Favorite | DirectPeerRecordKinds.ListeningHistory,
                DirectPeerDirections.InitiatorToResponder | DirectPeerDirections.ResponderToInitiator, DirectPeerDirections.InitiatorToResponder), PairingTime.AddMinutes(2));

        internal static DirectPeerSignedProof Sign(ECDsa key, Guid signer, string digest, DirectPeerProofKind kind) => new(signer, kind, digest,
            [.. key.SignData(DirectPeerAgreementProof.EncodeProof(digest, signer, kind), HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)]);

        public void Dispose()
        {
            LinuxKey.Dispose();
            WindowsKey.Dispose();
        }
    }
}
