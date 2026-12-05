using System.Net;
using System.Net.Http.Json;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using BeetsMan.Desktop.Adapters.Host;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Tests;
using BeetsMan.Host.Adapters.Persistence;
using BeetsMan.Host.Adapters.Syncthing;
using BeetsMan.Host.Api;
using BeetsMan.Host.Application;
using BeetsMan.Host.Bootstrap;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Host.Tests;
using LiteDB;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Xunit;
using static BeetsMan.Desktop.Tests.TrackRatingAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class MusicGridRatingBindingTests
{
    [Theory]
    [InlineData(false, "track-rating-host-unreachable")]
    [InlineData(true, "track-rating-host-timeout")]
    public async Task ConnectedRetryIsVisibleAndReplaysTheExactQueueRating(bool timeout, string failureCode)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new TrackRatingIntegrationTests.RatingCatalog();
        var second = Guid.NewGuid();
        var playlist = fixture.SeedRepeatedPlaylist(second, 3, 6);
        var scope = fixture.Scope;
        var path = Path.ChangeExtension(fixture.TrackPath, ".host.db");
        var root = Path.GetDirectoryName(path)!;
        var music = Directory.CreateDirectory(Path.Combine(root, "host-music")).FullName;
        SeedRatingHost(path, scope, second);
        using var certificate = LoopbackHttpsFixture.CreateCertificate();
        var credentials = new RatingHostCredentials(scope);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0, endpoint => endpoint.UseHttps(certificate)));
        await using var host = LibraryHostStartup.Build(builder,
            new(scope.LibraryId, path, music, Path.Combine(root, "stage"), Path.Combine(root, "work"), []),
            credentials, credentials, credentials);
        await host.StartAsync(token);
        using var faults = new FailedFirstWrite(LoopbackHttpsFixture.CreateClientHandler(certificate), timeout);
        using var client = new HttpClient(faults, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(10) };
        var writer = new HttpTrackRatingWriter(client, new Uri(host.Urls.Single()), scope.LibraryId, credentials);
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var window = new Window { Width = 1360, Height = 710 };
            using var driver = new RatingBinding(window, fixture, playlist, second, fullQueue: true, token, writer);
            await driver.OpenAsync();
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (remote, headers, _) =>
            {
                Task<TreeSnapshot> Snapshot() => remote.GetSnapshotAsync(new(), headers, DateTime.UtcNow.AddSeconds(12), token).ResponseAsync;
                static bool IsVisible(TreeNode node) => node.Properties.Any(property =>
                    property.Name == "IsEffectivelyVisible" && property.Value == bool.TrueString);
                driver.Click = async id =>
                {
                    var tree = await Snapshot();
                    var target = Assert.Single(tree.Nodes, node => node.AutomationId == id && IsVisible(node) &&
                        node.Properties.Any(property => property.Name == "IsEffectivelyEnabled" && property.Value == bool.TrueString));
                    var result = await remote.InvokeClickAsync(new InvokeClickRequest { NodeId = target.Id }, headers, DateTime.UtcNow.AddSeconds(12), token);
                    Assert.True(result.Succeeded, result.Message);
                };
                await driver.ShowQueueAsync();
                var audio = driver.ReadAudioBytes();
                var favorites = await Task.Run(driver.ReadFavorites, token);
                var unrelated = await Task.Run(driver.ReadUnrelatedTrack, token);
                await Task.Run(() => driver.Write("Pointer", 13, 4, InitialRevision), token);
                var failed = await Task.Run(driver.Read, token);
                Assert.Equal(failureCode, failed.Feedback);
                Assert.Equal(new[] { InitialRevision, 6L, InitialRevision }, failed.Rows.Select(row => row.Revision));
                var beforeRetry = driver.Attempts.ToArray();
                var first = Assert.Single(beforeRetry);
                var intended = new RatingRetryContractTests.RatingAttempt(Track, Occurrences[2], InitialRevision, 4, first.Operation);
                var wire = Assert.Single(faults.Attempts);
                Assert.Equal(intended.Operation, wire.OperationId);
                Assert.Equal(intended.ExpectedRevision, wire.ExpectedTrackRevision);
                Assert.Equal(intended.Rating, wire.Rating);
                Assert.Equal(scope.OriginInstanceId, wire.OriginInstanceId);
                Assert.Equal(new TrackRatingState(Track, 2, InitialRevision), Success(await writer.ReadRatingAsync(scope, Track, token)));
                var feedback = await Snapshot();
                var status = Assert.Single(feedback.Nodes, node => IsVisible(node) && node.AutomationId == "Queue.Rating.Status");
                var retry = Assert.Single(feedback.Nodes, node => IsVisible(node) && node.AutomationId == "Queue.Rating.Retry");
                var retryEnabled = retry.Properties.Any(property => property.Name == "IsEffectivelyEnabled" && property.Value == bool.TrueString);
                RemoteControlIntegrationTests.CaptureEvidence(window, $"slice-002-queue-{failureCode}.png");
                await driver.Click("Queue.Rating.Retry");
                await driver.CompleteRetryAsync();
                var recovered = await Task.Run(driver.Read, token);
                Assert.Null(recovered.Feedback);
                Assert.Equal(new[] { InitialRevision + 1, 6L, InitialRevision + 1 }, recovered.Rows.Select(row => row.Revision));
                var after = await Snapshot();
                Assert.Equal(new[] { wire, wire }, faults.Attempts);
                Assert.Equal(new TrackRatingState(Track, 4, InitialRevision + 1), Success(await writer.ReadRatingAsync(scope, Track, token)));
                Assert.Equal(unrelated, await Task.Run(driver.ReadUnrelatedTrack, token));
                RatingRetryContractTests.Verify(new(failureCode, status.Properties.FirstOrDefault(property => property.Name == "Text")?.Value,
                    retryEnabled, intended, beforeRetry, [.. driver.Attempts], [.. failed.Rows.Select(row => row.Value)],
                    [.. recovered.Rows.Select(row => row.Value)], !after.Nodes.Any(node =>
                        IsVisible(node) && node.AutomationId is "Queue.Rating.Status" or "Queue.Rating.Retry"),
                    (await Task.Run(driver.ReadFavorites, token)).SequenceEqual(favorites) && driver.FavoriteWrites.Count == 0,
                    driver.ReadAudioBytes().SequenceEqual(audio) && driver.AudioWriteLengths.Count == 0));
                RemoteControlIntegrationTests.CaptureEvidence(window, $"slice-002-queue-{failureCode}-recovered.png");
            }, token);
            return true;
        }, token);
    }

    private static void SeedRatingHost(string path, LibraryBatchScope scope, Guid second)
    {
        using (LiteDbHostPlaylistStore.Open(path, true)) { }
        using var db = new LiteDatabase(path);
        db.GetCollection<BsonDocument>("registered_instances").Insert(new BsonDocument
            { ["_id"] = scope.OriginInstanceId, ["LibraryId"] = scope.LibraryId, ["Role"] = "Desktop", ["Status"] = "Active" });
        var tracks = db.GetCollection<BsonDocument>("catalog_tracks");
        tracks.Insert(new BsonDocument { ["_id"] = Track, ["LibraryId"] = scope.LibraryId, ["Rating"] = 2,
            ["Title"] = "Harbor Lights", ["RelativePath"] = "Harbor Lights.flac", ["Revision"] = InitialRevision });
        tracks.Insert(new BsonDocument { ["_id"] = second, ["LibraryId"] = scope.LibraryId, ["Rating"] = 3,
            ["Title"] = "Night Crossing", ["RelativePath"] = "Night Crossing.flac", ["Revision"] = 6L });
        db.GetCollection<BsonDocument>("revision_heads").Insert(new BsonDocument
            { ["_id"] = scope.LibraryId, ["CurrentRevision"] = InitialRevision, ["MinRetainedRevision"] = InitialRevision });
    }

    private sealed class RatingHostCredentials(LibraryBatchScope scope) : IRegisteredHostTokenProvider, IHostAccessTokenVerifier,
        IRegisteredSyncthingTokenProvider, IHostSenderTokenProvider
    {
        public ValueTask<string?> GetTokenAsync(Guid libraryId, Guid instanceId, CancellationToken cancellationToken) =>
            ValueTask.FromResult(libraryId == scope.LibraryId && instanceId == scope.OriginInstanceId ? instanceId.ToString("N") : null);

        public ValueTask<AuthenticatedHostInstance?> VerifyAsync(string bearerToken, CancellationToken cancellationToken) =>
            ValueTask.FromResult(bearerToken == scope.OriginInstanceId.ToString("N")
                ? new AuthenticatedHostInstance(scope.LibraryId, scope.OriginInstanceId) : null);

        ValueTask<string?> IRegisteredSyncthingTokenProvider.GetTokenAsync(Guid libraryId, Guid deviceId, CancellationToken cancellationToken) =>
            ValueTask.FromResult<string?>(null);

        ValueTask<string?> IHostSenderTokenProvider.GetTokenAsync(Guid libraryId, string senderDeviceId, CancellationToken cancellationToken) =>
            ValueTask.FromResult<string?>(null);
    }

    private sealed class FailedFirstWrite(HttpMessageHandler handler, bool timeout) : DelegatingHandler(handler)
    {
        internal List<SetTrackRatingRequest> Attempts { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post)
            {
                var url = Assert.IsType<Uri>(request.RequestUri);
                Assert.EndsWith($"/tracks/{Track:D}/rating", url.AbsolutePath, StringComparison.OrdinalIgnoreCase);
                var body = await request.Content!.ReadFromJsonAsync<SetTrackRatingRequest>(cancellationToken).ConfigureAwait(false);
                Attempts.Add(Assert.IsType<SetTrackRatingRequest>(body));
                if (Attempts.Count == 1)
                {
                    if (timeout)
                        throw new OperationCanceledException("Injected registered rating host timeout.");
                    throw new HttpRequestException("Injected registered rating host connection failure.");
                }
            }
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
    }
}
