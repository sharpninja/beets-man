using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using BeetsMan.Host.Adapters.Persistence;
using BeetsMan.Host.Api;
using BeetsMan.Host.Application;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Host.Tests;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BeetsMan.Host.IntegrationTests;

public sealed partial class RegisteredNativeReplicaBaselineIntegrationTests
{
    /// <summary>Binds complete audio membership, authenticated range replay, source change and revocation to real Hosted HTTPS and LiteDB.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume and TEST-LIBRARYREPLICA-001#ac-mock-then-bind keep audio readiness independent of the metadata checkpoint.</remarks>
    [Fact]
    public async Task RegisteredAudioUsesExactPinnedMembershipAndRanges()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("beets-native-registered-audio-");
        try
        {
            var files = Prepare(root.FullName);
            var sourceFile = Path.Combine(files.Locations.MusicRoot, "Album", "track-1.flac");
            var audioBytes = Enumerable.Range(0, NativeReplicaMedia.RangeBytes + 17).Select(index => (byte)(index % 253)).ToArray();
            await File.WriteAllBytesAsync(sourceFile, audioBytes, token);
            var original = SourceFingerprints(files.Locations);
            var worker = new ObservedCatalog(files.Locations);
            var terms = new NativeReplicaEnrollmentTerms(1, Library, Agreement, Desktop, Operator, Library, 4, true, true);
            var json = RegisteredNativeReplicaAudioJson.Default;
            RegisteredNativeReplicaAudioRequest admitted;
            NativeApprovedReplicaMedia retained;

            using (var host = LiteDbHostPlaylistStore.Open(files.Database, false, new Clock()))
            {
                IHostNativeReplicaEnrollment enrollment = host;
                var pending = Result(await enrollment.OfferAsync(Library, Agreement, Caller, new(terms, ReviewTime.AddHours(1), Guid.NewGuid()), token));
                var operatorCaller = new AuthenticatedHostInstance(Library, Operator, true);
                var one = Result(await enrollment.DecideAsync(Library, Agreement, operatorCaller, Approve(pending), token));
                var approved = Result(await enrollment.DecideAsync(Library, Agreement, Caller, Approve(one), token));
                var baseline = new HostNativeReplicaBaseline(Library, files.Locations, files.Stage, worker, host);
                var owner = new HostRegisteredNativeReplicaAudio(Library, files.Locations.MusicRoot, baseline, host);
                var audioRoute = RegisteredNativeReplicaAudioRoutes.ManifestPath(Library, Snapshot);
                var request = new RegisteredNativeReplicaAudioRequest(approved.AgreementRevision, approved.ScopeDigest,
                    new(new(Library, Agreement, Operator, Snapshot), Guid.NewGuid(), new('1', 64), new('2', 64)));

                using var certificate = LoopbackHttpsFixture.CreateCertificate();
                var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
                builder.Logging.ClearProviders();
                builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0, listener => listener.UseHttps(certificate)));
                builder.Services.AddSingleton<IHostAccessTokenVerifier>(new Verifier());
                builder.Services.AddSingleton(baseline);
                builder.Services.AddSingleton(owner);
                await using var web = builder.Build();
                web.MapRegisteredNativeBaseline();
                await web.StartAsync(token);
                using var client = new HttpClient(LoopbackHttpsFixture.CreateClientHandler(certificate)) { BaseAddress = new(web.Urls.Single()) };
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "desktop");
                using var unavailable = await client.PostAsJsonAsync(audioRoute, request, json.RegisteredNativeReplicaAudioRequest, token);
                Assert.Equal(HttpStatusCode.Conflict, unavailable.StatusCode);
                Assert.Equal(0, worker.Calls);

                var metadata = Result(await baseline.ReadAsync(Library, Snapshot, Caller, Read(approved, 0), token));
                admitted = request with { Scope = request.Scope with { SourceManifestDigest = metadata.ManifestDigest } };
                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "other");
                using var wrong = await client.PostAsJsonAsync(audioRoute, admitted, json.RegisteredNativeReplicaAudioRequest, token);
                Assert.Equal(HttpStatusCode.Forbidden, wrong.StatusCode);

                client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", "desktop");
                using var admittedResponse = await client.PostAsJsonAsync(audioRoute, admitted, json.RegisteredNativeReplicaAudioRequest, token);
                Assert.Equal(HttpStatusCode.OK, admittedResponse.StatusCode);
                retained = Assert.IsType<NativeApprovedReplicaMedia>(await admittedResponse.Content.ReadFromJsonAsync(json.NativeApprovedReplicaMedia, token));
                Assert.Equal(admitted.Scope, retained.Manifest.Scope);
                Assert.True(NativeReplicaMedia.IsApproved(retained));
                var file = Assert.Single(retained.Manifest.Files);
                Assert.Equal("Album/track-1.flac", file.RelativePath);
                Assert.Equal(audioBytes.Length, file.Length);
                Assert.Equal(Convert.ToHexString(SHA256.HashData(audioBytes)), file.Sha256);
                Assert.Equal(StableItem, Assert.Single(file.StableItemIds));
                var rangeRoute = RegisteredNativeReplicaAudioRoutes.RangePath(Library, Snapshot, file.FileId);
                var read = new RegisteredNativeReplicaAudioRangeRead(admitted, retained.ApprovedManifestDigest, 0);
                using var rangeResponse = await client.PostAsJsonAsync(rangeRoute, read, json.RegisteredNativeReplicaAudioRangeRead, token);
                Assert.Equal(HttpStatusCode.OK, rangeResponse.StatusCode);
                var range = Assert.IsType<NativeReplicaMediaRange>(await rangeResponse.Content.ReadFromJsonAsync(json.NativeReplicaMediaRange, token));
                Assert.Equal(audioBytes[..NativeReplicaMedia.RangeBytes], range.Bytes.ToArray());
                Assert.Equal(file.FileId, range.File.FileId);
                Assert.Equal(1, worker.Calls);
            }

            using (var host = LiteDbHostPlaylistStore.Open(files.Database, false, new Clock()))
            {
                worker.RejectFurtherCalls = true;
                var baseline = new HostNativeReplicaBaseline(Library, files.Locations, files.Stage, worker, host);
                var owner = new HostRegisteredNativeReplicaAudio(Library, files.Locations.MusicRoot, baseline, host);
                var replay = Result(await owner.ReadManifestAsync(Library, Snapshot, Caller, admitted, token));
                Assert.Equal(retained.ApprovedManifestDigest, replay.ApprovedManifestDigest);
                var file = Assert.Single(replay.Manifest.Files);
                var read = new RegisteredNativeReplicaAudioRangeRead(admitted, replay.ApprovedManifestDigest, NativeReplicaMedia.RangeBytes);
                Assert.Equal(audioBytes[NativeReplicaMedia.RangeBytes..],
                    Result(await owner.ReadRangeAsync(Library, Snapshot, file.FileId, Caller, read, token)).Bytes.ToArray());
                Assert.IsType<HostOutcome<NativeApprovedReplicaMedia>.Rejected>(await owner.ReadManifestAsync(Library, Snapshot,
                    Caller, admitted with { Scope = admitted.Scope with { LocalCatalogId = Guid.NewGuid() } }, token));
                Assert.IsType<HostOutcome<NativeReplicaMediaRange>.Rejected>(
                    await owner.ReadRangeAsync(Library, Snapshot, Guid.NewGuid(), Caller, read, token));

                var tampered = audioBytes.ToArray();
                tampered[^1] ^= 0xff;
                await File.WriteAllBytesAsync(sourceFile, tampered, token);
                Assert.IsType<HostOutcome<NativeReplicaMediaRange>.Unavailable>(
                    await owner.ReadRangeAsync(Library, Snapshot, file.FileId, Caller, read, token));
                await File.WriteAllBytesAsync(sourceFile, audioBytes, token);

                IHostNativeReplicaEnrollment enrollment = host;
                Result(await enrollment.RevokeAsync(Library, Agreement, Caller, new(Guid.NewGuid(), admitted.AgreementRevision, admitted.ScopeDigest), token));
                Assert.IsType<HostOutcome<NativeReplicaMediaRange>.Forbidden>(
                    await owner.ReadRangeAsync(Library, Snapshot, file.FileId, Caller, read, token));
                Assert.Equal(1, worker.Calls);
            }
            Assert.Equal(original, SourceFingerprints(files.Locations));
        }
        finally { root.Delete(recursive: true); }
    }
}
