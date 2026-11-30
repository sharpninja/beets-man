using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using BeetsMan.Host.Contracts.V1;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Host.IntegrationTests;

/// <summary>Verifies that a reviewed native ID cannot be silently replaced before pairing.</summary>
/// <remarks>2026-11-26: Preserve exact SCR51 approval and replay for FR-FILESYNC-001#ac-mirror, ac-layouts and ac-safety.</remarks>
public sealed class MediaPairingIdentityTests
{
    /// <summary>Exercises the current identity, stale identity, reusable operation and unchanged replay.</summary>
    [Theory]
    [InlineData("correct", null)]
    [InlineData("accept stale", "registration changed after review")]
    [InlineData("offer before reject", "must leave the share untouched")]
    [InlineData("repeat offer", "must replay without another offer")]
    [InlineData("production", null)]
    public async Task PairingApprovalRetainsReviewedNativeIdentity(string fixture, string? rejection)
    {
        if (fixture == "production")
        {
            using var host = new PlaylistHttpsIntegrationTests();
            await host.VerifyPairingLookupAgainstHttpsAsync(verifyIdentity: true);
            return;
        }
        using var stub = new ApprovalStub(fixture);
        using var client = new HttpClient(stub) { BaseAddress = new("https://localhost/") };
        Task Check() => VerifyAsync(client, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "fixture-credential", () => stub.Offers);
        if (rejection is null)
            await Check();
        else
            Assert.Contains(rejection, (await Assert.ThrowsAnyAsync<XunitException>(Check)).Message, StringComparison.Ordinal);
    }

    /// <summary>Runs the same stale-approval and exact-replay assertions against the mock and real HTTPS endpoint.</summary>
    /// <remarks>2026-11-26: Ensure a rejected identity does not consume the operation ID for FR-FILESYNC-001#ac-safety.</remarks>
    internal static async Task VerifyAsync(HttpClient client, Guid library, Guid origin, Guid phone, string credential, Func<int> offers)
    {
        var operation = Guid.NewGuid();
        var stale = await Approve("phone-before-registration-change");
        Assert.True(stale.Status == HttpStatusCode.Conflict, "Reject when the peer registration changed after review.");
        using (var problem = JsonDocument.Parse(stale.Body))
            Assert.Equal("pairing-native-identity-changed", problem.RootElement.GetProperty("code").GetString());
        Assert.True(offers() == 0, "The rejected identity must leave the share untouched.");

        var approved = await Approve("phone");
        Assert.Equal(HttpStatusCode.OK, approved.Status);
        Assert.Equal(1, offers());
        var replay = await Approve("phone");
        Assert.Equal(approved, replay);
        Assert.True(offers() == 1, "The same approval must replay without another offer.");

        async Task<(HttpStatusCode Status, string Body)> Approve(string native)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"api/v1/libraries/{library:D}/media-sync/pair")
            {
                Content = JsonContent.Create(new
                {
                    OriginInstanceId = origin, OperationId = operation, PeerId = phone, Kind = MediaPeerType.Android,
                    DestinationRoot = MediaPairingLookupTests.AndroidRoot, ProfileId = "musicolet", ExpectedRevision = 0L,
                    ExpectedSyncthingDeviceId = native
                })
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential);
            var token = TestContext.Current.CancellationToken;
            using var response = await client.SendAsync(request, token);
            return (response.StatusCode, await response.Content.ReadAsStringAsync(token));
        }
    }

    /// <summary>Models a single already provisioned native device and the original response to an exact approval.</summary>
    private sealed class ApprovalStub(string fixture) : HttpMessageHandler
    {
        public int Offers { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var reviewed = body.RootElement.GetProperty("expectedSyncthingDeviceId").GetString();
            if (reviewed != "phone" && fixture != "accept stale")
            {
                if (fixture == "offer before reject")
                    Offers++;
                return new(HttpStatusCode.Conflict) { Content = JsonContent.Create(new { Code = "pairing-native-identity-changed" }) };
            }
            if (Offers == 0 || fixture == "repeat offer")
                Offers++;
            return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { Accepted = true }) };
        }
    }
}
