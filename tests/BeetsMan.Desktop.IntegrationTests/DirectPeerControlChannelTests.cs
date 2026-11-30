using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Runtime.Versioning;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Tests;
using BeetsMan.Testing;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Verifies actual peer controls over loopback sockets and two independent TLS certificates.</summary>
/// <remarks>2026-11-29: Bind the TEST-PEERSYNC-001 transport assertions to FR-PEERSYNC-001#ac-mutual-agreement.</remarks>
public sealed partial class DirectPeerControlChannelTests : IDisposable
{
    private static readonly SslApplicationProtocol PeerProtocol = new("beets-man-peer/1");
    private readonly List<string> windowsKeyNames = [];

    /// <summary>Exercises both pairing identities, a pinned reconnect, wrong pins and malformed frames.</summary>
    [Fact]
    public async Task ControlChannel_MatchesContract()
    {
        using var server = CreateCertificate();
        using var client = CreateCertificate();
        using var imposter = CreateCertificate();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        stop.CancelAfter(TimeSpan.FromSeconds(20));
        var token = stop.Token;
        var observed = await WithPairAsync(server, client, default, default, ExchangeControlAsync, token);
        var pinned = await WithPairAsync(server, client, Key(client), Key(server), (_, _, _) => Task.FromResult(true), token);
        var wrongServer = await RejectPinAsync(server, client, Key(client), Key(imposter), serverPin: true, token);
        var wrongClient = await RejectPinAsync(server, client, Key(imposter), Key(server), serverPin: false, token);
        var wrongKind = await RejectFrameAsync(server, client, kind: 128, length: 1, token);
        var oversized = await RejectFrameAsync(server, client, (byte)DirectPeerControlKind.Proposal, length: 65537, token);

        DirectPeerControlAssertions.Verify(new(observed.BothKeys, observed.Hello, observed.Proposal, pinned, wrongServer, wrongClient, wrongKind, oversized));

        async Task<(bool BothKeys, bool Hello, bool Proposal)> ExchangeControlAsync(DirectPeerControlChannel accepting,
            DirectPeerControlChannel initiating, CancellationToken cancellation)
        {
            var bothKeys = accepting.PeerKey.AsSpan().SequenceEqual(Key(client).AsSpan()) && initiating.PeerKey.AsSpan().SequenceEqual(Key(server).AsSpan());
            DirectPeerControlFrame hello = new(DirectPeerControlKind.Hello, Guid.Empty, Guid.NewGuid(), [1, 2, 3]);
            DirectPeerControlFrame proposal = new(DirectPeerControlKind.Proposal, Guid.NewGuid(), Guid.NewGuid(), [4, 5, 6]);
            await initiating.WriteAsync(hello, cancellation).ConfigureAwait(false);
            var helloReceived = await accepting.ReadAsync(cancellation).ConfigureAwait(false);
            await accepting.WriteAsync(proposal, cancellation).ConfigureAwait(false);
            var proposalReceived = await initiating.ReadAsync(cancellation).ConfigureAwait(false);
            return (bothKeys, Matches(hello, helloReceived), Matches(proposal, proposalReceived));
        }
    }

    /// <summary>Requires a matching confirmation from a mutually authenticated responder before opening control traffic.</summary>
    /// <remarks>2026-11-29: Bind the TEST-PEERSYNC-001 certificate receipt checks on both native TLS stacks.</remarks>
    [Fact]
    public async Task ControlChannel_RequiresReceiptForTheExactInitiatingCertificate()
    {
        using var server = CreateCertificate();
        using var client = CreateCertificate();
        using var anonymousPin = CreateCertificate();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(20));
        var token = deadline.Token;
        var anonymous = await RejectAnonymousClientAsync(server, Key(anonymousPin), token);
        var success = await WithPairAsync(server, client, Key(client), Key(server), (_, _, _) => Task.FromResult(true), token);
        var wrong = await RejectReceiptAsync(server, client, sendWrongReceipt: true, token);
        var missing = await RejectReceiptAsync(server, client, sendWrongReceipt: false, token);
        DirectPeerTlsReceiptAssertions.Verify(new(success, wrong, missing, anonymous));
    }

    private static Task<bool> RejectReceiptAsync(X509Certificate2 server, X509Certificate2 client, bool sendWrongReceipt, CancellationToken token) =>
        WithSocketsAsync(async (incoming, outgoing) =>
        {
            var initiating = DirectPeerControlChannel.ConnectAsync(outgoing, client, Key(server), TimeProvider.System, token);
            await using (var raw = new SslStream(incoming, leaveInnerStreamOpen: false))
            {
                var clientPin = Key(client);
                await raw.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ServerCertificateContext = SslStreamCertificateContext.Create(server, null, offline: true),
                    ClientCertificateRequired = true,
                    EnabledSslProtocols = SslProtocols.Tls13,
                    ApplicationProtocols = [PeerProtocol],
                    AllowTlsResume = false,
                    RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate is X509Certificate2 remote &&
                        Key(remote).AsSpan().SequenceEqual(clientPin.AsSpan())
                }, token).ConfigureAwait(false);
                Assert.True(raw.IsMutuallyAuthenticated);
                if (sendWrongReceipt)
                    await raw.WriteAsync(new byte[SHA256.HashSizeInBytes], token).ConfigureAwait(false);
                else
                    await raw.ShutdownAsync().ConfigureAwait(false);
            }
            var failure = await Record.ExceptionAsync(async () => { await using var channel = await initiating.ConfigureAwait(false); }).ConfigureAwait(false);
            return failure is AuthenticationException;
        }, token);

    private static Task<bool> RejectAnonymousClientAsync(X509Certificate2 server, ImmutableArray<byte> requiredClient, CancellationToken token) =>
        WithSocketsAsync(async (incoming, outgoing) =>
        {
            var accepting = DirectPeerControlChannel.AcceptAsync(incoming, server, requiredClient, TimeProvider.System, token);
            await using var raw = new SslStream(outgoing, leaveInnerStreamOpen: false);
            try
            {
                await raw.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
                {
                    TargetHost = "beets-man-peer",
                    EnabledSslProtocols = SslProtocols.Tls13,
                    ApplicationProtocols = [PeerProtocol],
                    AllowTlsResume = false,
                    RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate is X509Certificate2 remote &&
                        Key(remote).AsSpan().SequenceEqual(Key(server).AsSpan())
                }, token).ConfigureAwait(false);
            }
            catch (AuthenticationException) { }
            catch (IOException) { }
            var rejected = await Record.ExceptionAsync(async () => { await using var channel = await accepting.ConfigureAwait(false); }).ConfigureAwait(false);
            return rejected is AuthenticationException;
        }, token);

    private static bool Matches(DirectPeerControlFrame sent, DirectPeerControlFrame? received) => received is not null &&
        sent.Kind == received.Kind && sent.ScopeId == received.ScopeId && sent.CorrelationId == received.CorrelationId &&
        sent.Payload.AsSpan().SequenceEqual(received.Payload.AsSpan());

    internal static Task<T> WithPairAsync<T>(X509Certificate2 server, X509Certificate2 client, ImmutableArray<byte> expectedClient,
        ImmutableArray<byte> expectedServer, Func<DirectPeerControlChannel, DirectPeerControlChannel, CancellationToken, Task<T>> exchange, CancellationToken token) =>
        WithSocketsAsync(async (incoming, outgoing) =>
        {
            var accepting = DirectPeerControlChannel.AcceptAsync(incoming, server, expectedClient, TimeProvider.System, token);
            var initiating = DirectPeerControlChannel.ConnectAsync(outgoing, client, expectedServer, TimeProvider.System, token);
            try
            {
                await Task.WhenAll(accepting, initiating).ConfigureAwait(false);
                return await exchange(accepting.Result, initiating.Result, token).ConfigureAwait(false);
            }
            finally
            {
                if (accepting.IsCompletedSuccessfully)
                    await accepting.Result.DisposeAsync().ConfigureAwait(false);
                if (initiating.IsCompletedSuccessfully)
                    await initiating.Result.DisposeAsync().ConfigureAwait(false);
            }
        }, token);

    private static Task<bool> RejectPinAsync(X509Certificate2 server, X509Certificate2 client, ImmutableArray<byte> expectedClient,
        ImmutableArray<byte> expectedServer, bool serverPin, CancellationToken token) => WithSocketsAsync(async (incoming, outgoing) =>
        {
            var accepting = DirectPeerControlChannel.AcceptAsync(incoming, server, expectedClient, TimeProvider.System, token);
            var initiating = DirectPeerControlChannel.ConnectAsync(outgoing, client, expectedServer, TimeProvider.System, token);
            try { await Task.WhenAll(accepting, initiating).ConfigureAwait(false); }
            catch (AuthenticationException) { }
            catch (IOException) { }
            finally
            {
                if (accepting.IsCompletedSuccessfully)
                    await accepting.Result.DisposeAsync().ConfigureAwait(false);
                if (initiating.IsCompletedSuccessfully)
                    await initiating.Result.DisposeAsync().ConfigureAwait(false);
            }
            var rejected = serverPin ? initiating : accepting;
            return rejected.Exception?.GetBaseException() is AuthenticationException;
        }, token);

    private static Task<bool> RejectFrameAsync(X509Certificate2 server, X509Certificate2 client, byte kind, int length, CancellationToken token) =>
        WithSocketsAsync(async (incoming, outgoing) =>
        {
            var accepting = DirectPeerControlChannel.AcceptAsync(incoming, server, Key(client), TimeProvider.System, token);
            await using var raw = new SslStream(outgoing, leaveInnerStreamOpen: false);
            await raw.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = "beets-man-peer",
                ClientCertificateContext = SslStreamCertificateContext.Create(client, null, offline: true),
                EnabledSslProtocols = SslProtocols.Tls13,
                ApplicationProtocols = [PeerProtocol],
                AllowTlsResume = false,
                RemoteCertificateValidationCallback = (_, certificate, _, _) => certificate is X509Certificate2 remote &&
                    Key(remote).AsSpan().SequenceEqual(Key(server).AsSpan())
            }, token).ConfigureAwait(false);
            await using var channel = await accepting.ConfigureAwait(false);
            var receipt = new byte[SHA256.HashSizeInBytes];
            await raw.ReadExactlyAsync(receipt, token).ConfigureAwait(false);
            Assert.Equal(SHA256.HashData(Key(client).AsSpan()), receipt);
            var invalid = new byte[38];
            invalid[0] = 1;
            invalid[1] = kind;
            Guid.NewGuid().TryWriteBytes(invalid.AsSpan(2, 16), bigEndian: true, out _);
            Guid.NewGuid().TryWriteBytes(invalid.AsSpan(18, 16), bigEndian: true, out _);
            BinaryPrimitives.WriteInt32BigEndian(invalid.AsSpan(34), length);
            await raw.WriteAsync(invalid.AsMemory(), token).ConfigureAwait(false);
            // Reject the header alone. An invalid declaration must never wait for the advertised payload.
            var rejected = await Record.ExceptionAsync(async () => await channel.ReadAsync(token).ConfigureAwait(false)).ConfigureAwait(false);
            return rejected is InvalidDataException;
        }, token);

    private static async Task<T> WithSocketsAsync<T>(Func<Stream, Stream, Task<T>> exchange, CancellationToken token)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var client = new TcpClient(AddressFamily.InterNetwork);
        await client.ConnectAsync((IPEndPoint)listener.LocalEndpoint, token).ConfigureAwait(false);
        using var incoming = await listener.AcceptTcpClientAsync(token).ConfigureAwait(false);
        return await exchange(incoming.GetStream(), client.GetStream()).ConfigureAwait(false);
    }

    private X509Certificate2 CreateCertificate()
    {
        using var key = OperatingSystem.IsWindows() ? CreateWindowsKey() : ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=beets-man-peer", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
        var now = DateTimeOffset.UtcNow;
        return request.CreateSelfSigned(now.AddMinutes(-2), now.AddHours(1));
    }

    [SupportedOSPlatform("windows")]
    private ECDsa CreateWindowsKey()
    {
        var name = $"BeetsMan.DirectPeer.Test.{Guid.NewGuid():N}";
        var provider = CngProvider.MicrosoftSoftwareKeyStorageProvider;
        Assert.False(CngKey.Exists(name, provider));
        windowsKeyNames.Add(name);
        using var key = CngKey.Create(CngAlgorithm.ECDsaP256, name, new CngKeyCreationParameters
        {
            Provider = provider,
            KeyUsage = CngKeyUsages.Signing,
            ExportPolicy = CngExportPolicies.None
        });
        return new ECDsaCng(key);
    }

    /// <summary>Removes only the uniquely named CNG keys created by this fixture.</summary>
    public void Dispose()
    {
        if (!OperatingSystem.IsWindows())
            return;
        var provider = CngProvider.MicrosoftSoftwareKeyStorageProvider;
        foreach (var name in windowsKeyNames)
        {
            if (!CngKey.Exists(name, provider))
                continue;
            using var key = CngKey.Open(name, provider);
            key.Delete();
        }
    }

    private static ImmutableArray<byte> Key(X509Certificate2 certificate)
    {
        using var key = certificate.GetECDsaPublicKey() ?? throw new InvalidDataException("Fixture certificate has no ECDSA key.");
        return [.. key.ExportSubjectPublicKeyInfo()];
    }
}
