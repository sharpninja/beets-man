using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using BeetsMan.Desktop.Adapters.Host;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MediaSync;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Host.IntegrationTests;

/// <summary>Checks the abbreviated Syncthing device identities shown on SCR50.</summary>
/// <remarks>2026-11-26: Verify that FR-FILESYNC-001#ac-layouts projects the registered Android receiver within the authenticated directory.</remarks>
public sealed class AndroidDirectoryIdentityTests
{
    internal const string PixelIdentity = "P56IOI7-MZJNU2Y-IQGDREY-DM2MGTI-MGL3BXN-PQ6W5BM-TBBZ4TJ-XZWICQ2";
    internal const string TabletIdentity = "MFZWI3D-BONSGYC-YLTMRWG-C43ENR5-QXGZDMM-FZWI3DP-BONSGYY-LTMRWAD";
    internal const string PixelPrefix = "P56IOI7";
    internal const string TabletPrefix = "MFZWI3D";
    internal const string NativeEndpoint = "http://127.0.0.1:1/";

    /// <summary>Binds the same directory assertions to LiteDB, private HTTPS, and the desktop CQRS adapter.</summary>
    /// <remarks>2026-11-26: Verify the production SCR50 device scope for FR-FILESYNC-001#ac-layouts.</remarks>
    [Fact]
    public async Task ProductionDirectoryDisplaysOnlyTheAuthorizedAndroidPrefixes()
    {
        using var production = new PlaylistHttpsIntegrationTests();
        await production.VerifyAndroidDirectoryIdentitiesAsync();
    }

    /// <summary>Proves the observed prefix, peer scope, and optional legacy field with independent responses.</summary>
    [Theory]
    [InlineData("correct", null)]
    [InlineData("older host", null)]
    [InlineData("swapped prefix", "exact registered ID prefixes")]
    [InlineData("full identity", "must omit full native identities")]
    [InlineData("foreign registration", "only the caller's active Android registrations")]
    [InlineData("malformed hint", null)]
    public async Task UsesOnlyTheRegisteredReceiverPrefix(string fixture, string? rejection)
    {
        var library = Guid.NewGuid();
        var phone = Guid.NewGuid();
        var tablet = Guid.NewGuid();
        var origin = Guid.NewGuid();
        using var stub = new DirectoryStub(library, phone, tablet, fixture);
        using var client = new HttpClient(stub) { BaseAddress = new("https://localhost/") };
        Task Check() => VerifyWireAsync(client, library, phone, tablet, "directory-fixture", fixture == "older host");
        if (fixture == "malformed hint")
        {
            var state = await ReadThroughDesktopAsync(client, library, origin, "directory-fixture");
            Assert.Equal(2, state.Peers.Length);
            Assert.Null(Assert.Single(state.Peers, peer => peer.PeerId == phone).SyncthingDeviceIdPrefix);
            Assert.Equal(TabletPrefix, Assert.Single(state.Peers, peer => peer.PeerId == tablet).SyncthingDeviceIdPrefix);
            return;
        }
        if (rejection is null)
        {
            await Check();
            var state = await ReadThroughDesktopAsync(client, library, origin, "directory-fixture");
            Assert.Equal(new[] { phone, tablet }.Order(), state.Peers.Select(peer => peer.PeerId).Order());
            VerifyDesktopPrefixes(state, phone, tablet, fixture == "older host");
        }
        else
            Assert.Contains(rejection, (await Assert.ThrowsAnyAsync<XunitException>(Check)).Message, StringComparison.Ordinal);
    }

    /// <summary>Uses the same exact projection assertions with either the mock or production host.</summary>
    internal static void VerifyDesktopPrefixes(MediaSyncState state, Guid phone, Guid tablet, bool legacy)
    {
        Assert.Equal(legacy ? null : PixelPrefix, Assert.Single(state.Peers, peer => peer.PeerId == phone).SyncthingDeviceIdPrefix);
        Assert.Equal(legacy ? null : TabletPrefix, Assert.Single(state.Peers, peer => peer.PeerId == tablet).SyncthingDeviceIdPrefix);
    }

    /// <summary>Verifies the same raw wire response against the independent mock and authenticated production route.</summary>
    internal static async Task VerifyWireAsync(HttpClient client, Guid library, Guid phone, Guid tablet, string credential, bool legacy)
    {
        var token = TestContext.Current.CancellationToken;
        using var anonymous = await ReadAsync(client, library, null, token);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        using var forbidden = await ReadAsync(client, Guid.NewGuid(), credential, token);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        using var response = await ReadAsync(client, library, credential, token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var raw = await response.Content.ReadAsStringAsync(token);
        Assert.True(!raw.Contains(PixelIdentity, StringComparison.Ordinal) && !raw.Contains(TabletIdentity, StringComparison.Ordinal) &&
            !raw.Contains(TabletIdentity.Replace("-", string.Empty, StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase),
            "The directory must omit full native identities.");
        Assert.DoesNotContain(NativeEndpoint, raw, StringComparison.OrdinalIgnoreCase);
        using var document = JsonDocument.Parse(raw);
        var peers = document.RootElement.GetProperty("peers").EnumerateArray().ToArray();
        Assert.True(peers.Select(peer => peer.GetProperty("peerId").GetGuid()).Order().SequenceEqual(new[] { phone, tablet }.Order()),
            "The directory must show only the caller's active Android registrations.");
        Assert.True(ReadPrefix(phone) == (legacy ? null : PixelPrefix) && ReadPrefix(tablet) == (legacy ? null : TabletPrefix),
            "The directory must show the exact registered ID prefixes.");

        string? ReadPrefix(Guid id) => peers.Single(peer => peer.GetProperty("peerId").GetGuid() == id)
            .TryGetProperty("syncthingDeviceIdPrefix", out var prefix) ? prefix.GetString() : null;
    }

    /// <summary>Runs the real HTTP adapter and registered CQRS query over the supplied HTTP transport.</summary>
    internal static async Task<MediaSyncState> ReadThroughDesktopAsync(HttpClient client, Guid library, Guid origin, string credential)
    {
        var gateway = new HttpDevicePlaylistExportHost(client, client.BaseAddress!, library, new SessionCredential(library, origin, credential));
        var dispatch = new MediaMirrorHandlers(gateway).Register(new RequestDispatcher.Builder()).Build();
        return Assert.IsType<Outcome<MediaSyncState>.Success>(await dispatch.QueryAsync(new GetMediaSyncState(),
            new(Guid.NewGuid(), origin), TestContext.Current.CancellationToken)).Value;
    }

    private static async Task<HttpResponseMessage> ReadAsync(HttpClient client, Guid library, string? credential, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"api/v1/libraries/{library:D}/media-sync");
        if (credential is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        return await client.SendAsync(request, token);
    }

    private sealed class DirectoryStub(Guid library, Guid phone, Guid tablet, string fixture) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Headers.Authorization is null)
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            if (request.RequestUri?.AbsolutePath != $"/api/v1/libraries/{library:D}/media-sync")
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            object[] peers = fixture switch
            {
                "older host" => [LegacyPeer(phone), LegacyPeer(tablet)],
                "full identity" => [Peer(phone, PixelIdentity), Peer(tablet, TabletPrefix)],
                "swapped prefix" => [Peer(phone, TabletPrefix), Peer(tablet, PixelPrefix)],
                "foreign registration" => [Peer(phone, PixelPrefix), Peer(tablet, TabletPrefix), Peer(Guid.NewGuid(), PixelPrefix)],
                "malformed hint" => [Peer(phone, "bad"), Peer(tablet, TabletPrefix)],
                _ => [Peer(phone, PixelPrefix), Peer(tablet, TabletPrefix)]
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { RequestMessage = request, Content = JsonContent.Create(new { Revision = 1, Peers = peers, Shares = Array.Empty<object>() }) });
        }

        private static object Peer(Guid peerId, string prefix) => new
            { PeerId = peerId, Name = "Android", Kind = 2, Connected = true, ConnectionKnown = true, ConnectionGeneration = 1, SyncthingDeviceIdPrefix = prefix };
        private static object LegacyPeer(Guid peerId) => new
            { PeerId = peerId, Name = "Android", Kind = 2, Connected = true, ConnectionKnown = true, ConnectionGeneration = 1 };
    }

    private sealed class SessionCredential(Guid library, Guid origin, string credential) : IRegisteredHostTokenProvider
    {
        public ValueTask<string?> GetTokenAsync(Guid libraryId, Guid originInstanceId, CancellationToken cancellationToken) =>
            ValueTask.FromResult(libraryId == library && originInstanceId == origin ? credential : null);
    }
}
