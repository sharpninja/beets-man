using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using BeetsMan.Desktop.Adapters.Host;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Host.Adapters.Persistence;
using BeetsMan.Host.Api;
using BeetsMan.Host.Application;
using BeetsMan.Host.Bootstrap;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Host.Tests;
using BeetsMan.Native;
using LiteDB;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using JsonSerializer = System.Text.Json.JsonSerializer;
using static BeetsMan.Testing.RegisteredConfiguredMetadataRepointAssertions;

namespace BeetsMan.Host.IntegrationTests;

public sealed partial class RegisteredNativeReplicaBaselineIntegrationTests
{
    private const string RepointPrevious = "Album/track-1.flac";
    private const string RepointAccepted = "accepted/31.flac";
    private const string RepointTitle = "Configured Registered title";

    /// <summary>Binds authored configured paths to real HTTPS transport and three independently owned stock beets catalogs.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-effective-config and FR-LIBRARYREPLICA-001#ac-durable-reconciliation preserve original approval, local absence, independently mapped identities and exact replay.</remarks>
    [Theory]
    [Trait("Category", "NativeDesktop")]
    [InlineData(null, null)]
    [InlineData("host", RepointPrevious)]
    [InlineData("host", RepointAccepted)]
    [InlineData("recipient", RepointPrevious)]
    [InlineData("recipient", RepointAccepted)]
    public async Task RegisteredConfiguredMetadataRepointsWithoutUsingDestinationConfiguration(string? blockedAt, string? occupied)
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("beets-registered-configured-repoint-");
        try
        {
            var files = Prepare(directory.FullName);
            var source = new StockRepointOwner();
            var author = new StockRepointOwner();
            var receiver = new StockRepointOwner();
            var nativeHost = await SeedRepointHostAsync(directory.FullName, files.Database, files.Locations.MusicRoot, source, token);
            var authorFiles = RegisteredDesktopFiles.Create(directory.FullName, Desktop);
            var targetFiles = RegisteredDesktopFiles.Create(directory.FullName, OtherDesktop);
            using var host = LiteDbHostPlaylistStore.Open(files.Database, false, new Clock());
            var authorEnrollment = await ApproveRegisteredMetadataAsync(host, Desktop, Agreement, token);
            var targetEnrollment = await ApproveRegisteredMetadataAsync(host, OtherDesktop, Guid.NewGuid(), token);
            using var certificate = LoopbackHttpsFixture.CreateCertificate();
            var app = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
            app.Logging.ClearProviders();
            app.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0, settings => settings.UseHttps(certificate)));
            var capture = new HostNativeReplicaBaseline(Library, nativeHost, files.Stage, source, host);
            app.Services.AddSingleton<IHostAccessTokenVerifier>(new Verifier());
            app.Services.AddSingleton<IHostNativeReplicaEnrollment>(host);
            app.Services.AddSingleton(capture);
            app.Services.AddSingleton(new HostRegisteredNativeReplicaAudio(Library, nativeHost.MusicRoot, capture, host));
            app.Services.AddSingleton(new HostRegisteredNativeEdits(Library, nativeHost, source, host));
            await using var web = app.Build();
            web.MapNativeReplicaEnrollment();
            web.MapRegisteredNativeBaseline();
            web.MapRegisteredNativeEdits();
            await web.StartAsync(token);
            var endpoint = new Uri(web.Urls.Single());
            using var authorClient = new HttpClient(LoopbackHttpsFixture.CreateClientHandler(certificate));
            using var lostClient = new HttpClient(new LoseFirstRegisteredMetadataReply(LoopbackHttpsFixture.CreateClientHandler(certificate)));
            using var receivingClient = new HttpClient(LoopbackHttpsFixture.CreateClientHandler(certificate));
            var send = Connect(authorClient, Desktop);
            var lose = Connect(lostClient, Desktop);
            var receive = Connect(receivingClient, OtherDesktop);
            await InstallRegisteredMetadataBaselineAsync(authorFiles, author, authorClient, endpoint, authorEnrollment, token);
            await InstallRegisteredMetadataBaselineAsync(targetFiles, receiver, receivingClient, endpoint, targetEnrollment, token);

            using var target = LiteDbDesktopPlaylistStore.Open(targetFiles.Store, false);
            var recipientAuthority = DesktopAccepted(await target.ReadRegisteredNativeEditAuthorityAsync(Library, OtherDesktop, token))!;
            var recipientLocations = Locations(recipientAuthority);
            await WriteRepointConfigAsync(recipientLocations, "receiver/$track", token);
            var hostBefore = await source.ObserveAsync(nativeHost, token);
            var receivingBefore = await receiver.ObserveAsync(recipientLocations, token);
            Assert.NotEqual(hostBefore.Item.NativeKey, receivingBefore.Item.NativeKey);
            var hostConfigBefore = Sha(nativeHost.ConfigurationPath);
            var recipientConfigBefore = Sha(recipientLocations.ConfigurationPath);

            SubmitRegisteredNativeEdit submission;
            using (var desktop = LiteDbDesktopPlaylistStore.Open(authorFiles.Store, false))
            {
                var authority = DesktopAccepted(await desktop.ReadRegisteredNativeEditAuthorityAsync(Library, Desktop, token))!;
                await WriteRepointConfigAsync(Locations(authority), "source/$track", token);
                var reader = new LiteDbCatalogReader(desktop, Library, authority.Binding.MusicRoot, () => false);
                using var configuration = new NativeDesktopConfiguration(new(desktop.StoreId, Library, desktop.StoreId, authority.Binding.MusicRoot),
                    desktop, author, reader, Desktop);
                Assert.True(DesktopAccepted(await configuration.OpenAsync(token)).Active);
                var builder = new RequestDispatcher.Builder();
                configuration.Register(builder);
                var routes = builder.Build();
                var context = new RequestContext(Guid.NewGuid(), Desktop);
                var review = DesktopAccepted(await routes.SendAsync(new PreviewNativeConfiguredItemWrite(StableItem, RepointTitle, "accepted/$track"),
                    new(context, Guid.NewGuid()), token));
                Assert.True(DesktopAccepted(await routes.SendAsync(new ApproveNativeConfiguredItemWrite(review.ReviewId), new(context, Guid.NewGuid()), token)));
                _ = DesktopAccepted(await routes.SendAsync(new CommitNativeConfiguredItemWrite(StableItem, RepointTitle, review.ReviewId),
                    new(context, Guid.NewGuid()), token));
                var delivery = Assert.IsType<RegisteredNativeAuthorEdit>(DesktopAccepted(await desktop.ReadRegisteredNativeEditOutboundAsync(authority, token)));
                Assert.Equal((1L, StableItem), (delivery.Position, delivery.Approval.Intent.StableEntityId));
                Assert.Equal(StableAlbum, delivery.AcceptedAlbumContextId);
                Assert.Equal(RepointAccepted, delivery.Readback.Record!.RelativeAudioPath);
                submission = new(authority.Access, delivery);
                var changed = submission with { Edit = delivery with { Readback = delivery.Readback with
                    { Record = delivery.Readback.Record with { RelativeAudioPath = "changed/31.flac" } } } };
                Assert.IsType<Outcome<RegisteredNativeEditReceipt>.Invalid>(await send.SubmitAsync(changed, token));

                if (blockedAt == "host")
                {
                    var path = await OccupyAsync(nativeHost, occupied!, token);
                    var snapshot = await source.ObserveAsync(nativeHost, token);
                    var failed = Assert.IsType<Outcome<RegisteredNativeCatalogRefresh?>.DependencyFailure>(
                        await CatchUpRegisteredAsync(desktop, author, send, Desktop, token));
                    Assert.Equal(RegisteredNativePathTransfer.MediaUnavailable, failed.Code);
                    PreservesOwner(snapshot, await source.ObserveAsync(nativeHost, token));
                    Assert.Equal(43L, DesktopAccepted(await desktop.ReadReplicaAsync(Library, Desktop, token)).Cursor);
                    Assert.Equal(43L, DesktopAccepted(await send.ReadAsync(new(authority.Access, 43), token)).HeadPosition);
                    Assert.Equal([8, 5, 3], await File.ReadAllBytesAsync(path, token));
                    File.Delete(path);
                }

                // The Host commits the accepted catalog row, but this transport discards its first successful reply.
                Assert.IsType<Outcome<RegisteredNativeCatalogRefresh?>.DependencyFailure>(
                    await CatchUpRegisteredAsync(desktop, author, lose, Desktop, token));
                var pending = Assert.IsType<NativeEditDelivery>(DesktopAccepted(await ((INativeEditOutbox)desktop)
                    .ReadNativeEditDeliveryAsync(Library, Agreement, Desktop, Operator, 1, token)));
                Assert.Null(pending.AcknowledgedNativeRevision);
            }

            using var reopened = LiteDbDesktopPlaylistStore.Open(authorFiles.Store, false);
            var hostReceipt = DesktopAccepted(await send.SubmitAsync(submission, token));
            Assert.Equal(hostReceipt, DesktopAccepted(await send.SubmitAsync(submission, token)));
            Assert.Equal((1L, 44L), (hostReceipt.AuthorPosition, hostReceipt.HostPosition));
            Assert.Equal(44L, DesktopAccepted(await CatchUpRegisteredAsync(reopened, author, send, Desktop, token))!.State.Cursor);
            var acknowledged = Assert.IsType<NativeEditDelivery>(DesktopAccepted(await ((INativeEditOutbox)reopened)
                .ReadNativeEditDeliveryAsync(Library, Agreement, Desktop, Operator, 1, token)));
            Assert.Equal(hostReceipt.HostNativeRevision, acknowledged.AcknowledgedNativeRevision);

            var page = DesktopAccepted(await receive.ReadAsync(new(recipientAuthority.Access, 43), token));
            var publication = Assert.IsType<RegisteredNativeEditPublication>(page.Native);
            Assert.Null(publication.HostApproval.Intent.Configuration);
            Assert.Equal(submission.Edit.Approval.ApprovedIntentDigest, publication.HostApproval.Intent.RegisteredSourceApprovalDigest);
            Assert.Equal(StableItem, publication.HostApproval.Intent.StableEntityId);
            Assert.Equal(RepointAccepted, publication.HostReadback.Record!.RelativeAudioPath);
            if (blockedAt == "recipient")
            {
                var path = await OccupyAsync(recipientLocations, occupied!, token);
                var snapshot = await receiver.ObserveAsync(recipientLocations, token);
                var failed = Assert.IsType<Outcome<RegisteredNativeCatalogRefresh?>.DependencyFailure>(
                    await CatchUpRegisteredAsync(target, receiver, receive, OtherDesktop, token));
                Assert.Equal(RegisteredNativePathTransfer.MediaUnavailable, failed.Code);
                PreservesOwner(snapshot, await receiver.ObserveAsync(recipientLocations, token));
                Assert.Equal(43L, DesktopAccepted(await target.ReadReplicaAsync(Library, OtherDesktop, token)).Cursor);
                Assert.Equal([8, 5, 3], await File.ReadAllBytesAsync(path, token));
                File.Delete(path);
            }

            var accepted = DesktopAccepted(await CatchUpRegisteredAsync(target, receiver, receive, OtherDesktop, token))!;
            var replayed = DesktopAccepted(await CatchUpRegisteredAsync(target, receiver, receive, OtherDesktop, token))!;
            Assert.Equal(44L, replayed.State.Cursor);
            var hostAfter = await source.ObserveAsync(nativeHost, token);
            var recipientAfter = await receiver.ObserveAsync(recipientLocations, token);
            var original = new Proof(hostReceipt.OperationId, hostReceipt.OriginalApprovalDigest, ItemFrom(submission.Edit.Readback.Record!));
            var hostProof = new Proof(hostReceipt.OperationId, hostReceipt.OriginalApprovalDigest, ItemFrom(publication.HostReadback.Record!));
            var recipientProof = Assert.IsType<NativeApplyIntent>(receiver.AcceptedIntent);
            Assert.Equal(original.AuthorApproval, recipientProof.RegisteredSourceApprovalDigest);
            Assert.Null(recipientProof.Configuration);
            ReplicatesOnce(original, hostProof, new(recipientProof.Key.OperationId, recipientProof.RegisteredSourceApprovalDigest!, recipientAfter.Item),
                hostBefore, hostAfter, receivingBefore, recipientAfter, new(hostReceipt.AuthorPosition, hostReceipt.HostPosition, accepted.State.Cursor), new(1, 44, 44));
            Assert.Equal(hostConfigBefore, Sha(nativeHost.ConfigurationPath));
            Assert.Equal(recipientConfigBefore, Sha(recipientLocations.ConfigurationPath));
            var mapped = DesktopAccepted(await ((INativeLibraryBindingStore)target).ReadNativeEntityKeyAsync(Library,
                recipientAuthority.Binding.LocalCatalogId, NativeEntityKind.Item, StableItem, token))!;
            Assert.Equal(recipientAfter.Item.NativeKey, mapped.NativeKey);
            Assert.Equal(recipientAfter.Item.NativeIdentity, mapped.NativeIdentityDigest);

            HttpRegisteredNativeEditsHost Connect(HttpClient client, Guid instance) =>
                new(client, endpoint, Library, instance, new MetadataToken(instance));
        }
        finally { directory.Delete(recursive: true); }
    }

    private static async Task<NativeLibraryLocations> SeedRepointHostAsync(string directory, string desktopDatabase, string music, StockRepointOwner worker,
        CancellationToken token)
    {
        File.Delete(Path.Combine(music, "Album", "track-1.flac"));
        await File.WriteAllBytesAsync(Path.Combine(music, "other.flac"), [7, 4, 2], token);
        var stage = Directory.CreateDirectory(Path.Combine(directory, "source-catalog")).FullName;
        var key = new NativeReplicaOperationKey(Library, Guid.NewGuid(), Operator, Guid.NewGuid());
        var locations = new NativeLibraryLocations(Path.Combine(stage, "beets.yaml"), NativeReplicaProvisioning.CatalogPath(stage, key, Library), music);
        await WriteRepointConfigAsync(locations, "host/$track", token);
        var seedOnly = Guid.Parse("00000000-0000-0000-0000-000000000001");
        NativeReplicaBaselineEntry[] records =
        [
            new(StableAlbum, null, new(NativeEntityKind.Album, 21, "Arrival", "Cedar", "Arrival", "Cedar", null, null, "Rock",
                2026, 0, 0, 0, new string('A', 64), [])),
            new(StableItem, StableAlbum, new(NativeEntityKind.Item, 31, "Before", "Cedar", "Arrival", "Cedar", 21,
                RepointPrevious, "Rock", 2026, 31, 1, 90, new string('B', 64), [])),
            new(seedOnly, null, new(NativeEntityKind.Item, 30, "Temporary fixture row", "Cedar", "", "", null,
                "unused/fixture.flac", "Rock", 2026, 30, 1, 90, new string('C', 64), []))
        ];
        var intent = new NativeReplicaProvisioningIntent(1, key, Library, new string('D', 64), 43, stage, locations, records);
        _ = Assert.IsType<NativeReplicaBaselineReadback>((await worker.RequireAsync(new(NativeWorkerOperation.ProvisionReplicaBaseline, locations,
            Baseline: new(intent, NativeReplicaProvisioning.ComputeDigest(intent))), token)).Baseline);
        var original = await worker.InspectAsync(locations, token);
        var temporary = Assert.Single(original.Items, entry => entry.Title == "Temporary fixture row");
        var purge = new NativeApplyIntent(1, key with { OperationId = Guid.NewGuid() }, Library, NativeEntityKind.Item,
            seedOnly, temporary, null, null, 1);
        var removed = await worker.RequireAsync(new(NativeWorkerOperation.Apply, locations, new(purge, NativeApprovalDigest.Compute(purge))), token);
        Assert.True(removed.Mutation!.WasRemoved);
        var actual = await worker.InspectAsync(locations, token);
        var album = Assert.Single(actual.Albums);
        var item = Assert.Single(actual.Items);
        using var app = new LiteDatabase(desktopDatabase);
        var keys = app.GetCollection<BsonDocument>("native_entity_keys");
        Update(StableAlbum, album);
        Update(StableItem, item);
        worker.Reset();
        return locations;

        void Update(Guid stable, NativeEntityRecord record)
        {
            var row = Key(stable, record.Kind, record.NativeKey);
            row["NativeIdentityDigest"] = record.IdentityDigest;
            Assert.True(keys.Update(row));
        }
    }

    private static NativeLibraryLocations Locations(RegisteredNativeEditAuthority authority) =>
        new(authority.Binding.ConfigPath, authority.Binding.CatalogPath, authority.Binding.MusicRoot);

    private static Task WriteRepointConfigAsync(NativeLibraryLocations owner, string rule, CancellationToken token) =>
        File.WriteAllTextAsync(owner.ConfigurationPath, JsonSerializer.Serialize(new
        {
            directory = owner.MusicRoot, library = owner.CatalogPath, paths = new { @default = rule },
            plugins = Array.Empty<string>(), import = new { autotag = false }
        }), token);

    private static async Task<string> OccupyAsync(NativeLibraryLocations owner, string relative, CancellationToken token)
    {
        var path = Path.Combine(owner.MusicRoot, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, [8, 5, 3], token);
        return path;
    }

    private static Item ItemFrom(NativeEntityRecord record) =>
        new(StableItem, StableAlbum, record.NativeKey, record.IdentityDigest, record.Title, Assert.IsType<string>(record.RelativeAudioPath));

    private static string Sha(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));

    private sealed class StockRepointOwner : INativeLibraryWorker
    {
        private readonly NativeLibraryProcessClient client = new(StartWorker);
        private int writes;
        private int previews;
        internal NativeApplyIntent? AcceptedIntent { get; private set; }

        public async Task<NativeWorkerReply> ExecuteAsync(NativeWorkerRequest request, CancellationToken token)
        {
            var observed = await client.ExecuteAsync(request, token);
            if (request.Operation == NativeWorkerOperation.PreviewConfiguredItemWrite && observed.Status == NativeWorkerStatus.Success)
                previews++;
            if (request.Operation == NativeWorkerOperation.Apply && observed.Status == NativeWorkerStatus.Success)
            {
                AcceptedIntent = request.Approval!.Intent;
                writes++;
            }
            return observed;
        }

        internal void Reset() => (writes, previews, AcceptedIntent) = (0, 0, null);

        internal async Task<NativeWorkerReply> RequireAsync(NativeWorkerRequest request, CancellationToken token)
        {
            var reply = await ExecuteAsync(request, token);
            Assert.True(reply.Status == NativeWorkerStatus.Success, reply.Code);
            return reply;
        }

        internal async Task<NativeCatalogInspection> InspectAsync(NativeLibraryLocations locations, CancellationToken token) =>
            Assert.IsType<NativeCatalogInspection>((await RequireAsync(new(NativeWorkerOperation.Inspect, locations), token)).Inspection);

        internal async Task<Owner> ObserveAsync(NativeLibraryLocations locations, CancellationToken token)
        {
            var snapshot = await InspectAsync(locations, token);
            var item = Assert.Single(snapshot.Items);
            Assert.Equal(Assert.Single(snapshot.Albums).NativeKey, item.AlbumNativeKey);
            return new(ItemFrom(item), writes, previews,
                [.. Directory.EnumerateFiles(locations.MusicRoot, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
                    .Select(file => $"{Path.GetRelativePath(locations.MusicRoot, file)}:{Sha(file)}")]);
        }

        private static ProcessStartInfo StartWorker() => new(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
        {
            ArgumentList = { typeof(LibraryHostStartup).Assembly.Location, NativeLibraryProcessClient.WorkerArgument },
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
    }
}
