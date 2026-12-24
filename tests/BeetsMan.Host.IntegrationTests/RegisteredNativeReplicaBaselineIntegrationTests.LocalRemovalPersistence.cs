using System.Net;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Persistence;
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
    /// <summary>Verifies restart, before-value protection, and exact ownership from the ordinary removal repository.</summary>
    /// <remarks>2026-12-05: TEST-LIBRARYREPLICA-001#ac-mock-then-bind keeps an accepted metadata tombstone private until separate local file proof is durable.</remarks>
    [Fact]
    public async Task OrdinaryNativeRemovalOnlyReleasesTheExactLocallyReviewedWholeOperation()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("beets-native-removal-persistence-");
        try
        {
            var files = Prepare(root.FullName);
            var inspection = await new ObservedCatalog(files.Locations).ExecuteAsync(new(NativeWorkerOperation.Inspect, files.Locations), token);
            var source = new RegisteredMetadataOwner(inspection.Inspection!);
            var author = new RegisteredMetadataOwner(nativeKeyStart: 200);
            var local = RegisteredDesktopFiles.Create(root.FullName, Desktop);
            using var host = LiteDbHostPlaylistStore.Open(files.Database, false, new Clock());
            var grant = await ApproveRegisteredMetadataAsync(host, Desktop, Agreement, token);
            using var certificate = LoopbackHttpsFixture.CreateCertificate();
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0, listener => listener.UseHttps(certificate)));
            var baselines = new HostNativeReplicaBaseline(Library, files.Locations, files.Stage, source, host);
            builder.Services.AddSingleton<IHostAccessTokenVerifier>(new Verifier());
            builder.Services.AddSingleton<IHostNativeReplicaEnrollment>(host);
            builder.Services.AddSingleton(baselines);
            builder.Services.AddSingleton(new HostRegisteredNativeReplicaAudio(Library, files.Locations.MusicRoot, baselines, host));
            await using var web = builder.Build();
            web.MapNativeReplicaEnrollment();
            web.MapRegisteredNativeBaseline();
            await web.StartAsync(token);
            using var client = new HttpClient(LoopbackHttpsFixture.CreateClientHandler(certificate));
            await InstallRegisteredMetadataBaselineAsync(local, author, client, new Uri(web.Urls.Single()), grant, token);

            var scope = new LibraryBatchScope(Library, Desktop);
            var operation = Guid.NewGuid();
            var another = Guid.NewGuid();
            NativeRemovalPreview approved;
            NativeEditOutboxEntry child;
            NativeLocalAudioFingerprint file;
            using (var desktop = LiteDbDesktopPlaylistStore.Open(local.Store, false))
            {
                var authority = DesktopAccepted(await desktop.ReadRegisteredNativeEditAuthorityAsync(Library, Desktop, token))!;
                var binding = authority.Binding;
                var map = DesktopAccepted(await ((INativeLibraryBindingStore)desktop).ReadNativeEntityKeyAsync(Library, binding.LocalCatalogId,
                    NativeEntityKind.Item, StableItem, token))!;
                var before = Assert.Single((await author.ExecuteAsync(new(NativeWorkerOperation.Inspect,
                    new(binding.ConfigPath, binding.CatalogPath, binding.MusicRoot)), token)).Inspection!.Items);
                file = new(before.RelativeAudioPath!, 7, new string('A', 64), "synthetic-file-proof");
                var plan = new RemovalPlan(Guid.NewGuid(), Library, authority.Position, RemovalMode.CatalogAndAudio, [StableItem], [file.RelativePath]);
                approved = new(plan, scope, Agreement, authority.Access.SnapshotId, binding.LocalCatalogId,
                    [new(StableItem, map.LastObservedRevision, before, file)]);
                Assert.True(approved.Matches(DesktopAccepted(await desktop.SavePreviewAsync(approved, token)), operation));
                Assert.IsType<Outcome<NativeRemovalWork>.Conflict>(await desktop.PrepareRemovalAsync(approved, operation, token));

                DesktopAccepted(await ((IWriteUnitOfWork<ILibraryBatchRepository>)desktop).ExecuteAsync(repository =>
                {
                    repository.RecordDirect(scope, operation);
                    repository.RecordDirect(scope, another);
                    return new Outcome<bool>.Success(true);
                }, token));
                var altered = approved with { Entries = [approved.Entries[0] with { Before = before with { Title = "Different reviewed title" } }] };
                Assert.IsType<Outcome<NativeRemovalWork>.Conflict>(await desktop.PrepareRemovalAsync(altered, operation, token));
                var prepared = DesktopAccepted(await desktop.PrepareRemovalAsync(approved, operation, token));
                child = Assert.Single(prepared.CatalogEffects);
                Assert.Null(child.Approval.Intent.FileEffect);
                Assert.False(prepared.MetadataCompleted);
                Assert.IsType<Outcome<NativeRemovalWork>.Conflict>(await desktop.PrepareRemovalAsync(approved, another, token));
                Assert.IsType<Outcome<NativeRemovalWork>.Conflict>(await desktop.RecordRemovalAudioAsync(scope, operation, StableItem, file, token));
                Assert.Null(DesktopAccepted(await ((INativeEditOutbox)desktop).ReadNativeEditDeliveryAsync(Library, Agreement, Desktop, authority.Host, 1, token)));

                var verified = new NativeMutationReadback(before.NativeKey, NativeEntityKind.Item, null, true,
                    child.Approval.Intent.Key, child.Approval.ApprovedIntentDigest);
                DesktopAccepted(await ((INativeEditOutbox)desktop).CompleteNativeEditAsync(child.Key,
                    new(child.Approval.Intent.Key, child.Approval.ApprovedIntentDigest, verified), token));
                Assert.Null(DesktopAccepted(await ((INativeEditOutbox)desktop).ReadNativeEditDeliveryAsync(Library, Agreement, Desktop, authority.Host, 1, token)));
                Assert.IsType<Outcome<NativeRemovalWork>.DependencyFailure>(await desktop.FinalizeRemovalAsync(scope, operation, token));
                DesktopAccepted(await desktop.RecordRemovalIssueAsync(scope, operation, "native-audio-delete-unavailable", true, token));
            }

            using (var desktop = LiteDbDesktopPlaylistStore.Open(local.Store, false))
            {
                var authority = DesktopAccepted(await desktop.ReadRegisteredNativeEditAuthorityAsync(Library, Desktop, token))!;
                Assert.Equal(scope, Assert.Single(DesktopAccepted(await desktop.ReadPendingRemovalScopesAsync(Library, Desktop, token))));
                Assert.Empty(DesktopAccepted(await desktop.ReadPendingRemovalScopesAsync(Guid.NewGuid(), Desktop, token)));
                Assert.Empty(DesktopAccepted(await desktop.ReadPendingRemovalScopesAsync(Library, Guid.NewGuid(), token)));
                var resumed = Assert.Single(DesktopAccepted(await desktop.ReadPendingRemovalsAsync(scope, token)));
                Assert.True(resumed.MetadataCompleted);
                Assert.False(resumed.Completed);
                Assert.True(resumed.Retryable);
                Assert.Equal("native-audio-delete-unavailable", resumed.PendingCode);
                Assert.Equal(child.Key, Assert.Single(resumed.CatalogEffects).Key);
                Assert.IsType<Outcome<NativeRemovalWork>.Conflict>(await desktop.RecordRemovalAudioAsync(scope, operation, StableItem,
                    file with { FileIdentity = "different-file-proof" }, token));
                var proved = DesktopAccepted(await desktop.RecordRemovalAudioAsync(scope, operation, StableItem, file, token));
                Assert.Equal(StableItem, Assert.Single(proved.VerifiedAudioTrackIds));
                Assert.Null(proved.PendingCode);
                Assert.True(DesktopAccepted(await desktop.FinalizeRemovalAsync(scope, operation, token)).Completed);
                var delivery = Assert.IsType<NativeEditDelivery>(DesktopAccepted(await ((INativeEditOutbox)desktop).ReadNativeEditDeliveryAsync(
                    Library, Agreement, Desktop, authority.Host, 1, token)));
                Assert.Equal(child.Key, delivery.Key);
                Assert.True(delivery.Readback.WasRemoved);
                Assert.Null(delivery.Approval.Intent.FileEffect);
                Assert.Empty(DesktopAccepted(await desktop.ReadPendingRemovalsAsync(scope, token)));
                Assert.Empty(DesktopAccepted(await desktop.ReadPendingRemovalScopesAsync(Library, Desktop, token)));
                Assert.True(DesktopAccepted(await desktop.FinalizeRemovalAsync(scope, operation, token)).Completed);
                Assert.Equal(1, DesktopAccepted(await ((INativeEditOutbox)desktop).ReadNativeEditDeliveryPositionAsync(Library, Agreement, Desktop, token)));
            }
            Assert.Equal(files.Originals, SourceFingerprints(files.Locations));
        }
        finally { root.Delete(recursive: true); }
    }
}
