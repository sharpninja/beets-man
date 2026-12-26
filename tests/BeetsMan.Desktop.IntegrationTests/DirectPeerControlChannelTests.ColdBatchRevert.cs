using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using BeetsMan.Desktop.Adapters.Configuration;
using BeetsMan.Desktop.Adapters.Host;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.NativeManagement;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Desktop.Application.Persistence;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using Xunit;
using static BeetsMan.Desktop.Tests.MixedNativeBatchPublicationAssertions;
using JsonSerializer = System.Text.Json.JsonSerializer;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed class ColdDirectBatchRevertIntegrationTests
{
    /// <summary>Restarts the full desktop against a signed Direct enrollment and exclusive stock read lock.</summary>
    /// <remarks>2026-12-15: FR-LIBRARY-002#ac-batch-revert, FR-LIBRARYREPLICA-001#ac-local-review,
    /// TR-NATIVELIBRARY-ARCH-001#ac-contract and TEST-NATIVELIBRARY-001#ac-mock-then-bind share the mock oracle and the actual dispatcher.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ColdEnrolledDirectBatchRevertKeepsExactOwnersAndFences(bool entered)
    {
        using var enrolled = new DirectPeerControlChannelTests();
        await enrolled.ProveColdDirectRevertAsync(entered);
    }
}

public sealed partial class DirectPeerControlChannelTests
{
    internal async Task ProveColdDirectRevertAsync(bool entered)
    {
        using var sourceKey = CreateCertificate();
        using var receiverKey = CreateCertificate();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(4));
        var token = deadline.Token;
        using var hostCalls = new ColdBatchHost();
        using var http = new HttpClient(hostCalls);
        var folder = Directory.CreateTempSubdirectory("beets-cold-direct-revert-");
        try
        {
            var actor = new MediaStoreFixture(folder, new(Guid.NewGuid(), Key(sourceKey)), new(Guid.NewGuid(), Key(receiverKey)));
            var directions = DirectPeerDirections.InitiatorToResponder | DirectPeerDirections.ResponderToInitiator;
            var terms = new DirectPeerTerms(actor.Library, actor.Source.InstanceId, DirectPeerRecordKinds.Catalog |
                DirectPeerRecordKinds.Playlist | DirectPeerRecordKinds.Favorite | DirectPeerRecordKinds.ListeningHistory |
                DirectPeerRecordKinds.CompleteNativeReplicaV1, directions, directions);
            var transcript = new DirectPeerProposalTranscript(actor.Agreement, actor.Source, actor.Target,
                [.. Enumerable.Repeat((byte)1, 32)], [.. Enumerable.Repeat((byte)2, 32)], terms, DateTimeOffset.UtcNow.AddMinutes(3));
            var settings = JsonBootstrapFile.ResolveDefaults(folder.FullName, actor.SourceRoot) with
            {
                DatabasePath = Path.Combine(folder.FullName, "source-store.db"),
                RollingLog = null
            };
            var configuration = new JsonBootstrapFile(settings);
            MediaSuccess(await configuration.WriteAsync(settings, (await configuration.ReadAsync(token)).Stamp, token));
            var host = new DesktopHostBinding(new Uri("https://127.0.0.1:8443/"), http, new ColdBatchHostCredential());
            var ordinary = new LibraryBatchScope(actor.Library, actor.Source.InstanceId);
            var ordinaryRequest = new RequestContext(Guid.NewGuid(), actor.Source.InstanceId);
            var playlistChild = Guid.NewGuid();
            var nativeChild = Guid.NewGuid();
            var commit = Guid.NewGuid();
            var stage = settings.DatabasePath + ".import-stage";
            MixedStockCatalog catalog;
            Guid profile;
            Guid ordinaryBatch;
            using (var source = actor.OpenSource())
            using (var receiver = actor.OpenTarget())
            {
                catalog = await ProvisionMixedStockCatalogAsync(actor, source, receiver, sourceKey, receiverKey, transcript,
                    DirectPeerAgreementProof.GetTermsDigest(transcript), token);
                profile = source.StoreId;
                var decoy = new LibraryBatchHandlers(ordinary, source, new StandaloneLibraryBatchPublisher(source));
                var mode = MediaSuccess(await decoy.HandleAsync(new SetLibraryBatchMode(true, 0), new(ordinaryRequest, Guid.NewGuid()), token));
                ordinaryBatch = mode.BatchId!.Value;
                MediaSuccess(await decoy.StageAsync(new LibraryBatchChange.Playlist(Guid.NewGuid(), 1, null, "Ordinary decoy", []),
                    new(ordinaryRequest, playlistChild), token));
                await ClaimCopyAsync(source, ordinary, stage, Path.Combine(actor.SourceRoot, "second.m4a"));
            }

            var target = new DirectPeerCatalogTarget(actor.Agreement, catalog.Binding.LocalCatalogId);
            var direct = new LibraryBatchScope(actor.Library, actor.Source.InstanceId) { IsDirectPeer = true, NativeDirectCatalog = target };
            var directRequest = ordinaryRequest with { DirectCatalog = target };
            var directCopyRoot = Path.Combine(stage, "direct", target.AgreementId.ToString("N"), target.LocalCatalogId.ToString("N"));
            var stock = new ColdBatchWorker(NewMixedStockProcess());
            LibraryBatchReview approved;
            NativeManagementReviewKey reviewKey;
            await using (var warm = OpenDesktop(stock))
            {
                var bus = await WorkspaceAsync(warm, token);
                var mode = MediaSuccess(await bus.QueryAsync(new GetLibraryBatchMode(), directRequest, token));
                Assert.Equal(actor.Library, mode.LibraryId);
                Assert.NotEqual(actor.Agreement, mode.LibraryId);
                MediaSuccess(await bus.SendAsync(new SetLibraryBatchMode(true, mode.Revision), Command(), token));
                var draft = MediaSuccess(await bus.SendAsync(new CreatePlaylistDraft(new PlaylistDraftSource.QueueSnapshot(profile, 1,
                    [catalog.First.StableEntityId])), Command(), token));
                Assert.NotNull(MediaSuccess(await bus.SendAsync(new SavePlaylist(draft.DraftId, "Direct private playlist", draft.Revision, null),
                    new(directRequest, playlistChild), token)).LocalBatch);
                var owner = MediaSuccess(await bus.QueryAsync(new GetActiveNativeManagementOwner(), directRequest, token));
                Assert.Equal(target.LocalCatalogId, owner?.LocalCatalogId);
                var tags = MediaSuccess(await bus.QueryAsync(new GetTrackTags(catalog.First.StableEntityId), directRequest, token));
                var field = new NativeCatalogTagTarget(owner!.Value, NativeEntityKind.Item, catalog.First.StableEntityId, tags.CatalogRevision);
                var preview = await bus.SendAsync(new PreviewEditNativeCatalogFields(
                    [new(field, [new("genre", NativeFieldKind.Text, "Direct staged genre")])]), Command(), token);
                Assert.True(preview is Outcome<NativeTagEffectReview>.Success, $"Direct native preview failed: {preview}");
                var review = MediaSuccess(preview);
                Assert.Equal(target.AgreementId, review.Scope.AgreementId);
                var staging = await bus.SendAsync(new ApplyNativeTagTransfer(review.ReviewId, review.Revision),
                    new(directRequest, nativeChild), token);
                Assert.True(staging is Outcome<NativeTagEffectReceipt>.Success, $"Direct native staging failed: {staging}");
                var staged = MediaSuccess(staging);
                Assert.Equal(NativeTagEffectStatus.Staged, staged.Status);
                Assert.NotNull(staged.LocalStage);
                reviewKey = new(actor.Library, target.LocalCatalogId, actor.Source.InstanceId, target.AgreementId,
                    NativeManagementWorkflow.TagEffect, review.ReviewId);
                approved = MediaSuccess(await bus.QueryAsync(new GetLibraryBatchReview(), directRequest, token));
                Assert.Equal(new[] { playlistChild, nativeChild }, approved.Entries.Select(entry => entry.OperationId));
                Assert.NotEqual(ordinaryBatch, approved.Version.BatchId);
                stock.FailPreview = entered ? 2 : 1;
                var failed = Assert.IsType<Outcome<LibraryBatchCommitReceipt>.DependencyFailure>(await bus.SendAsync(
                    new CommitLibraryBatch(new(approved.Version, approved.ReviewId!.Value)), new(directRequest, commit), token));
                Assert.True(failed.Retryable, failed.Code);
                Assert.Equal("cold-fixture-native-preflight-unavailable", failed.Code);
            }

            using (var source = actor.OpenSource())
                await ClaimCopyAsync(source, direct, directCopyRoot, Path.Combine(actor.SourceRoot, "first.m4a"));

            var before = await ObserveAsync("retained");
            Assert.NotEqual(before.Ordinary.PrivateCopy, before.Direct.PrivateCopy);
            Outcome<LibraryBatchMode> result;
            using (var blocker = await LockStockAsync(catalog.Location.CatalogPath, token))
            {
                try
                {
                    await AssertStockBlockedAsync(catalog.Location.CatalogPath, token);
                    await using (var cold = OpenDesktop(NewMixedStockProcess()))
                    {
                        var bus = await WorkspaceAsync(cold, token);
                        await VerifyRetainedAsync(bus);
                        var revert = new RevertLibraryBatch(approved.Version);
                        if (!entered)
                        {
                            Assert.Equal("stale-library-batch-review", Code(await bus.SendAsync(
                                new RevertLibraryBatch(approved.Version with { Revision = approved.Version.Revision - 1 }), Command(), token)));
                            Assert.Equal("direct-peer-catalog-origin-invalid", Code(await bus.SendAsync(revert,
                                new(directRequest with { OriginInstanceId = Guid.NewGuid() }, Guid.NewGuid()), token)));
                            Assert.Equal("native-replica-catalog-binding-changed", Code(await bus.SendAsync(revert,
                                new(directRequest with { DirectCatalog = target with { LocalCatalogId = Guid.NewGuid() } }, Guid.NewGuid()), token)));
                            using var cancelled = new CancellationTokenSource();
                            cancelled.Cancel();
                            Assert.Equal("cancelled", Code(await bus.SendAsync(revert, Command(), cancelled.Token)));
                            await VerifyRetainedAsync(bus);
                        }
                        var blockedBrowse = await bus.QueryAsync(new BrowseCatalog(CatalogCategory.Tracks, new(), new(CatalogSortKey.Title)),
                            directRequest, token);
                        Assert.IsType<Outcome<CatalogPage>.DependencyFailure>(blockedBrowse);
                        result = await bus.SendAsync(revert, Command(), token);
                    }
                    await AssertStockBlockedAsync(catalog.Location.CatalogPath, token);
                }
                finally
                {
                    blocker.StandardInput.Close();
                    await blocker.WaitForExitAsync(CancellationToken.None);
                }
            }
            if (!entered)
                Assert.False(MediaSuccess(result).ImportCleanupPending);
            var after = await ObserveAsync(Code(result));
            VerifyColdDirectRevert(before, after, before.Direct.Scope, approved.Version.BatchId, commit, approved.ReviewId!.Value,
                [playlistChild, nativeChild], entered ? "library-batch-commit-in-progress" : "reverted", entered);

            async Task ClaimCopyAsync(LiteDbDesktopPlaylistStore store, LibraryBatchScope scope, string copyRoot, string input)
            {
                var adapter = new FileLibraryBatchImportStage(copyRoot, actor.SourceRoot);
                Assert.Single(MediaSuccess(await adapter.CopyAsync(scope, playlistChild, [input], token)));
                MediaSuccess(await ((IWriteUnitOfWork<ILibraryBatchRepository>)store).ExecuteAsync(repository =>
                {
                    Assert.NotNull(repository.FindStage(scope, playlistChild));
                    repository.ClaimImportCopies(scope, playlistChild);
                    return new Outcome<bool>.Success(true);
                }, token));
            }

            DesktopStartup OpenDesktop(INativeLibraryWorker worker) => new(settings, [], actor.Library, actor.Source.InstanceId,
                _ => new PluginWorkerIntegrationTests.TestPlaybackOutput(), isOffline: () => true, host: host, nativeWorker: worker);

            CommandContext Command() => new(directRequest, Guid.NewGuid());

            async Task VerifyRetainedAsync(IRequestDispatcher bus)
            {
                var mode = await bus.QueryAsync(new GetLibraryBatchMode(), directRequest, token);
                Assert.True(mode is Outcome<LibraryBatchMode>.Success, $"Cold Direct mode expected while stock is locked; got {mode}.");
                Assert.Equal(actor.Library, MediaSuccess(mode).LibraryId);
                Assert.Equal(approved.Version.BatchId, MediaSuccess(mode).BatchId);
                Assert.True(MediaSuccess(mode).IsCommitting);
                var review = MediaSuccess(await bus.QueryAsync(new GetLibraryBatchReview(), directRequest, token));
                Assert.Equal(approved.Version, review.Version);
                Assert.Equal(approved.ReviewId, review.ReviewId);
                Assert.Equal(approved.Entries.Select(entry => entry.OperationId), review.Entries.Select(entry => entry.OperationId));
            }

            async Task<ColdDirectBatchObservation> ObserveAsync(string outcome)
            {
                using var source = actor.OpenSource();
                var review = MediaSuccess(await ((INativeManagementReviewStore)source).ReadAsync(reviewKey, token));
                var paths = Directory.GetFiles(stage, "*.copy", SearchOption.AllDirectories);
                var directPath = paths.SingleOrDefault(path => Path.GetRelativePath(directCopyRoot, path).StartsWith(actor.Library.ToString("N"),
                    StringComparison.Ordinal));
                var ordinaryPath = paths.Single(path => Path.GetRelativePath(stage, path).StartsWith(actor.Library.ToString("N"),
                    StringComparison.Ordinal));
                var directState = await ReadAsync(direct, approved.Version.BatchId, $"direct/{actor.Agreement:N}/{actor.Source.InstanceId:N}",
                    [playlistChild, nativeChild], review?.State.ToString() ?? "Absent", directPath);
                var ordinaryState = await ReadAsync(ordinary, ordinaryBatch, $"{actor.Library:N}/{actor.Source.InstanceId:N}",
                    [playlistChild], "Absent", ordinaryPath);
                var tables = MediaSuccess(await source.ReadAsync(database => new Outcome<string>.Success(string.Join('|',
                    new[] { "catalog_playlists", "direct_peer_changes", "native_edit_outbox" }.Select(name =>
                        $"{name}:{database.GetCollection<BsonDocument>(name).Count()}"))), token));
                return new(outcome, directState, ordinaryState, Digest(catalog.Location.CatalogPath),
                    string.Join('|', Directory.GetFiles(actor.SourceRoot).Order(StringComparer.Ordinal).Select(Digest)), tables, hostCalls.Publications, true);

                async Task<ColdDirectBatchState> ReadAsync(LibraryBatchScope scope, Guid batch, string key, Guid[] children,
                    string state, string? copy) => MediaSuccess(await ((IWriteUnitOfWork<ILibraryBatchRepository>)source).ExecuteAsync(repository =>
                {
                    var record = repository.Read(scope);
                    var receipts = children.Select(child => Assert.IsType<LibraryBatchStageRecord>(repository.FindStage(scope, child)));
                    Assert.Null(repository.FindCommit(scope, commit));
                    Assert.Equal(copy is null ? [] : new[] { playlistChild }, repository.ImportCopyClaims(scope));
                    return new Outcome<ColdDirectBatchState>.Success(new(key, record.BatchId!.Value, record.Seal?.OperationId,
                        record.Seal?.Command.Approval.ReviewId ?? record.ReviewId, [.. repository.ReadEntries(scope, batch).Select(row => row.OperationId)],
                        JsonSerializer.Serialize(receipts), state, copy is null ? null : Digest(copy), record.NativeManagementStarted));
                }, token));
            }
        }
        finally { folder.Delete(recursive: true); }
    }

    private static async Task<IRequestDispatcher> WorkspaceAsync(DesktopStartup startup, CancellationToken token) =>
        Assert.IsAssignableFrom<IRequestDispatcher>(MediaSuccess(await startup.StartAsync(token)).Workspace);

    private static string Code(Outcome<LibraryBatchMode> outcome) => outcome switch
    {
        Outcome<LibraryBatchMode>.Success => "reverted",
        Outcome<LibraryBatchMode>.Cancelled => "cancelled",
        Outcome<LibraryBatchMode>.Conflict conflict => conflict.Code,
        Outcome<LibraryBatchMode>.Invalid invalid => Assert.Single(invalid.Issues).Code,
        Outcome<LibraryBatchMode>.DependencyFailure failure => failure.Code,
        _ => throw new InvalidOperationException("Unexpected batch outcome.")
    };

    private static string Digest(string path)
    {
        using var bytes = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    /// <summary>Holds the stock database lock until the fixture sends COMMIT.</summary>
    /// <remarks>2026-12-25: FR-LIBRARY-002#ac-batch-revert and TEST-NATIVELIBRARY-001#ac-mock-then-bind
    /// use SQLite stdout to observe lock readiness without reading a marker that SQLite may still hold open.</remarks>
    private static async Task<Process> LockStockAsync(string path, CancellationToken token)
    {
        var blocker = StartSqlite(path);
        try
        {
            await blocker.StandardInput.WriteLineAsync("PRAGMA journal_mode=DELETE;").ConfigureAwait(false);
            await blocker.StandardInput.WriteLineAsync("BEGIN EXCLUSIVE;").ConfigureAwait(false);
            await blocker.StandardInput.WriteLineAsync("SELECT 'stock-lock-acquired';").ConfigureAwait(false);
            await blocker.StandardInput.FlushAsync(token).ConfigureAwait(false);

            using var readiness = CancellationTokenSource.CreateLinkedTokenSource(token);
            readiness.CancelAfter(TimeSpan.FromSeconds(5));
            var journalMode = await blocker.StandardOutput.ReadLineAsync(readiness.Token).ConfigureAwait(false);
            var lockSignal = await blocker.StandardOutput.ReadLineAsync(readiness.Token).ConfigureAwait(false);
            if (!string.Equals(journalMode, "delete", StringComparison.Ordinal) ||
                !string.Equals(lockSignal, "stock-lock-acquired", StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"SQLite did not establish the exclusive lock (journal mode: {journalMode}, signal: {lockSignal}).");
            }

            return blocker;
        }
        catch
        {
            blocker.StandardInput.Close();
            blocker.Dispose();
            throw;
        }
    }

    private static async Task AssertStockBlockedAsync(string path, CancellationToken token)
    {
        using var probe = StartSqlite(path, "SELECT COUNT(*) FROM items;");
        await probe.WaitForExitAsync(token);
        Assert.NotEqual(0, probe.ExitCode);
        Assert.Contains("database is locked", await probe.StandardError.ReadToEndAsync(token), StringComparison.OrdinalIgnoreCase);
    }

    private static Process StartSqlite(string database, string? statement = null)
    {
        var start = new ProcessStartInfo("sqlite3")
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        start.ArgumentList.Add("-batch");
        start.ArgumentList.Add("-bail");
        start.ArgumentList.Add(database);
        if (statement is not null)
            start.ArgumentList.Add(statement);
        return Process.Start(start) ?? throw new InvalidOperationException("Could not start isolated SQLite.");
    }

    private sealed class ColdBatchWorker(INativeLibraryWorker stock) : INativeLibraryWorker
    {
        internal int FailPreview { get; set; }

        public Task<NativeWorkerReply> ExecuteAsync(NativeWorkerRequest request, CancellationToken token) =>
            request.Operation == NativeWorkerOperation.PreviewMaintenancePaths && FailPreview > 0 && --FailPreview == 0
                ? Task.FromResult(new NativeWorkerReply(NativeWorkerStatus.Unavailable, "cold-fixture-native-preflight-unavailable"))
                : stock.ExecuteAsync(request, token);
    }

    private sealed class ColdBatchHost : HttpMessageHandler
    {
        internal int Publications { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.AbsolutePath.Contains("/approved-batches", StringComparison.Ordinal))
                Publications++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { RequestMessage = request });
        }
    }

    private sealed class ColdBatchHostCredential : IRegisteredHostTokenProvider
    {
        public ValueTask<string?> GetTokenAsync(Guid libraryId, Guid originInstanceId, CancellationToken cancellationToken) =>
            ValueTask.FromResult<string?>("isolated-cold-direct-fixture");
    }
}
