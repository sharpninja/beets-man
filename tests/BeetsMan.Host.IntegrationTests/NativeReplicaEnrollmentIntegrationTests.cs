using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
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

/// <summary>Exercises the approved complete-replica lifecycle through the registered Host's real repository and HTTPS boundary.</summary>
/// <remarks>2026-12-05: TEST-LIBRARYREPLICA-001#ac-mock-then-bind and FR-LIBRARYREPLICA-001#ac-mutual-enrollment cover exact consent, revocation and retained data.</remarks>
public sealed partial class NativeReplicaEnrollmentIntegrationTests
{
    private static readonly Guid Library = Guid.Parse("9c6a4c07-59ad-4380-9d86-f96e7941a1d3");
    private static readonly Guid Desktop = Guid.Parse("36cb8cbc-124f-44cf-9cd2-e925a9972c70");
    private static readonly Guid Operator = Guid.Parse("50eb902e-d5cc-4c81-9632-8bbf0459df26");
    private static readonly Guid OtherOperator = Guid.Parse("75fd681f-8a93-45c8-b917-a5df942101f9");
    private static readonly Guid Legacy = Guid.Parse("f405207c-d23e-43a9-be64-8a5e0fcc604e");
    private static readonly DateTimeOffset ReviewTime = new(2026, 12, 5, 12, 0, 0, TimeSpan.Zero);
    private static readonly AuthenticatedHostInstance DesktopCaller = new(Library, Desktop);
    private static readonly AuthenticatedHostInstance OperatorCaller = new(Library, Operator, true);
    private static readonly AuthenticatedHostInstance WrongOperator = new(Library, OtherOperator, true);

    /// <summary>Checks both approval orders, durable authorized access and revocation, and every denied review from the approved mock.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CompleteReplicaAgreementLifecycleBindsBothRolesAndRevokesDurably(bool desktopFirst)
    {
        var token = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("beets-host-native-enrollment-");
        try
        {
            var path = Path.Combine(root.FullName, "host.db");
            var clock = new EnrollmentClock(ReviewTime);
            Seed(path, clock);
            var before = FileFingerprints(root.FullName, seed: true);
            var full = Terms(Guid.NewGuid());
            var first = desktopFirst ? DesktopCaller : OperatorCaller;
            var second = desktopFirst ? OperatorCaller : DesktopCaller;
            NativeReplicaEnrollmentSnapshot approved;
            NativeReplicaEnrollmentDecision secondDecision;
            using (var store = LiteDbHostPlaylistStore.Open(path, false, clock))
            {
                IHostNativeReplicaEnrollment enrollment = store;
                await Denied(enrollment, Terms(Legacy), 1, token);
                Assert.IsType<HostOutcome<NativeReplicaEnrollmentSnapshot>.Rejected>(await enrollment.OfferAsync(
                    Library, Legacy, DesktopCaller, Offer(Terms(Legacy)), token));
                var proposed = Accepted(await enrollment.OfferAsync(Library, full.AgreementId, DesktopCaller, Offer(full), token));
                Assert.Equal((NativeReplicaEnrollmentState.Pending, false, false), (proposed.State, proposed.DesktopApproved, proposed.OperatorApproved));
                await Denied(enrollment, full, proposed.AgreementRevision, token);
                var oneDecision = Decision(proposed);
                var one = Accepted(await enrollment.DecideAsync(Library, full.AgreementId, first, oneDecision, token));
                Assert.Equal((desktopFirst, !desktopFirst), (one.DesktopApproved, one.OperatorApproved));
                await Denied(enrollment, full, one.AgreementRevision, token);
                Assert.Equal(one, Accepted(await enrollment.DecideAsync(Library, full.AgreementId, first, oneDecision, token)));
                Assert.IsType<HostOutcome<NativeReplicaEnrollmentSnapshot>.Rejected>(await enrollment.DecideAsync(
                    Library, full.AgreementId, first, Decision(one), token));
                secondDecision = Decision(one);
            }

            using (var pending = new LiteDatabase(path))
                Assert.Null(pending.GetCollection<BsonDocument>("native_replica_agreements").FindById(Key(full.AgreementId)));
            using (var store = LiteDbHostPlaylistStore.Open(path, false, clock))
            {
                IHostNativeReplicaEnrollment enrollment = store;
                approved = Accepted(await enrollment.DecideAsync(Library, full.AgreementId, second, secondDecision, token));
                Assert.Equal((full, NativeReplicaEnrollmentState.Active, true, true, 3L),
                    (approved.Terms, approved.State, approved.DesktopApproved, approved.OperatorApproved, approved.AgreementRevision));
            }

            using (var store = LiteDbHostPlaylistStore.Open(path, false, clock))
            {
                IHostNativeReplicaEnrollment reopened = store;
                Assert.Equal(approved, Accepted(await reopened.ReadAsync(Library, full.AgreementId, DesktopCaller, token)));
                Assert.Equal(approved, Accepted(await reopened.AuthorizeDesktopAsync(Access(full, 3), DesktopCaller, token)));
                Assert.IsType<HostOutcome<NativeReplicaEnrollmentSnapshot>.Forbidden>(
                    await reopened.AuthorizeDesktopAsync(Access(full, 3), OperatorCaller, token));
                await VerifyFixtureDenials(reopened, clock, token);
                var revoke = new NativeReplicaEnrollmentRevocation(Guid.NewGuid(), approved.AgreementRevision, approved.ScopeDigest);
                var revoked = Accepted(await reopened.RevokeAsync(Library, full.AgreementId, OperatorCaller, revoke, token));
                Assert.Equal(NativeReplicaEnrollmentState.Revoked, revoked.State);
                Assert.Equal(revoked, Accepted(await reopened.RevokeAsync(Library, full.AgreementId, OperatorCaller, revoke, token)));
                await Denied(reopened, full, approved.AgreementRevision, token);
                await Denied(reopened, full, revoked.AgreementRevision, token);
                Assert.IsType<HostOutcome<NativeReplicaEnrollmentSnapshot>.Rejected>(await reopened.DecideAsync(
                    Library, full.AgreementId, second, secondDecision, token));
            }

            Assert.Equal(before, FileFingerprints(root.FullName, seed: false));
            using var database = new LiteDatabase(path);
            var rows = database.GetCollection<BsonDocument>("native_replica_agreements");
            var owning = rows.FindById(Key(full.AgreementId));
            Assert.Equal((Desktop, 4L, "Revoked", approved.ScopeDigest),
                (owning["InstanceId"].AsGuid, owning["AgreementRevision"].AsInt64, owning["State"].AsString, owning["ScopeDigest"].AsString));
            Assert.Equal("Active", rows.FindById(Key(Legacy))["State"].AsString);
            Assert.Equal("Active", database.GetCollection<BsonDocument>("registered_instances").FindById(Desktop)["Status"].AsString);
            var decisions = database.GetCollection<BsonDocument>("operation_receipts").Find(Query.EQ("AgreementId", full.AgreementId)).ToArray();
            Assert.Equal(4, decisions.Length);
            Assert.All(decisions, row => Assert.Equal($"{row["OriginInstanceId"].AsGuid:N}/{row["OperationId"].AsGuid:N}", row["_id"].AsString));
        }
        finally { root.Delete(recursive: true); }
    }

    /// <summary>Requires HTTPS bearer identity and pins the offer's operator independently of desktop registration.</summary>
    [Fact]
    public async Task EndpointsRequireSelectedOperatorAndDesktopBearers()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("beets-host-native-enrollment-https-");
        try
        {
            var path = Path.Combine(root.FullName, "host.db");
            var clock = new EnrollmentClock(ReviewTime);
            Seed(path, clock);
            using var store = LiteDbHostPlaylistStore.Open(path, false, clock);
            using var certificate = LoopbackHttpsFixture.CreateCertificate();
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0, listener => listener.UseHttps(certificate)));
            builder.Services.AddSingleton<IHostNativeReplicaEnrollment>(store);
            builder.Services.AddSingleton<IHostAccessTokenVerifier>(new EnrollmentVerifier());
            await using var host = builder.Build();
            host.MapNativeReplicaEnrollment();
            await host.StartAsync(token);
            var address = new Uri(host.Urls.Single());
            using var desktop = Client(address, "desktop");
            using var unprivilegedOperator = Client(address, "unprivileged");
            using var authenticatedOperator = Client(address, "operator");
            using var unrelatedOperator = Client(address, "wrong-operator");
            var terms = Terms(Guid.NewGuid());
            var route = NativeReplicaEnrollmentRoutes.AgreementPath(Library, terms.AgreementId);
            var json = NativeReplicaEnrollmentJson.Default;
            using var missingBearer = new HttpClient(LoopbackHttpsFixture.CreateClientHandler(certificate)) { BaseAddress = address };
            using var unauthorized = await missingBearer.GetAsync(route, token);
            Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.StatusCode);
            using var created = await desktop.PostAsJsonAsync(route, Offer(terms), json.NativeReplicaEnrollmentOffer, token);
            Assert.Equal(HttpStatusCode.OK, created.StatusCode);
            var pending = Assert.IsType<NativeReplicaEnrollmentSnapshot>(
                await created.Content.ReadFromJsonAsync(json.NativeReplicaEnrollmentSnapshot, token));
            foreach (var denied in new[] { unprivilegedOperator, unrelatedOperator })
            {
                using var rejected = await denied.PostAsJsonAsync(route + "/decision", Decision(pending), json.NativeReplicaEnrollmentDecision, token);
                Assert.Equal(HttpStatusCode.Forbidden, rejected.StatusCode);
            }
            using var onHost = await authenticatedOperator.PostAsJsonAsync(route + "/decision", Decision(pending), json.NativeReplicaEnrollmentDecision, token);
            var half = Assert.IsType<NativeReplicaEnrollmentSnapshot>(await onHost.Content.ReadFromJsonAsync(json.NativeReplicaEnrollmentSnapshot, token));
            Assert.Equal(NativeReplicaEnrollmentState.Pending, half.State);
            using var onDesktop = await desktop.PostAsJsonAsync(route + "/decision", Decision(half), json.NativeReplicaEnrollmentDecision, token);
            var active = Assert.IsType<NativeReplicaEnrollmentSnapshot>(await onDesktop.Content.ReadFromJsonAsync(json.NativeReplicaEnrollmentSnapshot, token));
            Assert.Equal(NativeReplicaEnrollmentState.Active, active.State);
            using var visible = await desktop.GetAsync(route, token);
            Assert.Equal(active, await visible.Content.ReadFromJsonAsync(json.NativeReplicaEnrollmentSnapshot, token));
            Assert.True(visible.Headers.CacheControl?.NoStore);
            using var operatorCannotReadReplica = await authenticatedOperator.GetAsync(route.Replace(Library.ToString("D"),
                Guid.NewGuid().ToString("D"), StringComparison.Ordinal), token);
            Assert.Equal(HttpStatusCode.Forbidden, operatorCannotReadReplica.StatusCode);

            HttpClient Client(Uri hostAddress, string secret)
            {
                var client = new HttpClient(LoopbackHttpsFixture.CreateClientHandler(certificate)) { BaseAddress = hostAddress };
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);
                return client;
            }
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task VerifyFixtureDenials(IHostNativeReplicaEnrollment enrollment, EnrollmentClock clock, CancellationToken token)
    {
        var narrow = Terms(Guid.NewGuid()) with { AllAudio = false };
        var stale = Terms(Guid.NewGuid()) with { ScopeRevision = 3 };
        var mismatch = Terms(Guid.NewGuid()) with { SourceNativeCatalogId = Guid.NewGuid() };
        foreach (var denied in new[] { narrow, stale, mismatch })
        {
            Assert.IsType<HostOutcome<NativeReplicaEnrollmentSnapshot>.Rejected>(await enrollment.OfferAsync(
                Library, denied.AgreementId, DesktopCaller, Offer(denied), token));
            await Denied(enrollment, denied, 1, token);
        }

        var edited = Terms(Guid.NewGuid());
        var review = Accepted(await enrollment.OfferAsync(Library, edited.AgreementId, DesktopCaller, Offer(edited), token));
        Assert.IsType<HostOutcome<NativeReplicaEnrollmentSnapshot>.Rejected>(await enrollment.DecideAsync(Library, edited.AgreementId,
            OperatorCaller, Decision(review) with { ScopeDigest = NativeReplicaEnrollmentProtocol.ComputeScopeDigest(edited with
                { DesktopInstanceId = Guid.NewGuid() }) }, token));
        await Denied(enrollment, edited, review.AgreementRevision, token);

        var refused = Terms(Guid.NewGuid());
        review = Accepted(await enrollment.OfferAsync(Library, refused.AgreementId, OperatorCaller, Offer(refused), token));
        var refusal = Accepted(await enrollment.DecideAsync(Library, refused.AgreementId, DesktopCaller, Decision(review) with
            { Approve = false }, token));
        Assert.Equal(NativeReplicaEnrollmentState.Refused, refusal.State);
        Assert.IsType<HostOutcome<NativeReplicaEnrollmentSnapshot>.Rejected>(
            await enrollment.DecideAsync(Library, refused.AgreementId, OperatorCaller, Decision(refusal), token));
        await Denied(enrollment, refused, refusal.AgreementRevision, token);

        var expired = Terms(Guid.NewGuid());
        review = Accepted(await enrollment.OfferAsync(Library, expired.AgreementId, DesktopCaller, Offer(expired), token));
        clock.UtcNow = review.ExpiresAtUtc;
        Assert.Equal(NativeReplicaEnrollmentState.Expired,
            Accepted(await enrollment.ReadAsync(Library, expired.AgreementId, DesktopCaller, token)).State);
        Assert.IsType<HostOutcome<NativeReplicaEnrollmentSnapshot>.Rejected>(
            await enrollment.DecideAsync(Library, expired.AgreementId, OperatorCaller, Decision(review), token));
        await Denied(enrollment, expired, review.AgreementRevision, token);
        clock.UtcNow = ReviewTime;

        var replayed = Terms(Guid.NewGuid());
        var exactOffer = Offer(replayed);
        review = Accepted(await enrollment.OfferAsync(Library, replayed.AgreementId, OperatorCaller, exactOffer, token));
        var close = new NativeReplicaEnrollmentRevocation(Guid.NewGuid(), review.AgreementRevision, review.ScopeDigest);
        Accepted(await enrollment.RevokeAsync(Library, replayed.AgreementId, OperatorCaller, close, token));
        Assert.IsType<HostOutcome<NativeReplicaEnrollmentSnapshot>.Rejected>(
            await enrollment.OfferAsync(Library, replayed.AgreementId, OperatorCaller, exactOffer, token));
        await Denied(enrollment, replayed, review.AgreementRevision, token);
    }

    private static async Task Denied(IHostNativeReplicaEnrollment store, NativeReplicaEnrollmentTerms terms, long revision, CancellationToken token) =>
        Assert.IsType<HostOutcome<NativeReplicaEnrollmentSnapshot>.Forbidden>(
            await store.AuthorizeDesktopAsync(Access(terms, revision), DesktopCaller, token));

    private static void Seed(string path, TimeProvider clock)
    {
        using (LiteDbHostPlaylistStore.Open(path, true, clock)) { }
        using var database = new LiteDatabase(path);
        database.GetCollection<BsonDocument>("registered_instances").Insert(new BsonDocument
            { ["_id"] = Desktop, ["LibraryId"] = Library, ["Role"] = "Desktop", ["Status"] = "Active" });
        database.GetCollection<BsonDocument>("native_replica_agreements").Insert(new BsonDocument
        {
            ["_id"] = Key(Legacy), ["LibraryId"] = Library, ["AgreementId"] = Legacy, ["InstanceId"] = Desktop,
            ["ScopeDigest"] = NativeReplicaEnrollmentProtocol.ComputeScopeDigest(Terms(Legacy) with { AllAudio = false, ScopeRevision = 3 }),
            ["AgreementRevision"] = 1L, ["State"] = "Active"
        });
    }

    private static string[] FileFingerprints(string root, bool seed)
    {
        if (seed)
        {
            File.WriteAllText(Path.Combine(root, "private.flac"), "private original");
            File.WriteAllText(Path.Combine(root, "replica.flac"), "accepted replica original");
        }
        return [.. new[] { "private.flac", "replica.flac" }.Select(name =>
            Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(Path.Combine(root, name)))))];
    }

    private static BsonDocument Key(Guid agreement) => new() { ["LibraryId"] = Library, ["AgreementId"] = agreement };
    private static NativeReplicaEnrollmentTerms Terms(Guid agreement) => new(1, Library, agreement, Desktop, Operator, Library, 4, true, true);
    private static NativeReplicaEnrollmentOffer Offer(NativeReplicaEnrollmentTerms terms) => new(terms, ReviewTime.AddHours(1), Guid.NewGuid());
    private static NativeReplicaEnrollmentDecision Decision(NativeReplicaEnrollmentSnapshot snapshot) =>
        new(Guid.NewGuid(), snapshot.AgreementRevision, snapshot.ScopeDigest, true);
    private static NativeReplicaEnrollmentAccess Access(NativeReplicaEnrollmentTerms terms, long revision) =>
        new(Library, terms.AgreementId, revision, NativeReplicaEnrollmentProtocol.ComputeScopeDigest(terms));
    private static NativeReplicaEnrollmentSnapshot Accepted(HostOutcome<NativeReplicaEnrollmentSnapshot> outcome) =>
        Assert.IsType<HostOutcome<NativeReplicaEnrollmentSnapshot>.Success>(outcome).Value;

    private sealed class EnrollmentClock(DateTimeOffset start) : TimeProvider
    {
        internal DateTimeOffset UtcNow { get; set; } = start;
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    private sealed class EnrollmentVerifier : IHostAccessTokenVerifier
    {
        public ValueTask<AuthenticatedHostInstance?> VerifyAsync(string bearerToken, CancellationToken cancellationToken) =>
            ValueTask.FromResult<AuthenticatedHostInstance?>(bearerToken switch
            {
                "desktop" => DesktopCaller,
                "operator" => OperatorCaller,
                "unprivileged" => OperatorCaller with { CanManageRegistrations = false },
                "wrong-operator" => WrongOperator,
                _ => null
            });
    }
}
