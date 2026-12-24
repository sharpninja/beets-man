using System.Net;
using System.Net.Http.Json;
using BeetsMan.Desktop.Adapters.Host;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Adapters.Persistence;
using BeetsMan.Host.Api;
using BeetsMan.Host.Application;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Host.Tests;
using LiteDB;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BeetsMan.Host.IntegrationTests;

/// <summary>Exercises registered native replica consent with the actual Desktop CQRS, HTTPS client, Host and local storage.</summary>
/// <remarks>2026-12-05: TEST-LIBRARYREPLICA-001#ac-mock-then-bind and FR-LIBRARYREPLICA-001#ac-mutual-enrollment bind the approved registered-host lifecycle to both owners.</remarks>
public sealed class RegisteredNativeReplicaDesktopIntegrationTests
{
    private static readonly Guid Library = Guid.NewGuid();
    private static readonly Guid Local = Guid.NewGuid();
    private static readonly Guid Operator = Guid.NewGuid();
    private static readonly Guid LocalCatalog = Guid.NewGuid();
    private static readonly DateTimeOffset At = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
    private static readonly RequestContext Request = new(Guid.NewGuid(), Local);

    /// <summary>Verifies exact actor consent, and retains local audio and a durable fence for either Desktop or remote revocation.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DesktopBindsBothApprovalsAndRetainsOnlyItsRevocation(bool localRevocation)
    {
        var token = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("beets-registered-native-desktop-");
        try
        {
            var hostPath = Path.Combine(folder.FullName, "host.db");
            var desktopPath = Path.Combine(folder.FullName, "desktop.db");
            var replicaAudio = Path.Combine(folder.FullName, "replica.flac");
            var privateAudio = Path.Combine(folder.FullName, "private.flac");
            byte[] audio = [0x46, 0x4c, 0x41, 0x43, 0x30, 0x31];
            File.WriteAllBytes(replicaAudio, audio);
            File.WriteAllText(privateAudio, "private original");
            var clock = new EnrollmentClock();
            SeedRegistered(hostPath, clock);
            using (LiteDbDesktopPlaylistStore.Open(desktopPath, allowCreate: true)) { }
            using var certificate = LoopbackHttpsFixture.CreateCertificate();
            using var hostStore = LiteDbHostPlaylistStore.Open(hostPath, false, clock);
            IHostNativeReplicaEnrollment authority = hostStore;
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0, listener => listener.UseHttps(certificate)));
            builder.Services.AddSingleton<IHostAccessTokenVerifier>(new TokenVerifier());
            builder.Services.AddSingleton<IHostNativeReplicaEnrollment>(authority);
            await using var web = builder.Build();
            web.MapNativeReplicaEnrollment();
            await web.StartAsync(token);
            using var client = new HttpClient(LoopbackHttpsFixture.CreateClientHandler(certificate));
            var endpoint = new Uri(web.Urls.Single());

            var terms = Terms(Guid.NewGuid());
            var alternate = Terms(Guid.NewGuid());
            NativeReplicaEnrollmentSnapshot active;
            using (var store = LiteDbDesktopPlaylistStore.Open(desktopPath, false))
            {
                var dispatcher = Dispatcher(client, endpoint, store, "desktop");
                var misconfigured = Dispatcher(client, endpoint, store, "operator");
                var invited = Accepted(await dispatcher.SendAsync(new OfferRegisteredNativeReplicaEnrollment(terms, At.AddHours(1)), Attempt(), token));
                Assert.Equal(1, invited.AgreementRevision);
                Assert.Equal(NativeReplicaEnrollmentState.Pending, invited.State);
                Assert.IsType<Outcome<NativeReplicaEnrollmentSnapshot>.Invalid>(await misconfigured.SendAsync(
                    new DecideRegisteredNativeReplicaEnrollment(invited, true), Attempt(), token));
                Assert.Equal(invited, Accepted(await dispatcher.QueryAsync(new GetRegisteredNativeReplicaEnrollment(terms), Request, token)));

                var desktop = Accepted(await dispatcher.SendAsync(new DecideRegisteredNativeReplicaEnrollment(invited, true), Attempt(), token));
                Assert.True(desktop.DesktopApproved);
                Assert.False(desktop.OperatorApproved);
                Assert.IsType<HostOutcome<NativeReplicaEnrollmentSnapshot>.Forbidden>(await authority.AuthorizeDesktopAsync(
                    new(Library, terms.AgreementId, desktop.AgreementRevision, desktop.ScopeDigest), new(Library, Local), token));

                active = HostAccepted(await authority.DecideAsync(Library, terms.AgreementId, new(Library, Operator, true),
                    new(Guid.NewGuid(), desktop.AgreementRevision, desktop.ScopeDigest, true), token));
                Assert.Equal(active, Accepted(await dispatcher.QueryAsync(new GetRegisteredNativeReplicaEnrollment(terms), Request, token)));
                Assert.Equal(3, active.AgreementRevision);
            }

            SeedLocalGrants(desktopPath, localRevocation ? active : null, alternate);
            NativeReplicaEnrollmentSnapshot revoked;
            using (var store = LiteDbDesktopPlaylistStore.Open(desktopPath, false))
            {
                var dispatcher = Dispatcher(client, endpoint, store, "desktop");
                if (localRevocation)
                {
                    var request = new RevokeRegisteredNativeReplicaEnrollment(active);
                    var attempt = Attempt();
                    revoked = Accepted(await dispatcher.SendAsync(request, attempt, token));
                    Assert.Equal(revoked, Accepted(await dispatcher.SendAsync(request, attempt, token)));
                }
                else
                {
                    HostAccepted(await authority.RevokeAsync(Library, terms.AgreementId, new(Library, Operator, true),
                        new(Guid.NewGuid(), active.AgreementRevision, active.ScopeDigest), token));
                    revoked = Accepted(await dispatcher.QueryAsync(new GetRegisteredNativeReplicaEnrollment(terms), Request, token));
                }
                Assert.Equal(NativeReplicaEnrollmentState.Revoked, revoked.State);
            }

            using var persisted = new LiteDatabase(desktopPath);
            var localBindings = persisted.GetCollection<BsonDocument>("native_replica_bindings");
            var matching = localBindings.FindById(Key(terms));
            if (localRevocation)
            {
                Assert.Equal("Revoked", matching["State"].AsString);
                Assert.Equal(revoked.AgreementRevision, matching["ApprovalRevision"].AsInt64);
                Assert.Equal(LocalCatalog, matching["LocalCatalogId"].AsGuid);
            }
            else
                Assert.Null(matching);
            Assert.Equal("Active", localBindings.FindById(Key(alternate))["State"].AsString);
            var fence = Assert.Single(persisted.GetCollection<BsonDocument>("pending_operations").FindAll());
            Assert.Equal(terms.AgreementId, fence["AgreementId"].AsGuid);
            Assert.Equal(Local, fence["OriginInstanceId"].AsGuid);
            Assert.Equal("Revoked", fence["State"].AsString);
            Assert.Equal(audio, File.ReadAllBytes(replicaAudio));
            Assert.Equal("private original", File.ReadAllText(privateAudio));
            Assert.IsType<HostOutcome<NativeReplicaEnrollmentSnapshot>.Forbidden>(await authority.AuthorizeDesktopAsync(
                new(Library, terms.AgreementId, active.AgreementRevision, active.ScopeDigest), new(Library, Local), token));
        }
        finally { folder.Delete(recursive: true); }
    }

    /// <summary>Rejects a Host response that substitutes terms or claims activation after only one approval.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RejectsIncorrectAuthenticatedResponse(bool wrongActor)
    {
        var token = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("beets-native-desktop-reply-");
        try
        {
            var terms = Terms(Guid.NewGuid());
            var returned = wrongActor ? terms with { DesktopInstanceId = Guid.NewGuid() } : terms;
            var invalid = new NativeReplicaEnrollmentSnapshot(returned, NativeReplicaEnrollmentProtocol.ComputeScopeDigest(returned), 3,
                NativeReplicaEnrollmentState.Active, At.AddHours(1), true, wrongActor);
            using var handler = new ReplyHandler(invalid);
            using var client = new HttpClient(handler);
            using var store = LiteDbDesktopPlaylistStore.Open(Path.Combine(folder.FullName, "desktop.db"), true);
            var dispatcher = Dispatcher(client, new Uri("https://enrollment.test/private/"), store, "desktop");
            var result = Assert.IsType<Outcome<NativeReplicaEnrollmentSnapshot>.DependencyFailure>(await dispatcher.QueryAsync(
                new GetRegisteredNativeReplicaEnrollment(terms), Request, token));
            Assert.Equal("native-replica-enrollment-response-mismatch", result.Code);
            Assert.Equal(1, handler.Requests);
            var wrongLocal = Request with { OriginInstanceId = Guid.NewGuid() };
            Assert.IsType<Outcome<NativeReplicaEnrollmentSnapshot>.Invalid>(
                await dispatcher.QueryAsync(new GetRegisteredNativeReplicaEnrollment(terms), wrongLocal, token));
            Assert.Equal(1, handler.Requests);
        }
        finally { folder.Delete(recursive: true); }
    }

    private static RequestDispatcher Dispatcher(HttpClient client, Uri endpoint, LiteDbDesktopPlaylistStore store, string secret) =>
        new RegisteredNativeReplicaEnrollmentHandlers(Library, Local, new HttpRegisteredNativeReplicaEnrollmentHost(client, endpoint,
            Library, Local, new Token(secret)), store).Register(new RequestDispatcher.Builder()).Build();

    private static void SeedRegistered(string hostPath, TimeProvider clock)
    {
        using (LiteDbHostPlaylistStore.Open(hostPath, true, clock)) { }
        using var store = new LiteDatabase(hostPath);
        store.GetCollection<BsonDocument>("registered_instances").Insert(new BsonDocument
            { ["_id"] = Local, ["LibraryId"] = Library, ["Role"] = "Desktop", ["Status"] = "Active" });
    }

    private static void SeedLocalGrants(string path, NativeReplicaEnrollmentSnapshot? selected, NativeReplicaEnrollmentTerms alternate)
    {
        using var database = new LiteDatabase(path);
        var store = database.GetCollection<BsonDocument>("native_replica_bindings");
        if (selected is not null)
            store.Insert(Row(selected.Terms, "RegisteredHost", selected.ScopeDigest));
        store.Insert(Row(alternate, "Direct", NativeReplicaEnrollmentProtocol.ComputeScopeDigest(alternate)));

        static BsonDocument Row(NativeReplicaEnrollmentTerms terms, string transport, string digest) => new()
        {
            ["_id"] = Key(terms), ["LocalCatalogId"] = LocalCatalog, ["PeerInstanceId"] = Operator,
            ["Transport"] = transport, ["ApprovedScopeDigest"] = digest, ["ApprovalRevision"] = 3L, ["State"] = "Active"
        };
    }

    private static BsonDocument Key(NativeReplicaEnrollmentTerms terms) => new()
        { ["LibraryId"] = terms.LibraryId, ["AgreementId"] = terms.AgreementId };

    private static NativeReplicaEnrollmentTerms Terms(Guid agreement) =>
        new(1, Library, agreement, Local, Operator, Library, 4, WritableMetadata: true, AllAudio: true);

    private static CommandContext Attempt() => new(Request, Guid.NewGuid());

    private static NativeReplicaEnrollmentSnapshot Accepted(Outcome<NativeReplicaEnrollmentSnapshot> result) =>
        Assert.IsType<Outcome<NativeReplicaEnrollmentSnapshot>.Success>(result).Value;

    private static NativeReplicaEnrollmentSnapshot HostAccepted(HostOutcome<NativeReplicaEnrollmentSnapshot> result) =>
        Assert.IsType<HostOutcome<NativeReplicaEnrollmentSnapshot>.Success>(result).Value;

    private sealed class Token(string secret) : IRegisteredHostTokenProvider
    {
        public ValueTask<string?> GetTokenAsync(Guid libraryId, Guid instanceId, CancellationToken cancellationToken) =>
            ValueTask.FromResult<string?>(libraryId == Library && instanceId == Local ? secret : null);
    }

    private sealed class TokenVerifier : IHostAccessTokenVerifier
    {
        public ValueTask<AuthenticatedHostInstance?> VerifyAsync(string bearerToken, CancellationToken cancellationToken) =>
            ValueTask.FromResult<AuthenticatedHostInstance?>(bearerToken switch
            {
                "desktop" => new(Library, Local),
                "operator" => new(Library, Operator, true),
                _ => null
            });
    }

    private sealed class EnrollmentClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => At;
    }

    private sealed class ReplyHandler(NativeReplicaEnrollmentSnapshot reply) : HttpMessageHandler
    {
        public int Requests { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            Assert.Equal("desktop", request.Headers.Authorization?.Parameter);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = JsonContent.Create(reply, NativeReplicaEnrollmentJson.Default.NativeReplicaEnrollmentSnapshot)
            });
        }
    }
}
