using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Security.Authentication;
using System.Security.Cryptography;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;

namespace BeetsMan.Desktop.Adapters.PeerSync;

/// <summary>Exchanges reviewed proposals and durable proofs over one authenticated control channel.</summary>
/// <remarks>2026-11-29: Link TLS endpoint identity and the LiteDB agreement journal for FR-PEERSYNC-001#ac-mutual-agreement.</remarks>
public sealed partial class DirectPeerPairingSession
{
    private const int NonceLength = 32;
    private const int HelloLength = 48;
    private const int ProposalLength = 52;
    private const int ProofPrefixLength = 49;
    private const int MaxSignatureLength = 80;
    private readonly DirectPeerControlChannel channel;
    private readonly DirectPeerAgreementJournal journal;
    private readonly DirectPeerPublicIdentity local;
    private readonly ImmutableArray<byte> localNonce;
    private readonly ImmutableArray<byte> peerNonce;

    private DirectPeerPairingSession(DirectPeerControlChannel channel, DirectPeerAgreementJournal journal, DirectPeerPublicIdentity local,
        DirectPeerPublicIdentity peer, ImmutableArray<byte> localNonce, ImmutableArray<byte> peerNonce)
    {
        this.channel = channel;
        this.journal = journal;
        this.local = local;
        this.localNonce = localNonce;
        this.peerNonce = peerNonce;
        Peer = peer;
    }

    /// <summary>Gets the peer's announced instance ID paired with its authenticated TLS key.</summary>
    public DirectPeerPublicIdentity Peer { get; }

    /// <summary>Exchanges fresh nonces and verifies any expected peer identity. The caller owns the channel lifetime.</summary>
    public static async Task<DirectPeerPairingSession> OpenAsync(DirectPeerControlChannel channel, DirectPeerAgreementJournal journal,
        DirectPeerPublicIdentity local, DirectPeerPublicIdentity? expectedPeer, CancellationToken token)
    {
        if (local.InstanceId == Guid.Empty || !local.SubjectPublicKeyInfo.AsSpan().SequenceEqual(channel.LocalKey.AsSpan()))
            throw new AuthenticationException("The local peer identity does not match the active TLS certificate.");
        var hello = new byte[HelloLength];
        local.InstanceId.TryWriteBytes(hello.AsSpan(0, 16), bigEndian: true, out _);
        RandomNumberGenerator.Fill(hello.AsSpan(16, NonceLength));
        await channel.WriteAsync(new(DirectPeerControlKind.Hello, Guid.Empty, Guid.NewGuid(), [.. hello]), token).ConfigureAwait(false);
        var remote = await channel.ReadAsync(token).ConfigureAwait(false);
        if (remote is not { Kind: DirectPeerControlKind.Hello } || remote.Payload.Length != HelloLength)
            throw new InvalidDataException("Missing or malformed direct peer hello.");
        Guid peerId = new(remote.Payload.AsSpan()[..16], bigEndian: true);
        if (peerId == Guid.Empty || peerId == local.InstanceId || expectedPeer is not null &&
            (expectedPeer.InstanceId != peerId || !expectedPeer.SubjectPublicKeyInfo.AsSpan().SequenceEqual(channel.PeerKey.AsSpan())))
            throw new AuthenticationException("The remote peer identity does not match the pairing session.");
        return new(channel, journal, local, new(peerId, channel.PeerKey), [.. hello.AsSpan(16)], [.. remote.Payload.AsSpan()[16..]]);
    }

    /// <summary>Persists an exact proposal before offering it to the connected peer for review.</summary>
    public async Task<Outcome<DirectPeerAgreementState>> OfferAsync(Guid proposalId, DirectPeerTerms terms, DateTimeOffset expiresAtUtc,
        Guid correlationId, CancellationToken token)
    {
        if (correlationId == Guid.Empty)
            return Invalid("direct-peer-invalid-correlation");
        DirectPeerProposalTranscript transcript = new(proposalId, local, Peer, localNonce, peerNonce, terms, expiresAtUtc);
        var state = await journal.OpenAsync(transcript, local, Peer, token).ConfigureAwait(false);
        if (state is Outcome<DirectPeerAgreementState>.Success { Value.Revocation: null })
            await channel.WriteAsync(new(DirectPeerControlKind.Proposal, proposalId, correlationId, EncodeTerms(terms, expiresAtUtc)), token).ConfigureAwait(false);
        return state;
    }

    /// <summary>Reconstructs and persists a review using the verified endpoints and this connection's nonces.</summary>
    public async Task<Outcome<DirectPeerAgreementState>> ReceiveOfferAsync(CancellationToken token)
    {
        var frame = await channel.ReadAsync(token).ConfigureAwait(false);
        if (frame is not { Kind: DirectPeerControlKind.Proposal } || !TryReadTerms(frame.Payload, out var terms, out var expiry))
            return Invalid("direct-peer-malformed-proposal");
        DirectPeerProposalTranscript transcript = new(frame.ScopeId, Peer, local, peerNonce, localNonce, terms, expiry);
        return await journal.OpenAsync(transcript, local, Peer, token).ConfigureAwait(false);
    }

    /// <summary>Persists a verified local proof before sending it. An exact retry sends the original stored proof.</summary>
    public async Task<Outcome<DirectPeerAgreementState>> SendProofAsync(Guid proposalId, DirectPeerSignedProof proof, long expectedRevision,
        Guid correlationId, CancellationToken token)
    {
        if (correlationId == Guid.Empty)
            return Invalid("direct-peer-invalid-correlation");
        var result = await journal.RecordOverChannelAsync(proposalId, local, Peer, proof, expectedRevision, token).ConfigureAwait(false);
        if (result is not Outcome<DirectPeerAgreementState>.Success accepted)
            return result;
        var retained = proof.Kind == DirectPeerProofKind.Revoke ? accepted.Value.Revocation
            : accepted.Value.Transcript.Initiator.InstanceId == local.InstanceId ? accepted.Value.InitiatorDecision : accepted.Value.ResponderDecision;
        if (retained is not null && retained.SignerId == local.InstanceId)
            await channel.WriteAsync(new(ProofFrameKind(retained.Kind), proposalId, correlationId, EncodeProof(retained)), token).ConfigureAwait(false);
        return result;
    }

    /// <summary>Applies the remote proof to the supplied proposal after verifying its scope and both channel identities.</summary>
    public async Task<Outcome<DirectPeerAgreementState>> ReceiveProofAsync(Guid proposalId, CancellationToken token)
    {
        var frame = await channel.ReadAsync(token).ConfigureAwait(false);
        return frame is null || frame.ScopeId != proposalId || !TryReadProof(frame, out var proof)
            ? Invalid("direct-peer-malformed-proof")
            : await journal.RecordOverChannelAsync(proposalId, Peer, local, proof, expectedRevision: null, token).ConfigureAwait(false);
    }

    private static bool TryReadProof(DirectPeerControlFrame frame, out DirectPeerSignedProof proof)
    {
        proof = null!;
        if (frame.Kind is not (DirectPeerControlKind.Decision or DirectPeerControlKind.ControlState) ||
            frame.Payload.Length is <= ProofPrefixLength or > ProofPrefixLength + MaxSignatureLength)
            return false;
        proof = DecodeProof(frame.Payload.AsSpan());
        return (proof.Kind is DirectPeerProofKind.Approve or DirectPeerProofKind.Refuse or DirectPeerProofKind.Revoke) && frame.Kind == ProofFrameKind(proof.Kind);
    }

    private static ImmutableArray<byte> EncodeTerms(DirectPeerTerms terms, DateTimeOffset expiration)
    {
        var bytes = new byte[ProposalLength];
        terms.LibraryId.TryWriteBytes(bytes.AsSpan(0, 16), bigEndian: true, out _);
        terms.BaselineSourceId.TryWriteBytes(bytes.AsSpan(16, 16), bigEndian: true, out _);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(32), (int)terms.RecordKinds);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(36), (int)terms.RecordDirections);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(40), (int)terms.AudioDirections);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(44), expiration.UtcTicks);
        return [.. bytes];
    }

    private static DirectPeerTerms DecodeTerms(ReadOnlySpan<byte> bytes) => new(new(bytes[..16], bigEndian: true), new(bytes.Slice(16, 16), bigEndian: true),
        (DirectPeerRecordKinds)BinaryPrimitives.ReadInt32BigEndian(bytes[32..]), (DirectPeerDirections)BinaryPrimitives.ReadInt32BigEndian(bytes[36..]),
        (DirectPeerDirections)BinaryPrimitives.ReadInt32BigEndian(bytes[40..]));

    private static bool TryReadTerms(ImmutableArray<byte> payload, out DirectPeerTerms terms, out DateTimeOffset expiresAtUtc)
    {
        terms = null!;
        expiresAtUtc = default;
        if (payload.Length != ProposalLength)
            return false;
        var expiration = BinaryPrimitives.ReadInt64BigEndian(payload.AsSpan()[44..]);
        if (expiration < DateTime.MinValue.Ticks || expiration > DateTime.MaxValue.Ticks)
            return false;
        terms = DecodeTerms(payload.AsSpan());
        expiresAtUtc = new(expiration, TimeSpan.Zero);
        return true;
    }

    private static ImmutableArray<byte> EncodeProof(DirectPeerSignedProof proof)
    {
        var bytes = new byte[ProofPrefixLength + proof.Signature.Length];
        proof.SignerId.TryWriteBytes(bytes.AsSpan(0, 16), bigEndian: true, out _);
        bytes[16] = (byte)proof.Kind;
        Convert.FromHexString(proof.TermsDigest).CopyTo(bytes.AsSpan(17, 32));
        proof.Signature.AsSpan().CopyTo(bytes.AsSpan(ProofPrefixLength));
        return [.. bytes];
    }

    private static DirectPeerSignedProof DecodeProof(ReadOnlySpan<byte> payload) => new(new(payload[..16], bigEndian: true),
        (DirectPeerProofKind)payload[16], Convert.ToHexString(payload.Slice(17, 32)), [.. payload[ProofPrefixLength..]]);

    private static DirectPeerControlKind ProofFrameKind(DirectPeerProofKind kind) => kind == DirectPeerProofKind.Revoke
        ? DirectPeerControlKind.ControlState : DirectPeerControlKind.Decision;

    private static Outcome<DirectPeerAgreementState> Invalid(string code) => new Outcome<DirectPeerAgreementState>.Invalid([new(code)]);
}
