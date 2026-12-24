using System.Collections.Immutable;
using System.Net;
using BeetsMan.Desktop.Adapters.Configuration;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Desktop.Bootstrap;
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
    /// <summary>Observes a disposable remote projection beside a writable stock beets owner through the desktop dispatcher.</summary>
    /// <remarks>2026-12-07: FR-LIBRARYREPLICA-001#ac-recovery-snapshot binds both owners to the reviewed recovery scenario.</remarks>
    [Fact]
    public async Task RecoveryProjectionDoesNotReplaceWritableNativeOwner()
    {
        var token = TestContext.Current.CancellationToken;
        var profile = Directory.CreateTempSubdirectory("beets-stock-recovery-owner-");
        try
        {
            var hostFiles = Prepare(profile.FullName);
            var stock = new StockRepointOwner();
            var source = await SeedCompleteRegisteredCatalogAsync(profile.FullName, hostFiles.Database, hostFiles.Locations.MusicRoot, stock, token);
            var sourcesBefore = Fingerprints(source);
            var unrelated = Directory.CreateDirectory(Path.Combine(profile.FullName, "unrelated")).FullName;
            var unrelatedAudio = Path.Combine(unrelated, "outside.flac");
            await File.WriteAllBytesAsync(unrelatedAudio, [3, 1, 4], token);
            var unrelatedBefore = Hash(unrelatedAudio);
            var local = RegisteredDesktopFiles.Create(profile.FullName, Desktop);
            using var host = LiteDbHostPlaylistStore.Open(hostFiles.Database, false, new Clock());
            var enrollment = await ApproveRegisteredMetadataAsync(host, Desktop, Agreement, token);
            var baseline = new HostNativeReplicaBaseline(Library, source, hostFiles.Stage, stock, host);
            using var certificate = LoopbackHttpsFixture.CreateCertificate();
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0, options => options.UseHttps(certificate)));
            builder.Services.AddSingleton<IHostAccessTokenVerifier>(new Verifier());
            builder.Services.AddSingleton<IHostNativeReplicaEnrollment>(host);
            builder.Services.AddSingleton<IHostDesktopActivity>(new RecoveryActivity());
            builder.Services.AddSingleton(baseline);
            builder.Services.AddSingleton(new HostRegisteredNativeReplicaAudio(Library, source.MusicRoot, baseline, host));
            await using var web = builder.Build();
            web.MapNativeReplicaEnrollment();
            web.MapRegisteredNativeBaseline();
            await web.StartAsync(token);
            using var client = new HttpClient(LoopbackHttpsFixture.CreateClientHandler(certificate));
            var endpoint = new Uri(web.Urls.Single());
            await InstallCompleteRegisteredCopyAsync(local, Desktop, enrollment, client, endpoint, token);
            RegisteredNativeEditAuthority original;
            using (var desktop = LiteDbDesktopPlaylistStore.Open(local.Store, false))
                original = Assert.IsType<RegisteredNativeEditAuthority>(
                    RecoveryValue(await desktop.ReadRegisteredNativeEditAuthorityAsync(Library, Desktop, token)));

            var privateRoot = Path.GetDirectoryName(local.Store)!;
            var recoveryRoot = Path.Combine(privateRoot, "native-replicas", "recovery");
            var settings = JsonBootstrapFile.ResolveDefaults(privateRoot, local.Music) with { DatabasePath = local.Store };
            var bootstrap = new JsonBootstrapFile(settings);
            var bootstrapRead = await bootstrap.ReadAsync(token);
            RecoveryValue(await bootstrap.WriteAsync(settings, bootstrapRead.Stamp, token));
            var (opened, receipt, projectionFile, readOnly) = await OpenSnapshotAndEditOwnerAsync();
            var appBefore = Hash(local.Store);
            var unchangedProjection = await DisposeSnapshotAsync(opened, receipt, projectionFile);
            var appAfter = Hash(local.Store);

            using (var desktop = LiteDbDesktopPlaylistStore.Open(local.Store, false))
            {
                var reopened = Assert.IsType<RegisteredNativeEditAuthority>(
                    RecoveryValue(await desktop.ReadRegisteredNativeEditAuthorityAsync(Library, Desktop, token)));
                Assert.Equal(original.Binding, reopened.Binding);
                var accepted = Assert.IsType<RegisteredNativeAuthorEdit>(RecoveryValue(await desktop.ReadRegisteredNativeEditOutboundAsync(reopened, token)));
                Assert.Equal((StableItem, "native-item"), (accepted.Approval.Intent.StableEntityId, accepted.Readback.Record?.Title));
            }

            var selected = await new StockRepointOwner().InspectAsync(Locations(original), token);
            Assert.Equal(new[] { "native-item", "Track two" }, selected.Items.OrderBy(row => row.RelativeAudioPath, StringComparer.Ordinal)
                .Select(row => row.Title));
            Assert.Equal(sourcesBefore, Fingerprints(source));
            Assert.Equal(unrelatedBefore, Hash(unrelatedAudio));
            Assert.Empty(Directory.EnumerateFiles(recoveryRoot, "*.snapshot.json", SearchOption.AllDirectories));
            Assert.Equal(new[] { "Track one", "Track two" }, opened.Tracks.Select(track => track.Title).Order(StringComparer.Ordinal));
            Assert.Equal("Track one", Assert.Single(opened.Tracks, track => track.TrackId == StableItem).Title);
            Assert.True(readOnly && unchangedProjection && !File.Exists(projectionFile));
            Assert.Equal(appBefore, appAfter);

            DesktopStartup CreateStartup() => new(settings, [], Library, Desktop, isOffline: () => true,
                host: new(endpoint, client, new MetadataToken(Desktop)), nativeWorker: new StockRepointOwner());

            async Task<(NativeRecoverySnapshot Snapshot, string Digest, string File, bool ReadOnly)> OpenSnapshotAndEditOwnerAsync()
            {
                await using var startup = CreateStartup();
                var active = RecoveryValue(await startup.StartAsync(token));
                Assert.Equal(original.Binding, RecoveryValue(active.NativeLibrary!).Binding);
                var routes = Assert.IsAssignableFrom<IRequestDispatcher>(active.Workspace);
                var request = new RequestContext(Guid.NewGuid(), Desktop);
                var projection = RecoveryValue(await routes.SendAsync(new OpenNativeRecoverySnapshot(enrollment, original.Access.SnapshotId), Command(), token));
                var file = Assert.Single(Directory.EnumerateFiles(recoveryRoot, "*.snapshot.json", SearchOption.AllDirectories));
                var digest = Hash(file);
                var selectedAudio = CopyAudioDigests(local.Music);
                var selectedCatalog = Hash(original.Binding.CatalogPath);
                Assert.True(projection.IsReadOnly);
                Assert.Equal(original.Access.SnapshotId, projection.Receipt.SourceScope.OperationId);
                var mode = RecoveryValue(await routes.QueryAsync(new GetLibraryBatchMode(), request, token));
                RecoveryValue(await routes.SendAsync(new SetLibraryBatchMode(true, mode.Revision), Command(), token));
                var tags = RecoveryValue(await routes.QueryAsync(new GetTrackTags(StableItem), request, token));
                var change = new EditTrackTags(StableItem, ImmutableDictionary<string, string?>.Empty.Add("title", "native-item"), tags.CatalogRevision);
                Assert.NotNull(RecoveryValue(await routes.SendAsync(change, Command(), token)).LocalBatch);
                var review = RecoveryValue(await routes.QueryAsync(new GetLibraryBatchReview(), request, token));
                Assert.Equal(selectedCatalog, Hash(original.Binding.CatalogPath));
                RecoveryValue(await routes.SendAsync(new CommitLibraryBatch(new(review.Version, review.ReviewId!.Value),
                    KeepModeEnabled: false), Command(), token));
                Assert.NotEqual(selectedCatalog, Hash(original.Binding.CatalogPath));
                Assert.Equal(selectedAudio, CopyAudioDigests(local.Music));
                var readOnly = OperatingSystem.IsWindows() ? File.GetAttributes(file).HasFlag(FileAttributes.ReadOnly) :
                    (File.GetUnixFileMode(file) & (UnixFileMode.UserWrite | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) == 0;
                return (projection, digest, file, readOnly);

                CommandContext Command() => new(request, Guid.NewGuid());
            }

            async Task<bool> DisposeSnapshotAsync(NativeRecoverySnapshot snapshot, string originalDigest, string file)
            {
                await using var startup = CreateStartup();
                var active = RecoveryValue(await startup.StartAsync(token));
                Assert.Equal(original.Binding, RecoveryValue(active.NativeLibrary!).Binding);
                var routes = Assert.IsAssignableFrom<IRequestDispatcher>(active.Workspace);
                var request = new RequestContext(Guid.NewGuid(), Desktop);
                var get = new GetNativeRecoverySnapshot(snapshot.Receipt.SnapshotId);
                var close = new CloseNativeRecoverySnapshot(snapshot.Receipt.SnapshotId);
                var reopened = Assert.IsType<NativeRecoverySnapshot>(RecoveryValue(await routes.QueryAsync(get, request, token)));
                var unchanged = Hash(file) == originalDigest && reopened.Receipt == snapshot.Receipt &&
                    reopened.Tracks.SequenceEqual(snapshot.Tracks) && reopened.IsReadOnly;
                var sibling = RecoveryValue(await routes.SendAsync(new OpenNativeRecoverySnapshot(enrollment, original.Access.SnapshotId),
                    new(request, Guid.NewGuid()), token));
                var siblingFile = Assert.Single(Directory.EnumerateFiles(recoveryRoot, "*.snapshot.json", SearchOption.AllDirectories),
                    candidate => !string.Equals(candidate, file, StringComparison.Ordinal));
                var siblingBefore = Hash(siblingFile);
                Assert.True(RecoveryValue(await routes.SendAsync(close, new(request, Guid.NewGuid()), token)));
                Assert.False(RecoveryValue(await routes.SendAsync(close, new(request, Guid.NewGuid()), token)));
                Assert.Null(RecoveryValue(await routes.QueryAsync(get, request, token)));
                Assert.False(File.Exists(file));
                var surviving = Assert.IsType<NativeRecoverySnapshot>(RecoveryValue(await routes.QueryAsync(
                    new GetNativeRecoverySnapshot(sibling.Receipt.SnapshotId), request, token)));
                Assert.Equal(sibling.Receipt, surviving.Receipt);
                Assert.Equal(siblingBefore, Hash(siblingFile));
                Assert.True(RecoveryValue(await routes.SendAsync(new CloseNativeRecoverySnapshot(sibling.Receipt.SnapshotId),
                    new(request, Guid.NewGuid()), token)));
                return unchanged;
            }
        }
        finally
        {
            if (OperatingSystem.IsWindows())
                foreach (var file in Directory.EnumerateFiles(profile.FullName, "*.snapshot.json", SearchOption.AllDirectories))
                    File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
            profile.Delete(recursive: true);
        }

        static string[] Fingerprints(NativeLibraryLocations locations) =>
            [Hash(locations.ConfigurationPath), Hash(locations.CatalogPath), .. CopyAudioDigests(locations.MusicRoot)];
    }
}

