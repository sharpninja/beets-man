using System.Net;
using System.Security.Cryptography;
using BeetsMan.Desktop.Adapters.Host;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Adapters.Persistence;
using BeetsMan.Host.Api;
using BeetsMan.Host.Application;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Host.Tests;
using BeetsMan.Testing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace BeetsMan.Host.IntegrationTests;

public sealed partial class RegisteredNativeReplicaBaselineIntegrationTests
{
    /// <summary>Binds the pre-code recovery assertion to authenticated Host ranges and the actual private Desktop projection.</summary>
    /// <remarks>2026-12-05: TEST-LIBRARYREPLICA-001#ac-mock-then-bind verifies no capture on missing data, scoped offline access, and disposal.</remarks>
    [Fact]
    public async Task RegisteredNativeRecoveryProjectionIsReadOnlyAndDisposable()
    {
        var token = TestContext.Current.CancellationToken;
        var folder = Directory.CreateTempSubdirectory("beets-native-recovery-projection-");
        try
        {
            var hostFiles = Prepare(folder.FullName);
            var recovery = Path.Combine(folder.FullName, "recovery");
            var desktopDb = Path.Combine(folder.FullName, "desktop.db");
            using (LiteDbDesktopPlaylistStore.Open(desktopDb, true)) { }
            var cleanAppHash = Hash(desktopDb);
            using var host = LiteDbHostPlaylistStore.Open(hostFiles.Database, false, new Clock());
            IHostNativeReplicaEnrollment authority = host;
            var terms = new NativeReplicaEnrollmentTerms(1, Library, Agreement, Desktop, Operator, Library, 4, true, true);
            var pending = Result(await authority.OfferAsync(Library, Agreement, Caller, new(terms, ReviewTime.AddHours(1), Guid.NewGuid()), token));
            var accepted = Result(await authority.DecideAsync(Library, Agreement, new(Library, Operator, true), Approve(pending), token));
            var approved = Result(await authority.DecideAsync(Library, Agreement, Caller, Approve(accepted), token));
            var worker = new ObservedCatalog(hostFiles.Locations, "remote-readonly");
            var baseline = new HostNativeReplicaBaseline(Library, hostFiles.Locations, hostFiles.Stage, worker, host);
            var activity = new RecoveryActivity();
            using var certificate = LoopbackHttpsFixture.CreateCertificate();
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0, listener => listener.UseHttps(certificate)));
            builder.Services.AddSingleton<IHostAccessTokenVerifier>(new Verifier());
            builder.Services.AddSingleton<IHostDesktopActivity>(activity);
            builder.Services.AddSingleton(baseline);
            builder.Services.AddSingleton(new HostRegisteredNativeReplicaAudio(Library, hostFiles.Locations.MusicRoot, baseline, host));
            await using var web = builder.Build();
            web.MapRegisteredNativeBaseline();
            await web.StartAsync(token);
            using var client = new HttpClient(LoopbackHttpsFixture.CreateClientHandler(certificate));
            var endpoint = new Uri(web.Urls.Single());
            var source = new RegisteredNativeReplicaManifestReader(new(client, endpoint, Library, Desktop, new RecoveryToken("desktop")));
            var routes = RecoveryRoutes(recovery, source);
            var request = new RequestContext(Guid.NewGuid(), Desktop);
            var open = new OpenNativeRecoverySnapshot(approved, Snapshot);
            var identity = new CommandContext(request, Guid.NewGuid());
            var missing = Assert.IsType<Outcome<NativeRecoverySnapshot>.Conflict>(await routes.SendAsync(open, identity, token));
            Assert.Equal("native-replica-snapshot-unavailable", missing.Code);
            Assert.Equal(0, worker.Calls);
            Assert.Empty(Directory.EnumerateFiles(hostFiles.Stage, "*", SearchOption.AllDirectories));
            Assert.Empty(Directory.EnumerateFiles(recovery, "*", SearchOption.AllDirectories));

            var pin = Result(await baseline.ReadAsync(Library, Snapshot, Caller, Read(approved, 0), token));
            worker.RejectFurtherCalls = true;
            var hostHash = Hash(hostFiles.Database);
            var other = new RegisteredNativeReplicaManifestReader(new(client, endpoint, Library, Desktop, new RecoveryToken("other")));
            Assert.IsType<Outcome<NativeRecoverySnapshot>.Invalid>(await RecoveryRoutes(recovery, other).SendAsync(open, identity, token));
            var opened = RecoveryValue(await routes.SendAsync(open, identity, token));
            Assert.Equal((identity.OperationId, pin.Scope, terms.SourceNativeCatalogId, Desktop, approved.AgreementRevision, approved.ScopeDigest,
                pin.StartingCheckpoint, pin.ManifestDigest), (opened.Receipt.SnapshotId, opened.Receipt.SourceScope, opened.Receipt.SourceNativeCatalogId,
                opened.Receipt.RecipientInstanceId, opened.Receipt.AgreementRevision, opened.Receipt.ScopeDigest, opened.Receipt.StartingCheckpoint,
                opened.Receipt.ManifestDigest));
            Assert.Equal(cleanAppHash, Hash(desktopDb));
            Assert.Equal(hostHash, Hash(hostFiles.Database));
            Assert.Equal(0, activity.Calls);
            Assert.Equal(1, worker.Calls);
            Assert.Equal(StableItem, Assert.Single(opened.Tracks).TrackId);
            var file = Assert.Single(Directory.EnumerateFiles(recovery, "*", SearchOption.AllDirectories));
            var originalProjection = Hash(file);
            Assert.IsType<Outcome<NativeRecoverySnapshot>.Conflict>(await routes.SendAsync(open with { SourceSnapshotId = Guid.NewGuid() }, identity, token));
            Assert.Equal(opened.Receipt, RecoveryValue(await routes.SendAsync(open, identity, token)).Receipt);

            var nativeRoot = Directory.CreateDirectory(Path.Combine(folder.FullName, "local-native")).FullName;
            var localConfig = Path.Combine(nativeRoot, "beets.yaml");
            var localCatalog = Path.Combine(nativeRoot, "beets.db");
            File.WriteAllText(localConfig, "portable native fixture");
            File.WriteAllText(localCatalog, "local-before-edit");
            var enrolled = new NativeLibraryBinding(Guid.NewGuid(), Library, Guid.NewGuid(), localConfig, localCatalog, nativeRoot, Identity(1), null, 0);
            using (var desktop = LiteDbDesktopPlaylistStore.Open(desktopDb, false))
                RecoveryValue(await ((INativeLibraryBindingStore)desktop).SaveNativeLibraryBindingAsync(enrolled, 0, token));
            var localAppBeforeDisposal = Hash(desktopDb);
            File.WriteAllText(localCatalog, "native-item");

            var offline = RecoveryRoutes(recovery, source: null);
            var get = new GetNativeRecoverySnapshot(identity.OperationId);
            var close = new CloseNativeRecoverySnapshot(identity.OperationId);
            Assert.IsType<Outcome<NativeRecoverySnapshot?>.Invalid>(await offline.QueryAsync(get, new(Guid.NewGuid(), OtherDesktop), token));
            Assert.IsType<Outcome<bool>.Invalid>(await offline.SendAsync(close, new(new(Guid.NewGuid(), OtherDesktop), Guid.NewGuid()), token));
            var reread = Assert.IsType<NativeRecoverySnapshot>(RecoveryValue(await offline.QueryAsync(get, request, token)));
            var readOnly = OperatingSystem.IsWindows() ? File.GetAttributes(file).HasFlag(FileAttributes.ReadOnly) :
                (File.GetUnixFileMode(file) & (UnixFileMode.UserWrite | UnixFileMode.GroupWrite | UnixFileMode.OtherWrite)) == 0;
            var unchanged = Hash(file) == originalProjection && opened.Receipt == reread.Receipt && opened.Tracks.SequenceEqual(reread.Tracks);
            Assert.True(RecoveryValue(await offline.SendAsync(close, new(request, Guid.NewGuid()), token)));
            Assert.False(RecoveryValue(await offline.SendAsync(close, new(request, Guid.NewGuid()), token)));
            Assert.Null(RecoveryValue(await offline.QueryAsync(get, request, token)));
            NativeReplicaAssertions.RecoverySnapshotIsReadOnly(new(opened.Tracks.Select(track => track.Title).ToArray(),
                readOnly && opened.IsReadOnly && reread.IsReadOnly, unchanged, !File.Exists(file), localAppBeforeDisposal, Hash(desktopDb),
                [File.ReadAllText(localCatalog)]));
            Assert.Empty(Directory.EnumerateFiles(recovery, "*", SearchOption.AllDirectories));
            Assert.Equal(hostFiles.Originals, SourceFingerprints(hostFiles.Locations));
        }
        finally
        {
            if (OperatingSystem.IsWindows())
                foreach (var file in Directory.EnumerateFiles(folder.FullName, "*.snapshot.json", SearchOption.AllDirectories))
                    File.SetAttributes(file, File.GetAttributes(file) & ~FileAttributes.ReadOnly);
            folder.Delete(recursive: true);
        }
    }

    private static RequestDispatcher RecoveryRoutes(string recovery, RegisteredNativeReplicaManifestReader? source) =>
        new NativeRecoverySnapshotHandlers(Library, Desktop, new FileNativeRecoverySnapshots(Library, Desktop, recovery, source))
            .Register(new RequestDispatcher.Builder()).Build();

    private static T RecoveryValue<T>(Outcome<T> outcome) => Assert.IsType<Outcome<T>.Success>(outcome).Value;

    private static string Hash(string path)
    {
        using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        return Convert.ToHexString(SHA256.HashData(source));
    }

    private sealed class RecoveryToken(string token) : IRegisteredHostTokenProvider
    {
        public ValueTask<string?> GetTokenAsync(Guid libraryId, Guid instanceId, CancellationToken cancellationToken) =>
            ValueTask.FromResult<string?>(libraryId == Library && instanceId == Desktop ? token : null);
    }

    private sealed class RecoveryActivity : IHostDesktopActivity
    {
        public int Calls { get; private set; }

        public Task ObserveAsync(Guid libraryId, Guid instanceId, CancellationToken token)
        {
            Calls++;
            return Task.CompletedTask;
        }
    }
}
