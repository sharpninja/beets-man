using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using Xunit;

namespace BeetsMan.Host.IntegrationTests;

public sealed partial class NativeTrackRatingRepositoryIntegrationTests
{
    /// <summary>Runs the existing star CQRS pair through the selected native owner, private review, revert, commit and restart.</summary>
    /// <remarks>2026-12-05: TEST-LIBRARYREPLICA-001#ac-mock-then-bind and FR-LIBRARY-003#ac-rating-batch bind the actual unchanged command surface and durable local approval.</remarks>
    [Fact]
    public async Task SelectedNativeStarCommandsOwnSetClearRevertAndReplay()
    {
        var token = TestContext.Current.CancellationToken;
        var root = Directory.CreateTempSubdirectory("beets-selected-native-rating-");
        try
        {
            var path = Path.Combine(root.FullName, "desktop.db");
            var native = Path.Combine(root.FullName, "beets.db");
            var audio = Path.Combine(root.FullName, "recording.flac");
            byte[] originalNative = [12, 13, 14];
            byte[] originalAudio = [21, 22, 23];
            File.WriteAllBytes(native, originalNative);
            File.WriteAllBytes(audio, originalAudio);
            var target = new NativeTrackRatingTarget(Library, Desktop, Track, 31, Digest);
            var scope = new LibraryBatchScope(Library, Origin);
            var request = new RequestContext(Guid.NewGuid(), Origin);
            var attempt = new CommandContext(request, SetOperation);
            var proposed = new SetTrackRating(Track, 34, 4);
            NativeLibraryBinding binding;
            using (var seeded = LiteDbDesktopPlaylistStore.Open(path, true))
            {
                var mappings = (INativeLibraryBindingStore)seeded;
                binding = DesktopResult(await mappings.SaveNativeLibraryBindingAsync(new(Guid.NewGuid(), Library, Desktop,
                    Path.Combine(root.FullName, "beets.yaml"), native, root.FullName, Digest, Guid.NewGuid(), 0), 0, token));
                DesktopResult(await mappings.SaveNativeEntityKeysAsync(binding.ProfileId, binding.Revision,
                    [new(new(Library, NativeEntityKind.Item, Track, Desktop, 31, 34, Digest), null)], token));
            }
            using (var staged = new LiteDatabase(path)) SeedAcceptedAndLegacyRows(staged);

            CommitLibraryBatch approved;
            CommandContext commitAttempt;
            LibraryBatchCommitReceipt originalCommit;
            using (var desktop = LiteDbDesktopPlaylistStore.Open(path, false))
            {
                var dispatcher = SelectedNativeRatingDispatcher(desktop, scope, binding, target);
                Assert.Equal(new TrackRatingState(Track, null, 34), DesktopResult(await dispatcher.QueryAsync(new GetTrackRating(Track), request, token)));
                var named = DesktopResult(await dispatcher.SendAsync(proposed, attempt, token));
                Assert.Equal(new TrackRatingState(Track, 4, 35), named);
                Assert.Equal(named, DesktopResult(await dispatcher.SendAsync(proposed, attempt, token)));
                Assert.IsType<Outcome<TrackRatingState>.Conflict>(await dispatcher.SendAsync(proposed with { Rating = 3 }, attempt, token));
                Assert.IsType<Outcome<TrackRatingState>.Conflict>(await dispatcher.SendAsync(proposed, new(request, Guid.NewGuid()), token));
                var mode = DesktopResult(await dispatcher.QueryAsync(new GetLibraryBatchMode(), request, token));
                DesktopResult(await dispatcher.SendAsync(new SetLibraryBatchMode(true, mode.Revision), new(request, Guid.NewGuid()), token));
                var cleared = new SetTrackRating(Track, 35, null);
                var privateClear = DesktopResult(await dispatcher.SendAsync(cleared, new(request, Guid.NewGuid()), token));
                Assert.NotNull(privateClear.Stage);
                Assert.Null(DesktopResult(await dispatcher.QueryAsync(new GetTrackRating(Track), request, token)).Rating);
                Assert.Equal(new NativeAcceptedTrackRating(4, 35), DesktopResult(await ((INativeTrackRatingStore)desktop).ReadNativeTrackRatingAsync(target, token)).Accepted);
                var review = DesktopResult(await dispatcher.QueryAsync(new GetLibraryBatchReview(), request, token));
                var staged = Assert.IsType<LibraryBatchChange.TrackRating>(Assert.Single(review.Entries).Change);
                Assert.Equal((target, new NativeAcceptedTrackRating(4, 35)), (staged.Native!.Selection.Track, staged.Native.BeforeAccepted));
                DesktopResult(await dispatcher.SendAsync(new RevertLibraryBatch(review.Version), new(request, Guid.NewGuid()), token));
                Assert.Equal(4, DesktopResult(await dispatcher.QueryAsync(new GetTrackRating(Track), request, token)).Rating);
                DesktopResult(await dispatcher.SendAsync(cleared, new(request, Guid.NewGuid()), token));
                review = DesktopResult(await dispatcher.QueryAsync(new GetLibraryBatchReview(), request, token));
                approved = new(new(review.Version, review.ReviewId!.Value));
                commitAttempt = new(request, Guid.NewGuid());
                originalCommit = DesktopResult(await dispatcher.SendAsync(approved, commitAttempt, token));
                Assert.Equal(36L, originalCommit.CatalogRevision);
                Assert.Equal(new NativeAcceptedTrackRating(null, 36), DesktopResult(await ((INativeTrackRatingStore)desktop).ReadNativeTrackRatingAsync(target, token)).Accepted);
            }
            using (var desktop = LiteDbDesktopPlaylistStore.Open(path, false))
            {
                var dispatcher = SelectedNativeRatingDispatcher(desktop, scope, binding, target);
                Assert.Equal(originalCommit, DesktopResult(await dispatcher.SendAsync(approved, commitAttempt, token)));
                Assert.Equal(new TrackRatingState(Track, null, 36), DesktopResult(await dispatcher.QueryAsync(new GetTrackRating(Track), request, token)));
                Assert.IsType<Outcome<TrackRatingState>.Invalid>(await dispatcher.QueryAsync(new GetTrackRating(OtherTrack), request, token));
            }
            using (var db = new LiteDatabase(path)) AssertLegacyRows(db);
            Assert.Equal(originalNative, File.ReadAllBytes(native));
            Assert.Equal(originalAudio, File.ReadAllBytes(audio));
        }
        finally { root.Delete(recursive: true); }
    }

    /// <summary>Composes the exact real selected native command owners used by desktop bootstrap.</summary>
    /// <remarks>2026-12-05: FR-LIBRARY-003#ac-track-rating proves the same commands route through the independently owned accepted store.</remarks>
    private static RequestDispatcher SelectedNativeRatingDispatcher(LiteDbDesktopPlaylistStore desktop, LibraryBatchScope scope, NativeLibraryBinding binding,
        NativeTrackRatingTarget target)
    {
        var reader = new LiteDbCatalogReader(desktop, scope.LibraryId, binding.MusicRoot, () => true, batchScope: scope);
        reader.ActivateNativeCatalog(new(binding, new LocalCatalogMedia(binding.MusicRoot), [], [], [], new Dictionary<Guid, NativeTrackRatingTarget> { [target.StableTrackId] = target }, []));
        var denied = new RatingLegacyDenied();
        var batches = new LibraryBatchHandlers(scope, desktop, denied, nativePublisher: new NativeLocalBatchPublisher(desktop, denied, denied));
        var builder = new RequestDispatcher.Builder();
        batches.Register(builder);
        new TrackRatingHandlers(scope, denied, denied, batches, denied, new SelectedNativeTrackRatings(desktop, reader, scope)).Register(builder);
        return builder.Build();
    }

    private sealed class RatingLegacyDenied : IApprovedLibraryBatchPublisher, INativeLibraryWorker, ITrackRatingReader, ITrackRatingWriter
    {
        public Task<Outcome<LibraryBatchCommitReceipt>> PublishAsync(LibraryBatchScope scope, LibraryBatchReview review, Guid operationId, CancellationToken token) =>
            throw new InvalidOperationException("A native rating tried to use the legacy batch owner.");
        public Task<NativeWorkerReply> ExecuteAsync(NativeWorkerRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("An app-owned rating tried to write native metadata.");
        public Task<Outcome<TrackRatingState>> ReadRatingAsync(LibraryBatchScope scope, Guid trackId, CancellationToken token) =>
            throw new InvalidOperationException("A native rating tried to read legacy records.");
        public Task<Outcome<TrackRatingState>> WriteRatingAsync(LibraryBatchScope scope, SetTrackRating edit, Guid operation, CancellationToken token) =>
            throw new InvalidOperationException("A native rating tried to write legacy records.");
    }
}
