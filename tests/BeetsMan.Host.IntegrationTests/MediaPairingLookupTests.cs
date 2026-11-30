using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using BeetsMan.Host.Contracts.V1;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Host.IntegrationTests;

/// <summary>Verifies the authenticated, side-effect-free lookup behind the Pair Media Peer dialog.</summary>
/// <remarks>2026-11-26: Cover the STB10 reviewed Android and PC destinations for FR-FILESYNC-001#ac-mirror and ac-layouts.</remarks>
public sealed class MediaPairingLookupTests
{
    internal const string AndroidRoot = "/storage/emulated/0/Music/Beets";
    internal const string WindowsRoot = "D:/Media/Music";

    /// <summary>Runs the existing receipt and restart checks in the same focused group as the lookup.</summary>
    /// <remarks>2026-11-26: Keep the prior FR-FILESYNC-001#ac-mirror and ac-layouts assertions against the shared destination logic.</remarks>
    [Fact]
    public async Task PairMediaPeerPersistsTheLayoutAndReplaysAfterHostRestart()
    {
        using var host = new PlaylistHttpsIntegrationTests();
        await host.VerifyPairCommandAgainstHttpsAsync();
    }

    /// <summary>Proves the lookup checks authorization, native identity, role, destination and absence of native offers.</summary>
    [Theory]
    [InlineData("correct", null)]
    [InlineData("crossed library", "must reject a different library")]
    [InlineData("wrong destination", "must return the configured Android destination")]
    [InlineData("early offer", "must not offer a share")]
    [InlineData("production", null)]
    public async Task ResolvesOnlyAuthorizedConfiguredPeers(string fixture, string? rejection)
    {
        if (fixture == "production")
        {
            using var host = new PlaylistHttpsIntegrationTests();
            await host.VerifyPairingLookupAgainstHttpsAsync();
            return;
        }
        var phone = Guid.NewGuid();
        var pc = Guid.NewGuid();
        var library = Guid.NewGuid();
        using var mock = new LookupStub(phone, pc, library, fixture);
        using var client = new HttpClient(mock) { BaseAddress = new("https://localhost/") };
        Task Check() => VerifyLookupAsync(client, library, "fixture-credential", phone, pc, () => mock.Offers);
        if (rejection is null)
            await Check();
        else
            Assert.Contains(rejection, (await Assert.ThrowsAnyAsync<XunitException>(Check)).Message, StringComparison.Ordinal);
    }

    /// <summary>Shares the full lookup assertions between the independent mock and production HTTPS route.</summary>
    /// <remarks>2026-11-26: Bind SCR51 device identity, configured destination and no mutation before approval.</remarks>
    internal static async Task VerifyLookupAsync(HttpClient client, Guid library, string credential, Guid phone, Guid pc, Func<int> countOffers)
    {
        var token = TestContext.Current.CancellationToken;
        await Reject("phone", MediaPeerType.Android, HttpStatusCode.Unauthorized, authenticated: false);
        var foreign = await Send("phone", MediaPeerType.Android, scope: Guid.NewGuid());
        using (foreign)
            Assert.True(foreign.StatusCode == HttpStatusCode.Forbidden, "The lookup must reject a different library.");
        await Reject("", MediaPeerType.Android, HttpStatusCode.BadRequest);
        await Reject("phone", MediaPeerType.PcMirror, HttpStatusCode.NotFound);
        await Reject("revoked", MediaPeerType.Android, HttpStatusCode.NotFound);
        await Reject("unrouted", MediaPeerType.Android, HttpStatusCode.NotFound);
        await Reject("foreign", MediaPeerType.Android, HttpStatusCode.NotFound);
        await Reject("ambiguous", MediaPeerType.Android, HttpStatusCode.Conflict);

        using var android = await Send(" phone ", MediaPeerType.Android);
        Assert.Equal(HttpStatusCode.OK, android.StatusCode);
        var androidCandidate = Assert.IsType<LookupReply>(await android.Content.ReadFromJsonAsync<LookupReply>(token));
        Assert.True(androidCandidate == new LookupReply(phone, "phone", "phone", MediaPeerType.Android, AndroidRoot, "musicolet", 0),
            "The lookup must return the configured Android destination, default profile and current directory revision.");
        var json = await android.Content.ReadAsStringAsync(token);
        Assert.DoesNotContain("receiverEndpoint", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("senderRoot", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("credential", json, StringComparison.OrdinalIgnoreCase);

        using var windows = await Send("studio", MediaPeerType.PcMirror);
        Assert.Equal(HttpStatusCode.OK, windows.StatusCode);
        Assert.Equal(new LookupReply(pc, "studio", "studio", MediaPeerType.PcMirror, WindowsRoot, null, 0),
            await windows.Content.ReadFromJsonAsync<LookupReply>(token));
        Assert.True(countOffers() == 0, "Lookup must not offer a share before the operator approves it.");

        Task<HttpResponseMessage> Send(string device, MediaPeerType kind, bool authenticated = true, Guid? scope = null) =>
            SendLookupAsync(client, scope ?? library, authenticated ? credential : null, device, kind, token);

        async Task Reject(string device, MediaPeerType kind, HttpStatusCode expected, bool authenticated = true)
        {
            using var response = await Send(device, kind, authenticated);
            Assert.Equal(expected, response.StatusCode);
        }
    }

    /// <summary>Uses the pinned wire shape without sharing the server's implementation types.</summary>
    private static async Task<HttpResponseMessage> SendLookupAsync(HttpClient client, Guid library, string? credential, string device,
        MediaPeerType kind, CancellationToken token)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, $"api/v1/libraries/{library:D}/media-sync/pair-candidate")
            { Content = JsonContent.Create(new { SyncthingDeviceId = device, Kind = kind }) };
        if (credential is not null)
            message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
        return await client.SendAsync(message, token).ConfigureAwait(false);
    }

    private sealed record LookupReply(Guid PeerId, string Name, string SyncthingDeviceId, MediaPeerType Kind, string DestinationRoot,
        string? ProfileId, long Revision);

    /// <summary>Responds from independently seeded fixture values and can violate one observable contract at a time.</summary>
    private sealed class LookupStub(Guid phone, Guid pc, Guid library, string fixture) : HttpMessageHandler
    {
        public int Offers { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Headers.Authorization is null)
                return new(HttpStatusCode.Unauthorized);
            if (fixture != "crossed library" && !request.RequestUri!.AbsolutePath.Contains(library.ToString("D"), StringComparison.Ordinal))
                return new(HttpStatusCode.Forbidden);
            using var doc = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var device = doc.RootElement.GetProperty("syncthingDeviceId").GetString()!.Trim();
            var kind = (MediaPeerType)doc.RootElement.GetProperty("kind").GetInt32();
            switch (device, kind)
            {
                case ("", _): return new(HttpStatusCode.BadRequest);
                case ("ambiguous", _): return new(HttpStatusCode.Conflict);
                case ("phone", MediaPeerType.Android):
                    if (fixture == "early offer")
                        Offers++;
                    return Reply(new(phone, "phone", "phone", kind, fixture == "wrong destination" ? WindowsRoot : AndroidRoot, "musicolet", 0));
                case ("studio", MediaPeerType.PcMirror): return Reply(new(pc, "studio", "studio", kind, WindowsRoot, null, 0));
                default: return new(HttpStatusCode.NotFound);
            }
        }

        private static HttpResponseMessage Reply(LookupReply value) => new(HttpStatusCode.OK) { Content = JsonContent.Create(value) };
    }
}
