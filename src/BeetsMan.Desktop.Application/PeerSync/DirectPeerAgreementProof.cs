using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;

namespace BeetsMan.Desktop.Application.PeerSync;

/// <summary>Contains the public identity from the authenticated pairing session.</summary>
/// <remarks>2026-11-29: Bind the application ID to the TLS public key for FR-PEERSYNC-001#ac-mutual-agreement.</remarks>
public sealed record DirectPeerPublicIdentity(Guid InstanceId, ImmutableArray<byte> SubjectPublicKeyInfo)
{
    /// <summary>Returns the application ID and SHA-256 key digest safe to display in the proposal.</summary>
    public DirectPeerIdentity Describe() => new(InstanceId, Convert.ToHexString(SHA256.HashData(SubjectPublicKeyInfo.AsSpan())));
}

/// <summary>Contains the exact terms both operators must review before signing a decision.</summary>
/// <remarks>2026-11-29: Pin the identity pair, scope, challenge and expiry for FR-PEERSYNC-001#ac-mutual-agreement.</remarks>
public sealed record DirectPeerProposalTranscript(Guid ProposalId, DirectPeerPublicIdentity Initiator, DirectPeerPublicIdentity Responder,
    ImmutableArray<byte> InitiatorNonce, ImmutableArray<byte> ResponderNonce, DirectPeerTerms Terms, DateTimeOffset ExpiresAtUtc);

/// <summary>Distinguishes the intents covered by a peer's signed proof.</summary>
/// <remarks>2026-11-29: Give revocation, approval and refusal separate proof scopes for FR-PEERSYNC-001#ac-mutual-agreement.</remarks>
public enum DirectPeerProofKind : byte { Approve = 1, Refuse = 2, Revoke = 3 }

/// <summary>Contains a peer's signature over an exact proposal and control intent.</summary>
/// <remarks>2026-11-29: Reject application identity or scope substitution for FR-PEERSYNC-001#ac-mutual-agreement.</remarks>
public sealed record DirectPeerSignedProof(Guid SignerId, DirectPeerProofKind Kind, string TermsDigest, ImmutableArray<byte> Signature);

/// <summary>Encodes proposal and proof data independently of local endpoint names and network addresses.</summary>
/// <remarks>2026-11-29: Define and verify the canonical v1 pairing proof for FR-PEERSYNC-001#ac-mutual-agreement and TEST-PEERSYNC-001.</remarks>
public static class DirectPeerAgreementProof
{
    private const string PairingDomain = "BeetsMan.DirectPeer.Proposal.v1";
    private const string DecisionDomain = "BeetsMan.DirectPeer.Decision.v1";
    private const string OfferDomain = "BeetsMan.DirectPeer.Offer.v1";
    private const string OfferIntentDomain = "BeetsMan.DirectPeer.CreateOffer.v1";
    private const string ControlIntentDomain = "BeetsMan.DirectPeer.LocalControl.v1";
    private const string P256Oid = "1.2.840.10045.3.1.7";
    private const int DigestBytes = 32;
    private const int MaximumKeyBytes = 256;
    private const int MaximumSignatureBytes = 80;
    private const DirectPeerDirections BothDirections = DirectPeerDirections.InitiatorToResponder | DirectPeerDirections.ResponderToInitiator;
    private const DirectPeerRecordKinds AllRecords = DirectPeerRecordKinds.Catalog | DirectPeerRecordKinds.Playlist |
        DirectPeerRecordKinds.Favorite | DirectPeerRecordKinds.ListeningHistory;
    private const DirectPeerRecordKinds CompleteRecords = AllRecords | DirectPeerRecordKinds.CompleteNativeReplicaV1;

    /// <summary>Verifies the shape of an offered transcript before it can be stored or shown.</summary>
    public static bool IsValid(DirectPeerProposalTranscript transcript) =>
        transcript.ProposalId != Guid.Empty && transcript.Terms is { LibraryId: var library } && library != Guid.Empty &&
        transcript.Initiator is { } initiator && transcript.Responder is { } responder &&
        initiator.InstanceId != responder.InstanceId && IsValidIdentity(initiator) && IsValidIdentity(responder) &&
        !initiator.SubjectPublicKeyInfo.AsSpan().SequenceEqual(responder.SubjectPublicKeyInfo.AsSpan()) &&
        !transcript.InitiatorNonce.IsDefault && !transcript.ResponderNonce.IsDefault &&
        transcript.InitiatorNonce.Length == DigestBytes && transcript.ResponderNonce.Length == DigestBytes &&
        !transcript.InitiatorNonce.AsSpan().SequenceEqual(transcript.ResponderNonce.AsSpan()) &&
        (transcript.Terms.BaselineSourceId == initiator.InstanceId || transcript.Terms.BaselineSourceId == responder.InstanceId) &&
        ValidScope(transcript.Terms);

    private static bool ValidScope(DirectPeerTerms terms) =>
        terms.RecordDirections == BothDirections && (terms.IsCompleteNativeReplica
            ? terms.RecordKinds == CompleteRecords && terms.AudioDirections == BothDirections
            : terms.RecordKinds != DirectPeerRecordKinds.None && (terms.RecordKinds & ~AllRecords) == DirectPeerRecordKinds.None &&
                (terms.AudioDirections & ~BothDirections) == DirectPeerDirections.None);

    /// <summary>Returns the full fingerprint that both peers independently compute and display.</summary>
    public static string GetTermsDigest(DirectPeerProposalTranscript transcript)
    {
        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes, Encoding.UTF8, leaveOpen: true);
        Write(writer, Encoding.ASCII.GetBytes(PairingDomain));
        Write(writer, transcript.ProposalId);
        WriteIdentity(writer, transcript.Initiator);
        WriteIdentity(writer, transcript.Responder);
        Write(writer, transcript.InitiatorNonce.AsSpan());
        Write(writer, transcript.ResponderNonce.AsSpan());
        Write(writer, transcript.Terms.LibraryId);
        Write(writer, transcript.Terms.BaselineSourceId);
        WriteInteger(writer, (int)transcript.Terms.RecordKinds);
        WriteInteger(writer, (int)transcript.Terms.RecordDirections);
        WriteInteger(writer, (int)transcript.Terms.AudioDirections);
        writer.Write(sizeof(long));
        writer.Write(transcript.ExpiresAtUtc.UtcTicks);
        return Convert.ToHexString(SHA256.HashData(bytes.GetBuffer().AsSpan(0, (int)bytes.Length)));
    }

    /// <summary>Encodes a transcript digest and intent for the platform-backed public identity signer.</summary>
    public static byte[] EncodeProof(string termsDigest, Guid signer, DirectPeerProofKind kind)
    {
        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes, Encoding.UTF8, leaveOpen: true);
        Write(writer, Encoding.ASCII.GetBytes(DecisionDomain));
        Write(writer, Convert.FromHexString(termsDigest));
        Write(writer, signer);
        writer.Write(1);
        writer.Write((byte)kind);
        return bytes.ToArray();
    }

    /// <summary>Encodes the responder's permission to replay the exact unapproved transcript on an authenticated connection.</summary>
    public static byte[] EncodeOfferTicket(string termsDigest)
    {
        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes, Encoding.UTF8, leaveOpen: true);
        Write(writer, Encoding.ASCII.GetBytes(OfferDomain));
        Write(writer, Convert.FromHexString(termsDigest));
        return bytes.ToArray();
    }

    /// <summary>Verifies the exact transcript against a responder's offer-only ticket.</summary>
    public static bool VerifyOfferTicket(string termsDigest, DirectPeerPublicIdentity responder, ImmutableArray<byte> ticket)
    {
        if (termsDigest.Length != DigestBytes * 2 || ticket.IsDefaultOrEmpty || ticket.Length > MaximumSignatureBytes)
            return false;
        try { return VerifySignature(responder, EncodeOfferTicket(termsDigest), ticket.AsSpan()); }
        catch (FormatException) { return false; }
    }

    /// <summary>Returns the durable identity of the exact discovery selection and terms of a create command.</summary>
    public static string GetOfferIntentDigest(CreateDirectPeerProposal command)
    {
        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes, Encoding.UTF8, leaveOpen: true);
        Write(writer, Encoding.ASCII.GetBytes(OfferIntentDomain));
        Write(writer, command.CandidateId);
        writer.Write(sizeof(long));
        writer.Write(command.ExpectedCandidateRevision);
        Write(writer, command.Terms.LibraryId);
        Write(writer, command.Terms.BaselineSourceId);
        WriteInteger(writer, (int)command.Terms.RecordKinds);
        WriteInteger(writer, (int)command.Terms.RecordDirections);
        WriteInteger(writer, (int)command.Terms.AudioDirections);
        return Convert.ToHexString(SHA256.HashData(bytes.GetBuffer().AsSpan(0, (int)bytes.Length)));
    }

    /// <summary>Hashes the reviewed scope, revision, and exact local command input for durable replay.</summary>
    public static string GetControlIntentDigest(DirectPeerControlIntent intent)
    {
        using var bytes = new MemoryStream();
        using var writer = new BinaryWriter(bytes, Encoding.UTF8, leaveOpen: true);
        Write(writer, Encoding.ASCII.GetBytes(ControlIntentDomain));
        Write(writer, intent.ScopeId);
        writer.Write(sizeof(long));
        writer.Write(intent.ExpectedRevision);
        writer.Write((byte)intent.Kind);
        WriteOptional(intent.ReviewedDigest);
        WriteOptional(intent.ConfirmedFingerprint);
        return Convert.ToHexString(SHA256.HashData(bytes.GetBuffer().AsSpan(0, (int)bytes.Length)));

        void WriteOptional(string? value)
        {
            writer.Write(value is not null);
            if (value is not null)
                Write(writer, Encoding.UTF8.GetBytes(value));
        }
    }

    /// <summary>Verifies the signed intent against the pinned identity and exact transcript digest.</summary>
    public static bool Verify(string expectedDigest, DirectPeerPublicIdentity identity, DirectPeerSignedProof proof)
    {
        if (proof.SignerId != identity.InstanceId || !string.Equals(expectedDigest, proof.TermsDigest, StringComparison.Ordinal) ||
            proof.Kind is not (DirectPeerProofKind.Approve or DirectPeerProofKind.Refuse or DirectPeerProofKind.Revoke) ||
            proof.Signature.IsDefaultOrEmpty || proof.Signature.Length > MaximumSignatureBytes || expectedDigest.Length != DigestBytes * 2)
            return false;

        try { return VerifySignature(identity, EncodeProof(expectedDigest, proof.SignerId, proof.Kind), proof.Signature.AsSpan()); }
        catch (FormatException) { return false; }
    }

    private static bool VerifySignature(DirectPeerPublicIdentity identity, ReadOnlySpan<byte> data, ReadOnlySpan<byte> signature)
    {
        try
        {
            using var key = ECDsa.Create();
            return ImportIdentity(key, identity) && key.VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
        }
        catch (CryptographicException) { return false; }
    }

    private static bool IsValidIdentity(DirectPeerPublicIdentity identity)
    {
        try
        {
            using var key = ECDsa.Create();
            return ImportIdentity(key, identity);
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private static bool ImportIdentity(ECDsa key, DirectPeerPublicIdentity identity)
    {
        if (identity.InstanceId == Guid.Empty || identity.SubjectPublicKeyInfo.IsDefaultOrEmpty || identity.SubjectPublicKeyInfo.Length > MaximumKeyBytes)
            return false;
        key.ImportSubjectPublicKeyInfo(identity.SubjectPublicKeyInfo.AsSpan(), out var read);
        return read == identity.SubjectPublicKeyInfo.Length &&
            string.Equals(key.ExportParameters(false).Curve.Oid.Value, P256Oid, StringComparison.Ordinal);
    }

    private static void WriteIdentity(BinaryWriter writer, DirectPeerPublicIdentity identity)
    {
        Write(writer, identity.InstanceId);
        Write(writer, SHA256.HashData(identity.SubjectPublicKeyInfo.AsSpan()));
    }

    private static void Write(BinaryWriter writer, Guid value) => Write(writer, value.ToByteArray(bigEndian: true));

    private static void WriteInteger(BinaryWriter writer, int value)
    {
        writer.Write(sizeof(int));
        writer.Write(value);
    }

    private static void Write(BinaryWriter writer, ReadOnlySpan<byte> value)
    {
        writer.Write(value.Length);
        writer.Write(value);
    }
}
