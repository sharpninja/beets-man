using System.Collections.Immutable;
using System.Net;
using BeetsMan.Desktop.Adapters.Host;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Host.Adapters.Beets;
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
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using JsonSerializer = System.Text.Json.JsonSerializer;
using static BeetsMan.Testing.RegisteredHostNativeRecoveryAssertions;

namespace BeetsMan.Host.IntegrationTests;

public sealed partial class RegisteredNativeReplicaBaselineIntegrationTests
{
    private const string RecoveredHostTitle = "Recovered by the Host";

    /// <summary>Restarts the actual Registered Host over a stock native catalog without a Desktop resend.</summary>
    /// <remarks>2026-12-05: TEST-LIBRARYREPLICA-001#ac-mock-then-bind reads the durable preparation and exact independently verified effect.</remarks>
    [Theory]
    [Trait("Category", "NativeDesktop")]
    [InlineData("pending")]
    [InlineData("already applied")]
    [InlineData("missing claim")]
    [InlineData("revoked")]
    [InlineData("legacy")]
    [InlineData("malformed")]
    [InlineData("future version")]
    public async Task RegisteredHostRestartsPreparedNativeEditWithoutSenderResend(string state)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        var token = deadline.Token;
        var folder = Directory.CreateTempSubdirectory("beets-host-prepared-recovery-");
        try
        {
            var sourceFiles = Prepare(folder.FullName);
            var stock = new StockRepointOwner();
            var original = await SeedRepointHostAsync(folder.FullName, sourceFiles.Database, sourceFiles.Locations.MusicRoot, stock, token);
            var configDigest = Sha(original.ConfigurationPath);
            var sourceMedia = (await stock.ObserveAsync(original, token)).MediaHashes;
            var remoteDesktop = RegisteredDesktopFiles.Create(folder.FullName, Desktop);
            var applyBeforeRestart = state == "already applied";
            var interrupt = new ObservedPreparedHostWorker(stock, pauseFirstApply: true, applyBeforePause: applyBeforeRestart);
            var operation = Guid.NewGuid();
            var initial = await PrepareHostRecoveryAsync(sourceFiles.Database, sourceFiles.Stage, original, remoteDesktop, interrupt, operation, token);
            var submitted = initial.Source;
            var key = new NativeReplicaOperationKey(Library, Agreement, Desktop, operation);
            Assert.Equal(NativeApplyState.Prepared, initial.Journal.State);
            var hostDigest = initial.Journal.Approval.ApprovedIntentDigest;
            var fingerprint = RegisteredNativeEditJson.Fingerprint(submitted);

            var beforeRestart = await AlterPreparedAuthorityAsync(sourceFiles.Database, key, initial.Terms, state, fingerprint, token);
            var replayStock = new StockRepointOwner();
            var replayWorker = new ObservedPreparedHostWorker(replayStock);
            var expectedScope = new Scope(Library, Agreement, Desktop, operation, submitted.Access.LocalCatalogId, submitted.Access.SnapshotId, submitted.Edit.Position);
            var shouldPublish = state is "pending" or "already applied";
            RegisteredNativeEditPublication? publication = null;
            Scope? publishedScope = null;
            using (var reopened = LiteDbHostPlaylistStore.Open(sourceFiles.Database, false, new Clock()))
            {
                var edits = new HostRegisteredNativeEdits(Library, original, replayWorker, reopened);
                if (shouldPublish)
                {
                    using var service = new RegisteredNativeEditRecoveryService(edits, NullLogger<RegisteredNativeEditRecoveryService>.Instance);
                    await service.StartAsync(token);
                    try
                    {
                        while (Result(await reopened.ReadNativeApplyAsync(key, token)) is not { State: NativeApplyState.Applied })
                            await Task.Delay(TimeSpan.FromMilliseconds(30), token);
                    }
                    finally { await service.StopAsync(CancellationToken.None); }
                    var page = Result(await edits.ReadAsync(Library, Caller, new(submitted.Access, 43), token));
                    publication = Assert.IsType<RegisteredNativeEditPublication>(page.Native);
                    var receipt = publication.Receipt;
                    publishedScope = new(receipt.LibraryId, receipt.AgreementId, receipt.OriginInstanceId, receipt.OperationId,
                        publication.Author.Approval.Intent.LocalCatalogId, page.SnapshotId, receipt.AuthorPosition);
                    Assert.Equal((expectedScope.Author, expectedScope.Operation, expectedScope.Position, 44L),
                        (publication.Receipt.OriginInstanceId, publication.Receipt.OperationId, publication.Receipt.AuthorPosition, publication.Receipt.HostPosition));
                    Assert.Equal(submitted.Edit.Approval.ApprovedIntentDigest, publication.Receipt.OriginalApprovalDigest);
                    Assert.Equal(hostDigest, publication.HostApproval.ApprovedIntentDigest);
                    Assert.Equal(0, Result(await edits.RecoverPreparedAsync(token)).Completed);
                }
                else
                {
                    Assert.Equal(0, Result(await edits.RecoverPreparedAsync(token)).Completed);
                    Assert.Equal(NativeApplyState.Prepared, Result(await reopened.ReadNativeApplyAsync(key, token))!.State);
                }
            }

            var afterRestart = ReadRegisteredRecoveryStorage(sourceFiles.Database, key);
            var actual = new Observation(0, beforeRestart.CanonicalOwner, beforeRestart.SourceFingerprint,
                [.. replayWorker.Calls], replayWorker.NativeEffects, afterRestart.FeedHead, afterRestart.Receipts,
                publishedScope, afterRestart.Claims > beforeRestart.Claims, 0);
            if (shouldPublish)
                ReplaysPreparedWithoutNewSource(actual, new(expectedScope, fingerprint, hostDigest, 43, applyBeforeRestart));
            else
                ProtectsHeldPreparation(actual, 43, decodeForbidden: false);
            Assert.Equal(shouldPublish ? RecoveredHostTitle : "Before", Assert.Single((await replayStock.InspectAsync(original, token)).Items).Title);
            Assert.Equal(configDigest, Sha(original.ConfigurationPath));
            Assert.Equal(sourceMedia, (await replayStock.ObserveAsync(original, token)).MediaHashes);
        }
        finally { folder.Delete(recursive: true); }
    }

    private static async Task<(SubmitRegisteredNativeEdit Source, NativeApplyRecord Journal, NativeReplicaEnrollmentSnapshot Terms)>
        PrepareHostRecoveryAsync(string database, string stage, NativeLibraryLocations locations, RegisteredDesktopFiles files,
            ObservedPreparedHostWorker worker, Guid operation, CancellationToken token, string approvedTitle = RecoveredHostTitle)
    {
        using var host = LiteDbHostPlaylistStore.Open(database, false, new Clock());
        var consent = await ApproveRegisteredMetadataAsync(host, Desktop, Agreement, token);
        using var certificate = LoopbackHttpsFixture.CreateCertificate();
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(server => server.Listen(IPAddress.Loopback, 0, listener => listener.UseHttps(certificate)));
        builder.Services.AddSingleton<IHostAccessTokenVerifier>(new Verifier());
        builder.Services.AddSingleton<IHostNativeReplicaEnrollment>(host);
        var capture = new HostNativeReplicaBaseline(Library, locations, stage, worker, host);
        builder.Services.AddSingleton(capture);
        builder.Services.AddSingleton(new HostRegisteredNativeReplicaAudio(Library, locations.MusicRoot, capture, host));
        builder.Services.AddSingleton(new HostRegisteredNativeEdits(Library, locations, worker, host));
        await using var web = builder.Build();
        web.MapNativeReplicaEnrollment();
        web.MapRegisteredNativeBaseline();
        web.MapRegisteredNativeEdits();
        await web.StartAsync(token);
        var endpoint = new Uri(web.Urls.Single());
        using var client = new HttpClient(LoopbackHttpsFixture.CreateClientHandler(certificate));
        var desktopWorker = new StockRepointOwner();
        await InstallRegisteredMetadataBaselineAsync(files, desktopWorker, client, endpoint, consent, token);

        using var desktop = LiteDbDesktopPlaylistStore.Open(files.Store, false);
        var authority = DesktopAccepted(await desktop.ReadRegisteredNativeEditAuthorityAsync(Library, Desktop, token))!;
        var current = Assert.Single((await desktopWorker.InspectAsync(Locations(authority), token)).Items);
        var map = Assert.IsType<NativeEntityKey>(DesktopAccepted(await ((INativeLibraryBindingStore)desktop).ReadNativeEntityKeyAsync(
            Library, authority.Binding.LocalCatalogId, NativeEntityKind.Item, StableItem, token)));
        Assert.Equal((map.NativeKey, map.NativeIdentityDigest), (current.NativeKey, current.IdentityDigest));
        var key = new NativeReplicaOperationKey(Library, Agreement, Desktop, operation);
        var scope = new LibraryBatchScope(Library, Desktop);
        var reader = new LiteDbCatalogReader(desktop, Library, files.Music, () => true, batchScope: scope);
        using var activation = new NativeDesktopConfiguration(new(desktop.StoreId, Library, desktop.StoreId, files.Music),
            desktop, desktopWorker, reader, Desktop);
        Assert.Equal(authority.Binding, DesktopAccepted(await activation.OpenAsync(token)).Binding);
        var legacy = new MetadataLegacyDenied();
        var batches = new LibraryBatchHandlers(scope, desktop, legacy, nativePublisher: new NativeLocalBatchPublisher(desktop, desktopWorker, legacy));
        var commands = new RequestDispatcher.Builder();
        batches.Register(commands);
        new RegisteredNativeTrackCommands(desktop, reader, desktopWorker, scope, batches).RegisterLocalOnly(commands);
        var routes = commands.Build();
        var request = new RequestContext(Guid.NewGuid(), Desktop);
        DesktopAccepted(await routes.SendAsync(new SetLibraryBatchMode(true, 0), new(request, Guid.NewGuid()), token));
        var tags = DesktopAccepted(await routes.QueryAsync(new GetTrackTags(StableItem), request, token));
        var proposal = new EditTrackTags(StableItem, ImmutableDictionary<string, string?>.Empty.Add("title", approvedTitle), tags.CatalogRevision);
        Assert.NotNull(DesktopAccepted(await routes.SendAsync(proposal, new(request, operation), token)).LocalBatch);
        var approved = DesktopAccepted(await routes.QueryAsync(new GetLibraryBatchReview(), request, token));
        var committed = await routes.SendAsync(new CommitLibraryBatch(new(approved.Version, approved.ReviewId!.Value)), new(request, Guid.NewGuid()), token);
        Assert.True(committed is Outcome<LibraryBatchCommitReceipt>.Success, committed.ToString());
        var original = new SubmitRegisteredNativeEdit(authority.Access,
            Assert.IsType<RegisteredNativeAuthorEdit>(DesktopAccepted(await desktop.ReadRegisteredNativeEditOutboundAsync(authority, token))));
        var transport = new HttpRegisteredNativeEditsHost(client, endpoint, Library, Desktop, new MetadataToken(Desktop));
        Assert.IsType<Outcome<RegisteredNativeEditReceipt>.DependencyFailure>(await transport.SubmitAsync(original, token));
        Assert.Equal(43L, DesktopAccepted(await transport.ReadAsync(new(original.Access, 43), token)).HeadPosition);
        return (original, Assert.IsType<NativeApplyRecord>(Result(await host.ReadNativeApplyAsync(key, token))), consent);
    }

    private static async Task<RecoveredHostStorage> AlterPreparedAuthorityAsync(string path, NativeReplicaOperationKey key,
        NativeReplicaEnrollmentSnapshot consent, string state, string sourceFingerprint, CancellationToken token)
    {
        if (state == "revoked")
        {
            using var journal = LiteDbHostPlaylistStore.Open(path, false, new Clock());
            Result(await ((IHostNativeReplicaEnrollment)journal).RevokeAsync(Library, Agreement, Caller,
                new(Guid.NewGuid(), consent.AgreementRevision, consent.ScopeDigest), token));
        }
        using (var store = new LiteDatabase(path))
        {
            var journals = store.GetCollection<BsonDocument>("native_apply_journal");
            var row = Assert.Single(journals.FindAll(), value => value["OperationId"].IsGuid && value["OperationId"].AsGuid == key.OperationId);
            var proof = row["RegisteredNativeEditProof"].AsDocument;
            Assert.Equal(sourceFingerprint, proof["SourceFingerprint"].AsString);
            var envelope = proof["SourceEnvelope"].AsDocument;
            Assert.Equal(new[] { "Version", "CanonicalSource" }, envelope.Keys);
            Assert.True(envelope["Version"].IsInt32);
            Assert.Equal(1, envelope["Version"].AsInt32);
            Assert.True(envelope["CanonicalSource"].IsBinary);
            Assert.NotEmpty(envelope["CanonicalSource"].AsBinary);
            switch (state)
            {
                case "legacy": proof.Remove("SourceEnvelope"); Assert.True(journals.Update(row)); break;
                case "malformed": envelope["CanonicalSource"] = new byte[] { (byte)'{' }; Assert.True(journals.Update(row)); break;
                case "future version": envelope["Version"] = 2; Assert.True(journals.Update(row)); break;
                case "missing claim":
                    var receipts = store.GetCollection<BsonDocument>("operation_receipts");
                    var claim = Assert.Single(receipts.FindAll(), IsRegisteredRecoveryBaselineClaim);
                    Assert.True(receipts.Delete(claim["_id"]));
                    break;
            }
        }
        return ReadRegisteredRecoveryStorage(path, key);
    }

    private static RecoveredHostStorage ReadRegisteredRecoveryStorage(string path, NativeReplicaOperationKey key)
    {
        using var store = new LiteDatabase(path);
        var row = Assert.Single(store.GetCollection<BsonDocument>("native_apply_journal").FindAll(),
            value => value["OperationId"].IsGuid && value["OperationId"].AsGuid == key.OperationId);
        var receipts = store.GetCollection<BsonDocument>("operation_receipts").FindAll().ToArray();
        var proof = row["RegisteredNativeEditProof"].AsDocument;
        Scope? owner = null;
        var envelope = proof["SourceEnvelope"];
        if (envelope.IsDocument && envelope["Version"].AsInt32 == 1 && envelope["CanonicalSource"].IsBinary &&
            envelope["CanonicalSource"].AsBinary.Length > 1)
        {
            var source = Assert.IsType<SubmitRegisteredNativeEdit>(JsonSerializer.Deserialize(envelope["CanonicalSource"].AsBinary,
                RegisteredNativeEditJson.Default.SubmitRegisteredNativeEdit));
            var intent = source.Edit.Approval.Intent;
            owner = new(intent.Key.LibraryId, source.Access.Enrollment.AgreementId, intent.Key.OriginInstanceId, intent.Key.OperationId,
                intent.LocalCatalogId, source.Access.SnapshotId, source.Edit.Position);
        }
        return new(row["RegisteredNativeEditProof"]["SourceFingerprint"].AsString,
            store.GetCollection<BsonDocument>("revision_heads").FindById(key.LibraryId)["CurrentRevision"].AsInt64,
            receipts.Count(IsRegisteredRecoveryBaselineClaim),
            receipts.Count(value => value["OperationId"].IsGuid && value["OperationId"].AsGuid == key.OperationId), owner);
    }

    private static bool IsRegisteredRecoveryBaselineClaim(BsonDocument row) =>
        row["Receipt"].IsDocument && row["Receipt"]["Type"].AsString == "RegisteredNativeEditBaseline";

    private sealed record RecoveredHostStorage(string SourceFingerprint, long FeedHead, int Claims, int Receipts, Scope? CanonicalOwner);

    private sealed class ObservedPreparedHostWorker(StockRepointOwner stock, bool pauseFirstApply = false, bool applyBeforePause = false)
        : INativeLibraryWorker
    {
        internal List<WorkerCall> Calls { get; } = [];
        internal int NativeEffects { get; private set; }

        public async Task<NativeWorkerReply> ExecuteAsync(NativeWorkerRequest request, CancellationToken token)
        {
            if (request.Approval is not { } approved)
                return await stock.ExecuteAsync(request, token);
            var key = approved.Intent.Key;
            Calls.Add(new(request.Operation.ToString(), key.LibraryId, key.AgreementId, key.OriginInstanceId, key.OperationId, approved.ApprovedIntentDigest));
            if (request.Operation == NativeWorkerOperation.Apply && pauseFirstApply && !applyBeforePause)
                return new(NativeWorkerStatus.Pending, "test-interrupted-before-native-effect");
            var result = await stock.ExecuteAsync(request, token);
            if (request.Operation != NativeWorkerOperation.Apply || result.Status != NativeWorkerStatus.Success)
                return result;
            NativeEffects++;
            return pauseFirstApply ? new(NativeWorkerStatus.Pending, "test-interrupted-after-native-effect") : result;
        }
    }
}
