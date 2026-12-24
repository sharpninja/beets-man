using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using BeetsMan.Desktop.Adapters.Host;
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

public sealed partial class NativeReplicaEnrollmentIntegrationTests
{
    private static readonly Guid DirectoryOtherDesktop = Guid.Parse("32e8d590-430d-4b28-aeca-26c402165d1c");

    /// <summary>Discovers each actor's useable approvals from a clean library, then exercises the original review decisions.</summary>
    [Fact]
    public async Task NativeDirectoryAndBothControlsBindTheAuthenticatedActor()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("beets-native-enrollment-directory-");
        try
        {
            var path = Path.Combine(root.FullName, "native-host.db");
            var clock = new EnrollmentClock(ReviewTime);
            Seed(path, clock);
            using (var seed = new LiteDatabase(path))
            {
                var roster = seed.GetCollection<BsonDocument>("registered_instances");
                foreach (var instance in new[] { Operator, OtherOperator, DirectoryOtherDesktop })
                    roster.Insert(new BsonDocument { ["_id"] = instance, ["LibraryId"] = Library,
                        ["Role"] = "Desktop", ["AccessRole"] = instance == DirectoryOtherDesktop ? "Listener" : "Operator", ["Status"] = "Active" });
            }

            using var store = LiteDbHostPlaylistStore.Open(path, false, clock);
            using var cert = LoopbackHttpsFixture.CreateCertificate();
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0, listener => listener.UseHttps(cert)));
            builder.Services.AddSingleton<IHostNativeReplicaEnrollment>(store);
            builder.Services.AddSingleton<IHostAccessTokenVerifier>(new EnrollmentVerifier());
            await using var host = builder.Build();
            host.MapNativeReplicaEnrollment();
            await host.StartAsync(token);
            var endpoint = new Uri(host.Urls.Single());
            using var transport = new HttpClient(LoopbackHttpsFixture.CreateClientHandler(cert));
            var desktopContext = new RequestContext(Guid.NewGuid(), Desktop);
            var operatorContext = new RequestContext(Guid.NewGuid(), Operator);
            var desktopRevocation = new ObservedDirectoryRevocations();
            var operatorRevocation = new ObservedDirectoryRevocations();
            var recipientRoutes = DirectoryRoutes(transport, endpoint, Desktop, "desktop", desktopRevocation);
            var operatorRoutes = DirectoryRoutes(transport, endpoint, Operator, "operator", operatorRevocation);
            var request = new ListRegisteredNativeReplicaEnrollments();
            var initial = DirectoryAccepted(await operatorRoutes.QueryAsync(request, operatorContext, token));
            Assert.Equal((Library, Operator, NativeReplicaEnrollmentRole.Operator, (long?)1),
                (initial.LibraryId, initial.ActorInstanceId, initial.Role, initial.NextScopeRevision));
            Assert.Empty(initial.Agreements);

            var primaryTerms = Terms(Guid.NewGuid()) with { ScopeRevision = initial.NextScopeRevision!.Value };
            var ownSeparate = primaryTerms with { AgreementId = Guid.NewGuid(), DesktopInstanceId = DirectoryOtherDesktop, OperatorInstanceId = OtherOperator };
            _ = Accepted(await ((IHostNativeReplicaEnrollment)store).OfferAsync(Library, ownSeparate.AgreementId, WrongOperator, Offer(ownSeparate), token));
            var offered = DirectoryAccepted(await operatorRoutes.SendAsync(new OfferRegisteredNativeReplicaEnrollment(primaryTerms, ReviewTime.AddHours(1)),
                new(operatorContext, Guid.NewGuid()), token));
            var operatorApproved = DirectoryAccepted(await operatorRoutes.SendAsync(new DecideRegisteredNativeReplicaEnrollment(offered, true),
                new(operatorContext, Guid.NewGuid()), token));
            Assert.Equal((false, true, NativeReplicaEnrollmentState.Pending),
                (operatorApproved.DesktopApproved, operatorApproved.OperatorApproved, operatorApproved.State));
            Assert.IsType<HostOutcome<NativeReplicaEnrollmentSnapshot>.Forbidden>(
                await ((IHostNativeReplicaEnrollment)store).AuthorizeDesktopAsync(Access(primaryTerms, 2), DesktopCaller, token));

            var scopedRecipient = DirectoryAccepted(await recipientRoutes.QueryAsync(request, desktopContext, token));
            Assert.Equal((Desktop, NativeReplicaEnrollmentRole.Desktop, (long?)2), (scopedRecipient.ActorInstanceId, scopedRecipient.Role, scopedRecipient.NextScopeRevision));
            Assert.Equal(operatorApproved, Assert.Single(scopedRecipient.Agreements));
            var scopedOperator = DirectoryAccepted(await operatorRoutes.QueryAsync(request, operatorContext, token));
            Assert.Equal(operatorApproved, Assert.Single(scopedOperator.Agreements));

            var otherContext = new RequestContext(Guid.NewGuid(), OtherOperator);
            var unrelated = DirectoryRoutes(transport, endpoint, OtherOperator, "wrong-operator", new());
            Assert.Equal(ownSeparate, Assert.Single(DirectoryAccepted(await unrelated.QueryAsync(request, otherContext, token)).Agreements).Terms);
            await AssertDirectoryHttpAccessAsync(transport, endpoint, token);

            var active = DirectoryAccepted(await recipientRoutes.SendAsync(new DecideRegisteredNativeReplicaEnrollment(operatorApproved, true),
                new(desktopContext, Guid.NewGuid()), token));
            Assert.Equal((true, true, NativeReplicaEnrollmentState.Active),
                (active.DesktopApproved, active.OperatorApproved, active.State));
            Assert.Equal(active, Accepted(await ((IHostNativeReplicaEnrollment)store).AuthorizeDesktopAsync(Access(primaryTerms, 3), DesktopCaller, token)));
            Assert.IsType<HostOutcome<NativeReplicaEnrollmentSnapshot>.Forbidden>(
                await ((IHostNativeReplicaEnrollment)store).AuthorizeDesktopAsync(Access(primaryTerms, 3), OperatorCaller, token));

            var revoked = DirectoryAccepted(await operatorRoutes.SendAsync(new RevokeRegisteredNativeReplicaEnrollment(active),
                new(operatorContext, Guid.NewGuid()), token));
            Assert.Equal(NativeReplicaEnrollmentState.Revoked, revoked.State);
            Assert.Equal(revoked, Assert.Single(DirectoryAccepted(await operatorRoutes.QueryAsync(request, operatorContext, token)).Agreements));
            Assert.Empty(operatorRevocation.Reviews);
            Assert.Equal(revoked, Assert.Single(DirectoryAccepted(await recipientRoutes.QueryAsync(request, desktopContext, token)).Agreements));
            Assert.Equal(revoked, Assert.Single(desktopRevocation.Reviews));
            Assert.IsType<HostOutcome<NativeReplicaEnrollmentSnapshot>.Forbidden>(
                await ((IHostNativeReplicaEnrollment)store).AuthorizeDesktopAsync(Access(primaryTerms, 3), DesktopCaller, token));
        }
        finally { root.Delete(recursive: true); }
    }

    [Theory]
    [InlineData("actor")]
    [InlineData("other library")]
    [InlineData("other desktop")]
    [InlineData("duplicates")]
    [InlineData("early approval")]
    [InlineData("wrong next scope")]
    public async Task NativeDirectoryRejectsMismatchedReviewsFromTheHttpAdapter(string alteration)
    {
        var token = TestContext.Current.CancellationToken;
        var terms = Terms(Guid.NewGuid());
        var entry = new NativeReplicaEnrollmentSnapshot(terms, NativeReplicaEnrollmentProtocol.ComputeScopeDigest(terms), 2,
            NativeReplicaEnrollmentState.Pending, ReviewTime.AddHours(1), false, true);
        var reply = new NativeReplicaEnrollmentDirectory(Library, Desktop, NativeReplicaEnrollmentRole.Desktop, [entry], terms.ScopeRevision + 1);
        reply = alteration switch
        {
            "actor" => reply with { ActorInstanceId = DirectoryOtherDesktop },
            "other library" => reply with { LibraryId = Guid.NewGuid() },
            "other desktop" => reply with { Agreements = [entry with { Terms = terms with { DesktopInstanceId = DirectoryOtherDesktop } }] },
            "duplicates" => reply with { Agreements = [entry, entry] },
            "early approval" => reply with { Agreements = [entry with { State = NativeReplicaEnrollmentState.Active }] },
            "wrong next scope" => reply with { NextScopeRevision = long.MaxValue },
            _ => throw new ArgumentException("Unknown directory alteration.", nameof(alteration))
        };
        using var transport = new HttpClient(new DirectoryReplyHandler(reply));
        var route = DirectoryRoutes(transport, new("https://native-enrollment.test/"), Desktop, "desktop", new());
        var rejected = await route.QueryAsync(new ListRegisteredNativeReplicaEnrollments(), new(Guid.NewGuid(), Desktop), token);
        Assert.Equal("native-replica-enrollment-directory-response-mismatch",
            Assert.IsType<Outcome<NativeReplicaEnrollmentDirectory>.DependencyFailure>(rejected).Code);
    }

    private static async Task AssertDirectoryHttpAccessAsync(HttpClient client, Uri endpoint, CancellationToken token)
    {
        using var denied = new HttpRequestMessage(HttpMethod.Get, new Uri(endpoint, NativeReplicaEnrollmentRoutes.DirectoryPath(Library)));
        denied.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "unprivileged");
        using var forbidden = await client.SendAsync(denied, token);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.True(forbidden.Headers.CacheControl?.NoStore);
        using var different = new HttpRequestMessage(HttpMethod.Get, new Uri(endpoint, NativeReplicaEnrollmentRoutes.DirectoryPath(Guid.NewGuid())));
        different.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "operator");
        using var wrongLibrary = await client.SendAsync(different, token);
        Assert.Equal(HttpStatusCode.Forbidden, wrongLibrary.StatusCode);
    }

    private static RequestDispatcher DirectoryRoutes(HttpClient client, Uri endpoint, Guid instance, string secret, ObservedDirectoryRevocations revocations) =>
        new RegisteredNativeReplicaEnrollmentHandlers(Library, instance, new HttpRegisteredNativeReplicaEnrollmentHost(client, endpoint, Library,
            instance, new DirectoryCredential(instance, secret)), revocations).Register(new RequestDispatcher.Builder()).Build();

    private static T DirectoryAccepted<T>(Outcome<T> result) => Assert.IsType<Outcome<T>.Success>(result).Value;

    private sealed class DirectoryCredential(Guid actor, string secret) : IRegisteredHostTokenProvider
    {
        public ValueTask<string?> GetTokenAsync(Guid library, Guid instance, CancellationToken token) =>
            ValueTask.FromResult<string?>(library == Library && instance == actor ? secret : null);
    }

    private sealed class ObservedDirectoryRevocations : IRegisteredNativeReplicaRevocationStore
    {
        internal List<NativeReplicaEnrollmentSnapshot> Reviews { get; } = [];

        public Task<Outcome<bool>> RecordRegisteredNativeReplicaRevocationAsync(NativeReplicaEnrollmentSnapshot revoked, CancellationToken token)
        {
            Reviews.Add(revoked);
            return Task.FromResult<Outcome<bool>>(new Outcome<bool>.Success(true));
        }
    }

    private sealed class DirectoryReplyHandler(NativeReplicaEnrollmentDirectory reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                RequestMessage = request,
                Content = JsonContent.Create(reply, NativeReplicaEnrollmentJson.Default.NativeReplicaEnrollmentDirectory)
            });
    }
}
