using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace BeetsMan.Desktop.Adapters.PeerSync;

/// <summary>Identifies one control message allowed while negotiating or checking an agreement.</summary>
/// <remarks>2026-11-29: Separate initial control from library data for FR-PEERSYNC-001#ac-mutual-agreement.</remarks>
public enum DirectPeerControlKind : byte
{
    Hello = 1, Proposal = 2, Decision = 3, ControlState = 4, OfferChallenge = 5, OfferTicket = 6, OfferReceipt = 7, ControlReceipt = 8,
    BaselinePull = 9, BaselineManifest = 10, BaselineRow = 11, BaselineApplied = 12,
    OperationsPull = 13, OperationsPage = 14, OperationRow = 15, OperationsAcknowledgment = 16,
    AudioDescribe = 17, AudioOffer = 18, AudioRead = 19, AudioRange = 20,
    NativeBaselinePull = 21, NativeBaselineManifest = 22, NativeBaselineChunk = 23, NativeBaselineApplied = 24,
    NativeMediaManifestPull = 25, NativeMediaManifest = 26, NativeMediaManifestChunk = 27,
    NativeMediaFileOpen = 28, NativeMediaFileReady = 29, NativeMediaRead = 30, NativeMediaRange = 31,
    NativeEditPoll = 32, NativeEditHeader = 33, NativeEditChunk = 34, NativeEditAcknowledgment = 35,
    NativePlaylistPoll = 36, NativePlaylistHeader = 37, NativePlaylistChunk = 38, NativePlaylistAcknowledgment = 39,
    NativeRatingPoll = 40, NativeRatingDelivery = 41, NativeRatingAcknowledgment = 42,
    NativeResolutionOfferHeader = 43, NativeResolutionOfferChunk = 44, NativeResolutionResultHeader = 45, NativeResolutionResultChunk = 46,
    NativeAppResolutionOfferHeader = 47, NativeAppResolutionOfferChunk = 48, NativeAppResolutionResultHeader = 49, NativeAppResolutionResultChunk = 50,
    NativeRatingResolutionOffer = 51, NativeRatingResolutionResult = 52
}

/// <summary>Contains the addressed version 1 control message and its bounded payload.</summary>
/// <remarks>2026-11-29: Bind the agreement and correlation IDs in TEST-PEERSYNC-001 transport.</remarks>
public sealed record DirectPeerControlFrame(DirectPeerControlKind Kind, Guid ScopeId, Guid CorrelationId, ImmutableArray<byte> Payload);

/// <summary>Exchanges bounded control frames over mutually authenticated TLS 1.3.</summary>
/// <remarks>2026-11-29: Enforce control-only traffic and exact key pins for FR-PEERSYNC-001#ac-mutual-agreement.</remarks>
/// <remarks>2026-11-29: Record the failed TLS invariant without including certificate details for TEST-PEERSYNC-001.</remarks>
/// <remarks>2026-11-29: Require the responder's in-channel confirmation of the exact client key for FR-PEERSYNC-001#ac-mutual-agreement.</remarks>
public sealed class DirectPeerControlChannel : IAsyncDisposable
{
    private const int HeaderSize = 38;
    private const int MaximumPayload = 64 * 1024;
    private const int ProtocolVersion = 1;
    private const string P256Oid = "1.2.840.10045.3.1.7";
    private static readonly SslApplicationProtocol ApplicationProtocol = new("beets-man-peer/1");
    private readonly SslStream connection;

    private DirectPeerControlChannel(SslStream connection, ImmutableArray<byte> localKey, ImmutableArray<byte> peerKey)
    {
        this.connection = connection;
        LocalKey = localKey;
        PeerKey = peerKey;
    }

    /// <summary>Gets the remote TLS public key for the application identity check and transcript review.</summary>
    public ImmutableArray<byte> PeerKey { get; }

    /// <summary>Gets the local certificate key when binding a session to its current desktop identity.</summary>
    internal ImmutableArray<byte> LocalKey { get; }

    /// <summary>Authenticates the locally initiated connection, requiring the exact pin when one was supplied.</summary>
    public static Task<DirectPeerControlChannel> ConnectAsync(Stream stream, X509Certificate2 identity,
        ImmutableArray<byte> expectedPeerKey, TimeProvider clock, CancellationToken token) =>
        AuthenticateAsync(stream, identity, expectedPeerKey, clock, accept: false, token);

    /// <summary>Authenticates an incoming connection, requiring proof of possession of the remote certificate key.</summary>
    public static Task<DirectPeerControlChannel> AcceptAsync(Stream stream, X509Certificate2 identity,
        ImmutableArray<byte> expectedPeerKey, TimeProvider clock, CancellationToken token) =>
        AuthenticateAsync(stream, identity, expectedPeerKey, clock, accept: true, token);

    /// <summary>Reads the next control frame, or returns null after the peer closes between frames.</summary>
    /// <remarks>One reader and one writer can use a channel concurrently. An incomplete or malformed read closes that connection.</remarks>
    public async ValueTask<DirectPeerControlFrame?> ReadAsync(CancellationToken token)
    {
        var header = new byte[HeaderSize];
        try
        {
            if (await connection.ReadAsync(header.AsMemory(0, 1), token).ConfigureAwait(false) == 0)
                return null;
            await connection.ReadExactlyAsync(header.AsMemory(1), token).ConfigureAwait(false);
            var length = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(34));
            var kind = (DirectPeerControlKind)header[1];
            var scope = new Guid(header.AsSpan(2, 16), bigEndian: true);
            var correlation = new Guid(header.AsSpan(18, 16), bigEndian: true);
            if (header[0] != ProtocolVersion || !IsFrameValid(kind, scope, correlation, length))
                throw new InvalidDataException("Invalid direct peer control frame.");
            var payload = new byte[length];
            await connection.ReadExactlyAsync(payload.AsMemory(), token).ConfigureAwait(false);
            return new(kind, scope, correlation, [.. payload]);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Writes an addressed control frame as one complete protocol message.</summary>
    public async ValueTask WriteAsync(DirectPeerControlFrame frame, CancellationToken token)
    {
        if (frame.Payload.IsDefault || !IsFrameValid(frame.Kind, frame.ScopeId, frame.CorrelationId, frame.Payload.Length))
            throw new ArgumentException("Invalid direct peer control frame.", nameof(frame));
        var length = frame.Payload.Length;
        var bytes = new byte[HeaderSize + length];
        bytes[0] = ProtocolVersion;
        bytes[1] = (byte)frame.Kind;
        frame.ScopeId.TryWriteBytes(bytes.AsSpan(2, 16), bigEndian: true, out _);
        frame.CorrelationId.TryWriteBytes(bytes.AsSpan(18, 16), bigEndian: true, out _);
        BinaryPrimitives.WriteInt32BigEndian(bytes.AsSpan(34), length);
        frame.Payload.AsSpan().CopyTo(bytes.AsSpan(HeaderSize));
        try
        {
            await connection.WriteAsync(bytes.AsMemory(), token).ConfigureAwait(false);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => connection.DisposeAsync();

    private static bool IsFrameValid(DirectPeerControlKind kind, Guid scope, Guid correlation, int length) =>
        correlation != Guid.Empty && length is > 0 and <= MaximumPayload && (kind switch
        {
            DirectPeerControlKind.Hello => scope == Guid.Empty,
            DirectPeerControlKind.Proposal or DirectPeerControlKind.Decision or DirectPeerControlKind.ControlState => scope != Guid.Empty,
            DirectPeerControlKind.OfferChallenge => scope != Guid.Empty && length == 52,
            DirectPeerControlKind.OfferTicket => scope != Guid.Empty && length <= 80,
            DirectPeerControlKind.OfferReceipt or DirectPeerControlKind.ControlReceipt => scope != Guid.Empty && length == SHA256.HashSizeInBytes,
            DirectPeerControlKind.BaselinePull => scope != Guid.Empty && length == DirectPeerBaselineWire.PullLength,
            DirectPeerControlKind.BaselineManifest => scope != Guid.Empty && length == DirectPeerBaselineWire.ManifestLength,
            DirectPeerControlKind.BaselineRow or DirectPeerControlKind.OperationRow => scope != Guid.Empty &&
                length is > DirectPeerBaselineWire.ChunkHeader and <= DirectPeerBaselineWire.MaximumChunkFrame,
            DirectPeerControlKind.BaselineApplied => scope != Guid.Empty && length == SHA256.HashSizeInBytes,
            DirectPeerControlKind.OperationsPull => scope != Guid.Empty && length == DirectPeerRecordWire.PullLength,
            DirectPeerControlKind.OperationsPage => scope != Guid.Empty && length == DirectPeerRecordWire.PageLength,
            DirectPeerControlKind.OperationsAcknowledgment => scope != Guid.Empty && length == DirectPeerRecordWire.AcknowledgmentLength,
            DirectPeerControlKind.AudioDescribe => scope != Guid.Empty && length == DirectPeerAudioWire.DescribeLength,
            DirectPeerControlKind.AudioOffer => scope != Guid.Empty && length == DirectPeerAudioWire.OfferLength,
            DirectPeerControlKind.AudioRead => scope != Guid.Empty && length == DirectPeerAudioWire.ReadLength,
            DirectPeerControlKind.AudioRange => scope != Guid.Empty && length is > DirectPeerAudioWire.RangeHeader and
                <= DirectPeerAudioWire.RangeHeader + DirectPeerAudioWire.ChunkBytes,
            DirectPeerControlKind.NativeBaselinePull => scope != Guid.Empty && length == DirectNativeBaselineWire.PullLength,
            DirectPeerControlKind.NativeBaselineManifest => scope != Guid.Empty && length == DirectNativeBaselineWire.HeaderLength,
            DirectPeerControlKind.NativeBaselineChunk => scope != Guid.Empty && length is > DirectNativeBaselineWire.ChunkPrefix and
                <= DirectNativeBaselineWire.ChunkPrefix + DirectNativeBaselineWire.ChunkBytes,
            DirectPeerControlKind.NativeBaselineApplied => scope != Guid.Empty && length == DirectNativeBaselineWire.ReceiptLength,
            DirectPeerControlKind.NativeMediaManifestPull => scope != Guid.Empty && length == DirectNativeMediaWire.ManifestPullLength,
            DirectPeerControlKind.NativeMediaManifest => scope != Guid.Empty && length == DirectNativeMediaWire.ManifestHeaderLength,
            DirectPeerControlKind.NativeMediaManifestChunk => scope != Guid.Empty && length is > DirectNativeMediaWire.ManifestChunkPrefix and
                <= DirectNativeMediaWire.ManifestChunkPrefix + DirectNativeMediaWire.ChunkBytes,
            DirectPeerControlKind.NativeMediaFileOpen => scope != Guid.Empty && length == DirectNativeMediaWire.FileOpenLength,
            DirectPeerControlKind.NativeMediaFileReady => scope != Guid.Empty && length == DirectNativeMediaWire.FileReadyLength,
            DirectPeerControlKind.NativeMediaRead => scope != Guid.Empty && length == DirectNativeMediaWire.ReadLength,
            DirectPeerControlKind.NativeMediaRange => scope != Guid.Empty && length is > DirectNativeMediaWire.RangeHeader and
                <= DirectNativeMediaWire.RangeHeader + DirectNativeMediaWire.ChunkBytes,
            DirectPeerControlKind.NativeEditPoll or DirectPeerControlKind.NativeEditAcknowledgment or
            DirectPeerControlKind.NativePlaylistPoll or DirectPeerControlKind.NativePlaylistAcknowledgment or
            DirectPeerControlKind.NativeRatingPoll or DirectPeerControlKind.NativeRatingDelivery or DirectPeerControlKind.NativeRatingAcknowledgment or
            DirectPeerControlKind.NativeRatingResolutionOffer or DirectPeerControlKind.NativeRatingResolutionResult =>
                scope != Guid.Empty && length <= DirectNativeEditExchangeJson.MaximumControlBytes,
            DirectPeerControlKind.NativeEditHeader or DirectPeerControlKind.NativePlaylistHeader or
            DirectPeerControlKind.NativeResolutionOfferHeader or DirectPeerControlKind.NativeResolutionResultHeader or
            DirectPeerControlKind.NativeAppResolutionOfferHeader or DirectPeerControlKind.NativeAppResolutionResultHeader =>
                scope != Guid.Empty && length == DirectNativeBaselineWire.HeaderLength,
            DirectPeerControlKind.NativeEditChunk or DirectPeerControlKind.NativePlaylistChunk or
            DirectPeerControlKind.NativeResolutionOfferChunk or DirectPeerControlKind.NativeResolutionResultChunk or
            DirectPeerControlKind.NativeAppResolutionOfferChunk or DirectPeerControlKind.NativeAppResolutionResultChunk =>
                scope != Guid.Empty && length is > DirectNativeBaselineWire.ChunkPrefix and
                <= DirectNativeBaselineWire.ChunkPrefix + DirectNativeBaselineWire.ChunkBytes,
            _ => false
        });

    private static async Task<DirectPeerControlChannel> AuthenticateAsync(Stream stream, X509Certificate2 identity,
        ImmutableArray<byte> expectedPeerKey, TimeProvider clock, bool accept, CancellationToken token)
    {
        var connection = new SslStream(stream, leaveInnerStreamOpen: false);
        try
        {
            var localKey = ReadCertifiedKey(identity, clock.GetUtcNow());
            if (!identity.HasPrivateKey || localKey.IsDefaultOrEmpty || !expectedPeerKey.IsDefault && expectedPeerKey.IsEmpty)
                throw new AuthenticationException("Invalid direct peer TLS identity or key pin.");
            ImmutableArray<byte> peerKey = default;

            var check = new RemoteCertificateValidationCallback((_, certificate, _, _) =>
            {
                var candidate = ReadCertifiedKey(certificate, clock.GetUtcNow());
                if (candidate.IsDefaultOrEmpty || candidate.AsSpan().SequenceEqual(localKey.AsSpan()) ||
                    !expectedPeerKey.IsDefault && !candidate.AsSpan().SequenceEqual(expectedPeerKey.AsSpan()))
                    return false;
                peerKey = candidate;
                return true;
            });

            if (accept)
                await connection.AuthenticateAsServerAsync(ServerOptions(identity, check), token).ConfigureAwait(false);
            else
                await connection.AuthenticateAsClientAsync(ClientOptions(identity, check), token).ConfigureAwait(false);
            // Only the accepting endpoint can confirm that it validated the initiating credential.
            var mutual = connection.IsMutuallyAuthenticated;
            var encrypted = connection.IsEncrypted;
            var protocol = connection.SslProtocol;
            var applicationProtocol = connection.NegotiatedApplicationProtocol == ApplicationProtocol;
            var peerKeyValidated = !peerKey.IsDefaultOrEmpty;
            if ((accept && !mutual) || !encrypted || protocol != SslProtocols.Tls13 || !applicationProtocol || !peerKeyValidated)
                throw new AuthenticationException($"Direct peer TLS authentication was incomplete. Server: {accept}, mutual: {mutual}, " +
                    $"encrypted: {encrypted}, protocol: {protocol}, ALPN match: {applicationProtocol}, peer key validated: {peerKeyValidated}.");

            if (accept)
                await connection.WriteAsync(SHA256.HashData(peerKey.AsSpan()), token).ConfigureAwait(false);
            else
                await VerifyClientKeyReceiptAsync(connection, localKey, token).ConfigureAwait(false);
            return new(connection, localKey, peerKey);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task VerifyClientKeyReceiptAsync(SslStream connection, ImmutableArray<byte> localKey, CancellationToken token)
    {
        var confirmed = new byte[SHA256.HashSizeInBytes];
        try { await connection.ReadExactlyAsync(confirmed, token).ConfigureAwait(false); }
        catch (EndOfStreamException error) { throw new AuthenticationException("The direct peer did not confirm the client certificate.", error); }
        if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(localKey.AsSpan()), confirmed))
            throw new AuthenticationException("The direct peer confirmed a different client certificate.");
    }

    private static SslServerAuthenticationOptions ServerOptions(X509Certificate2 identity, RemoteCertificateValidationCallback check) => new()
    {
        ServerCertificateContext = SslStreamCertificateContext.Create(identity, null, offline: true),
        ClientCertificateRequired = true,
        EnabledSslProtocols = SslProtocols.Tls13,
        ApplicationProtocols = [ApplicationProtocol],
        AllowTlsResume = false,
        AllowRenegotiation = false,
        CertificateChainPolicy = CreateLocalPeerChainPolicy(),
        RemoteCertificateValidationCallback = check
    };

    private static SslClientAuthenticationOptions ClientOptions(X509Certificate2 identity, RemoteCertificateValidationCallback check) => new()
    {
        TargetHost = "beets-man-peer",
        ClientCertificateContext = SslStreamCertificateContext.Create(identity, null, offline: true),
        EnabledSslProtocols = SslProtocols.Tls13,
        ApplicationProtocols = [ApplicationProtocol],
        AllowTlsResume = false,
        AllowRenegotiation = false,
        CertificateChainPolicy = CreateLocalPeerChainPolicy(),
        RemoteCertificateValidationCallback = check
    };

    private static X509ChainPolicy CreateLocalPeerChainPolicy() => new()
    {
        DisableCertificateDownloads = true,
        RevocationMode = X509RevocationMode.NoCheck
    };

    private static ImmutableArray<byte> ReadCertifiedKey(X509Certificate? certificate, DateTimeOffset now)
    {
        var utc = now.UtcDateTime;
        if (certificate is not X509Certificate2 presented || utc < presented.NotBefore.ToUniversalTime() || utc > presented.NotAfter.ToUniversalTime())
            return [];
        using var key = presented.GetECDsaPublicKey();
        return key is not null && string.Equals(key.ExportParameters(false).Curve.Oid.Value, P256Oid, StringComparison.Ordinal)
            ? [.. key.ExportSubjectPublicKeyInfo()] : [];
    }
}
