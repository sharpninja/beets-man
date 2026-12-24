using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.NativeManagement;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Binds the admitted native maintenance targets through the selected catalog, private LiteDB journal and real filesystem owners.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-bulk-review and ac-organize-remove, TR-NATIVELIBRARY-ARCH-001#ac-contract, use case 20029.</remarks>
[Trait("Category", "NativeDesktop")]
public sealed partial class NativeBulkMaintenanceBindingTests
{
    [Theory]
    [InlineData(NativeMaintenanceAction.Move)]
    [InlineData(NativeMaintenanceAction.Copy)]
    [InlineData(NativeMaintenanceAction.Repoint)]
    [InlineData(NativeMaintenanceAction.RemoveCatalog)]
    [InlineData(NativeMaintenanceAction.DeleteAudio)]
    public async Task NativeOrganizationAndRemovalPreservesDistinctOwnedEffects(NativeMaintenanceAction action)
    {
        using var owner = await Fixture.OpenAsync(TestContext.Current.CancellationToken);
        var track = NativeBulkMaintenanceScenario.Filtered[0];
        var before = await owner.InspectAsync();
        var original = await owner.HashAsync(track.Path);
        var unrelated = await owner.HashAsync(NativeBulkMaintenanceScenario.OtherFile);
        var occupied = await owner.HashAsync(NativeBulkMaintenanceScenario.OccupiedNight);

        if (action == NativeMaintenanceAction.Repoint)
            File.Copy(owner.PathOf(track.Path), owner.PathOf(NativeBulkMaintenanceScenario.OccupiedNight), overwrite: true);
        var observed = await owner.OpenReviewAsync(action, [track.Id]);
        var target = Assert.Single(observed.Items);
        Assert.Equal(track.Id, target.Entity.StableId);
        Assert.Equal(track.Path, target.Entity.Before.RelativeAudioPath);
        Assert.Equal(original, target.Source!.Sha256);

        var consent = action == NativeMaintenanceAction.DeleteAudio ? await owner.ApproveAsync(observed) : null;
        if (consent is not null)
        {
            Assert.NotEqual(observed.Version.ReviewId, consent.ConsentId);
            var file = Assert.Single(consent.Targets);
            Assert.Equal((track.Id, target.Entity.Before.NativeKey, original), (file.StableId, file.NativeKey, file.File.Sha256));
        }
        var operationId = Guid.NewGuid();
        var result = await owner.ConfirmAsync(observed, operationId, consent?.ConsentId);
        Assert.Equal(NativeMaintenanceStatus.Applied, result.Status);
        Assert.Equal([track.Id], result.VerifiedItems);
        await owner.ReopenAsync();
        var replay = await owner.ResumeAsync(observed.Version.ReviewId);
        Assert.Equal(result.Status, replay.Status);
        Assert.Equal(result.VerifiedItems, replay.VerifiedItems);
        Assert.Equal(NativeMaintenanceStatus.Stale, (await owner.ConfirmAsync(observed, Guid.NewGuid(), consent?.ConsentId)).Status);

        var after = await owner.InspectAsync();
        var row = after.Items.SingleOrDefault(item => item.NativeKey == target.Entity.Before.NativeKey);
        Assert.Equal(action is NativeMaintenanceAction.RemoveCatalog or NativeMaintenanceAction.DeleteAudio, row is null);
        if (row is not null)
            Assert.Equal(action is NativeMaintenanceAction.Move or NativeMaintenanceAction.Repoint ? target.ProposedPath : track.Path, row.RelativeAudioPath);
        Assert.Equal(action is not (NativeMaintenanceAction.Move or NativeMaintenanceAction.DeleteAudio), File.Exists(owner.PathOf(track.Path)));
        if (File.Exists(owner.PathOf(track.Path)))
            Assert.Equal(original, await owner.HashAsync(track.Path));
        if (target.ProposedPath is { } destination)
            Assert.Equal(original, await owner.HashAsync(destination));
        if (action is NativeMaintenanceAction.Move or NativeMaintenanceAction.Copy)
        {
            Assert.Equal(NativeBulkMaintenanceScenario.KeepBothNight, target.ProposedPath);
            Assert.Equal(occupied, await owner.HashAsync(NativeBulkMaintenanceScenario.OccupiedNight));
        }
        Assert.Equal(unrelated, await owner.HashAsync(NativeBulkMaintenanceScenario.OtherFile));
        Assert.Equal(before.Albums.Select(item => (item.NativeKey, item.Genre)), after.Albums.Select(item => (item.NativeKey, item.Genre)));
        Assert.Equal(before.Items.Where(item => item.NativeKey != target.Entity.Before.NativeKey).Select(item => (item.NativeKey, item.RelativeAudioPath)),
            after.Items.Where(item => item.NativeKey != target.Entity.Before.NativeKey).Select(item => (item.NativeKey, item.RelativeAudioPath)));
    }

    /// <summary>Resumes the exact moved catalog owner and verifies the already published destination before removing the source.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-organize-remove and FR-BEETS-001#ac-recover verify the actual native lost-reply branch.</remarks>
    [Fact]
    public async Task ResumePendingMoveUsesTheOriginallyAdmittedNativeOperation()
    {
        using var owner = await Fixture.OpenAsync(TestContext.Current.CancellationToken);
        var track = NativeBulkMaintenanceScenario.Filtered[0];
        var before = await owner.HashAsync(track.Path);
        var review = await owner.OpenReviewAsync(NativeMaintenanceAction.Move, [track.Id]);
        var operation = Guid.NewGuid();
        owner.DropNextCatalogReply();
        var held = await owner.DeliverConfirmationAsync(review, operation, null);
        Assert.Equal("fixture-native-reply-lost", Assert.IsType<Outcome<NativeMaintenanceResult>.DependencyFailure>(held).Code);
        Assert.Equal(before, await owner.HashAsync(track.Path));
        Assert.Equal(before, await owner.HashAsync(NativeBulkMaintenanceScenario.KeepBothNight));

        await owner.ReopenAsync();
        Assert.Equal(NativeMaintenanceStatus.Stale, (await owner.ConfirmAsync(review, Guid.NewGuid(), null)).Status);
        var resumed = await owner.ResumeAsync(review.Version.ReviewId);
        Assert.Equal(NativeMaintenanceStatus.Applied, resumed.Status);
        Assert.Equal([track.Id], resumed.VerifiedItems);
        Assert.False(File.Exists(owner.PathOf(track.Path)));
        Assert.Equal(before, await owner.HashAsync(NativeBulkMaintenanceScenario.KeepBothNight));
        Assert.Equal(operation, Assert.Single(owner.RecoveredNativeOperations));
    }

    [Fact]
    public async Task BulkReviewPinsEveryOrderedItemAndAlbumAndFreshTagEffects()
    {
        using var owner = await Fixture.OpenAsync(TestContext.Current.CancellationToken);
        var expected = NativeBulkMaintenanceScenario.Filtered;
        var before = await owner.InspectAsync();
        var untouched = await owner.HashAsync(NativeBulkMaintenanceScenario.OtherFile);
        var command = await owner.OpenReviewAsync(NativeMaintenanceAction.WriteCatalogTags, [.. expected.Select(row => row.Id)]);
        Assert.Equal(expected.Select(track => (track.Id, track.Path)),
            command.Items.Select(item => (item.Entity.StableId, item.Entity.Before.RelativeAudioPath!)));
        Assert.Equal([NativeBulkMaintenanceScenario.OpenWater, NativeBulkMaintenanceScenario.Headland], command.Albums.Select(album => album.StableId));
        Assert.All(command.Albums, album => Assert.Equal(("Rock", NativeBulkMaintenanceScenario.Genre),
            (Assert.Single(album.Fields).Before?.Value, Assert.Single(album.Fields).Proposed.Value)));

        Assert.All(before.Albums.Where(album => album.Title is "Open Water" or "Headland"), album =>
        {
            Assert.Equal("Rock", album.Genre);
            var empty = Assert.Single(album.Fields, field => field.Name == "genres");
            Assert.Empty(Assert.IsType<string[]>(JsonSerializer.Deserialize<string[]>(empty.Value!)));
        });

        var discarded = await owner.CancelAsync(command);
        Assert.True(discarded);
        var stale = await owner.ConfirmAsync(command, Guid.NewGuid(), null);
        Assert.Equal(NativeMaintenanceStatus.Stale, stale.Status);
        Assert.Empty(stale.VerifiedItems);
        var original = await owner.InspectAsync();
        Assert.Equal(before.Items.Select(item => (item.NativeKey, item.Genre)), original.Items.Select(item => (item.NativeKey, item.Genre)));

        var renewed = await owner.OpenReviewAsync(NativeMaintenanceAction.WriteCatalogTags, [.. expected.Select(row => row.Id)]);
        var receipt = await owner.ConfirmAsync(renewed, Guid.NewGuid(), null);
        Assert.Equal(NativeMaintenanceStatus.Applied, receipt.Status);
        Assert.Equal(expected.Select(track => track.Id), receipt.VerifiedItems);
        Assert.Equal([NativeBulkMaintenanceScenario.OpenWater, NativeBulkMaintenanceScenario.Headland], receipt.VerifiedAlbums);

        var after = await owner.InspectAsync();
        Assert.All(after.Albums.Where(album => album.Title is "Open Water" or "Headland"), album =>
        {
            Assert.Equal(NativeBulkMaintenanceScenario.Genre, album.Genre);
            var canonical = Assert.Single(album.Fields, field => field.Name == "genres");
            Assert.Equal(NativeFieldKind.Json, canonical.Kind);
            Assert.Equal([NativeBulkMaintenanceScenario.Genre], Assert.IsType<string[]>(JsonSerializer.Deserialize<string[]>(canonical.Value!)));
        });
        foreach (var track in expected)
        {
            using var media = TagLib.File.Create(owner.PathOf(track.Path), TagLib.ReadStyle.None);
            Assert.Equal(track.Title, media.Tag.Title);
            Assert.Equal(NativeBulkMaintenanceScenario.Genre, media.Tag.FirstGenre);
            Assert.Equal("retained comment", media.Tag.Comment);
        }
        Assert.Equal(untouched, await owner.HashAsync(NativeBulkMaintenanceScenario.OtherFile));
    }

    [Fact]
    public async Task OnlyFreshCollisionDispositionCanPublishAndOccupiedBytesStayIntact()
    {
        using var owner = await Fixture.OpenAsync(TestContext.Current.CancellationToken);
        var track = NativeBulkMaintenanceScenario.Filtered[0];
        var original = await owner.OpenReviewAsync(NativeMaintenanceAction.Copy, [track.Id]);
        var collision = Assert.Single(original.Collisions);
        var untouched = await owner.HashAsync(collision.Occupied.RelativePath);
        var missingChoice = await owner.ConfirmAsync(original, Guid.NewGuid(), null, []);
        Assert.Equal(NativeMaintenanceStatus.CollisionChanged, missingChoice.Status);
        Assert.Empty(missingChoice.VerifiedItems);
        var unresolved = await owner.ChangeCollisionAsync(original, collision, NativeMaintenanceDisposition.Unresolved);
        Assert.Equal(collision.Revision + 1, Assert.Single(unresolved.Collisions).Revision);
        Assert.Equal(NativeMaintenanceStatus.CollisionChanged, (await owner.ConfirmAsync(original, Guid.NewGuid(), null)).Status);
        Assert.Equal(NativeMaintenanceStatus.CollisionChanged, (await owner.ConfirmAsync(unresolved, Guid.NewGuid(), null)).Status);
        Assert.False(File.Exists(owner.PathOf(NativeBulkMaintenanceScenario.KeepBothNight)));
        var accepted = await owner.ChangeCollisionAsync(unresolved, Assert.Single(unresolved.Collisions), NativeMaintenanceDisposition.KeepBoth);
        Assert.Equal(collision.Revision + 2, Assert.Single(accepted.Collisions).Revision);
        Assert.Equal(NativeMaintenanceStatus.Applied, (await owner.ConfirmAsync(accepted, Guid.NewGuid(), null)).Status);
        Assert.Equal(untouched, await owner.HashAsync(collision.Occupied.RelativePath));
    }

    [Theory]
    [InlineData("source", NativeMaintenanceStatus.Stale)]
    [InlineData("occupied", NativeMaintenanceStatus.CollisionChanged)]
    [InlineData("destination", NativeMaintenanceStatus.CollisionChanged)]
    public async Task NativeOrganizationRejectsChangedExactFileOwners(string changed, NativeMaintenanceStatus rejection)
    {
        using var owner = await Fixture.OpenAsync(TestContext.Current.CancellationToken);
        var track = NativeBulkMaintenanceScenario.Filtered[0];
        var review = await owner.OpenReviewAsync(NativeMaintenanceAction.Move, [track.Id]);
        var changedPath = changed switch
        {
            "source" => track.Path,
            "occupied" => NativeBulkMaintenanceScenario.OccupiedNight,
            "destination" => NativeBulkMaintenanceScenario.KeepBothNight,
            _ => throw new ArgumentOutOfRangeException(nameof(changed))
        };
        File.Copy(owner.PathOf(NativeBulkMaintenanceScenario.OtherFile), owner.PathOf(changedPath), overwrite: true);
        var original = await owner.HashAsync(track.Path);
        var occupied = await owner.HashAsync(NativeBulkMaintenanceScenario.OccupiedNight);
        var replacement = await owner.HashAsync(changedPath);

        var rejected = await owner.ConfirmAsync(review, Guid.NewGuid(), null);
        Assert.Equal(rejection, rejected.Status);
        Assert.Empty(rejected.VerifiedItems);
        Assert.Equal(original, await owner.HashAsync(track.Path));
        Assert.Equal(occupied, await owner.HashAsync(NativeBulkMaintenanceScenario.OccupiedNight));
        Assert.Equal(replacement, await owner.HashAsync(changedPath));
        if (changed != "destination")
            Assert.False(File.Exists(owner.PathOf(NativeBulkMaintenanceScenario.KeepBothNight)));
        var after = await owner.InspectAsync();
        Assert.Equal(track.Path, Assert.Single(after.Items, item => item.NativeKey == review.Items[0].Entity.Before.NativeKey).RelativeAudioPath);
    }

    [Fact]
    public async Task SeparateDeletionConsentBelongsToExactReviewAndSource()
    {
        using var owner = await Fixture.OpenAsync(TestContext.Current.CancellationToken);
        var track = NativeBulkMaintenanceScenario.Filtered[0];
        var other = NativeBulkMaintenanceScenario.Filtered[1];
        var original = await owner.HashAsync(track.Path);
        var expected = await owner.OpenReviewAsync(NativeMaintenanceAction.DeleteAudio, [track.Id]);
        var incorrect = await owner.OpenReviewAsync(NativeMaintenanceAction.DeleteAudio, [other.Id]);
        var consent = (await owner.ApproveAsync(incorrect))!;
        foreach (var substitute in new Guid?[] { null, expected.Version.ReviewId, consent.ConsentId })
        {
            var outcome = await owner.ConfirmAsync(expected, Guid.NewGuid(), substitute);
            Assert.Equal(NativeMaintenanceStatus.SeparateDeletionApprovalRequired, outcome.Status);
            Assert.Empty(outcome.VerifiedItems);
            Assert.Equal(original, await owner.HashAsync(track.Path));
        }
        var exact = (await owner.ApproveAsync(expected))!;
        Assert.Equal(NativeMaintenanceStatus.Applied, (await owner.ConfirmAsync(expected, Guid.NewGuid(), exact.ConsentId)).Status);
        Assert.False(File.Exists(owner.PathOf(track.Path)));
        Assert.True(File.Exists(owner.PathOf(other.Path)));
    }

    private sealed partial class Fixture(DirectoryInfo root, NativeLibraryBinding binding, NativeLibraryLocations paths, Guid origin,
        StockWorker worker, CancellationToken token) : IDisposable
    {
        private LiteDbDesktopPlaylistStore store = null!;
        private NativeMaintenanceHandlers handler = null!;
        private IRequestDispatcher selection = null!;
        private readonly string statePath = Path.Combine(root.FullName, "desktop.db");
        private readonly RequestContext request = new(Guid.NewGuid(), origin);
        private readonly Guid surface = Guid.NewGuid();

        internal static async Task<Fixture> OpenAsync(CancellationToken token)
        {
            var root = Directory.CreateTempSubdirectory("beets-native-maintenance-");
            try
            {
                var music = root.CreateSubdirectory("music").FullName;
                var stage = root.CreateSubdirectory("catalog").FullName;
                var origin = Guid.NewGuid();
                var local = Guid.NewGuid();
                var seed = NativeBulkMaintenanceScenario.Seed();
                var key = new NativeReplicaOperationKey(NativeBulkMaintenanceScenario.Library, Guid.NewGuid(), origin, Guid.NewGuid());
                var paths = new NativeLibraryLocations(Path.Combine(stage, "beets.yaml"), NativeReplicaProvisioning.CatalogPath(stage, key, local), music);
                await File.WriteAllTextAsync(paths.ConfigurationPath, JsonSerializer.Serialize(new
                {
                    directory = music, library = paths.CatalogPath, plugins = Array.Empty<string>(),
                    paths = new Dictionary<string, string> { ["default"] = NativeBulkMaintenanceScenario.EffectiveRule }
                }), token);

                foreach (var (file, blob) in seed.Files)
                    WriteAudio(Path.Combine(music, file), blob, seed.Tracks.Values.FirstOrDefault(row => row.Path == file)?.Title ?? "Occupied");
                var albums = seed.Albums.Values.OrderBy(row => row.NativeKey).Select(row => new NativeReplicaBaselineEntry(row.Id, null,
                    new(NativeEntityKind.Album, row.NativeKey, row.Name, "Aster and the Coast", row.Name, "Aster and the Coast",
                        null, null, row.Genre, 2023, 0, 0, 0, new string('A', 64), [])));
                var items = seed.Tracks.Values.OrderBy(row => row.NativeKey).Select(row => new NativeReplicaBaselineEntry(row.Id, row.AlbumId,
                    new(NativeEntityKind.Item, row.NativeKey, row.Title, row.Id == NativeBulkMaintenanceScenario.OutsideSelection.Id ? "Juniper Line" : "Aster and the Coast", row.Album, "Aster and the Coast",
                        seed.Albums[row.AlbumId].NativeKey, row.Path, seed.Files[row.Path].Genre, 2023, row.Number, 1, 0.01, new string('B', 64), [])));
                var intent = new NativeReplicaProvisioningIntent(1, key, local, new string('A', 64), 0, stage, paths, [.. albums.Concat(items)]);
                var worker = new StockWorker();
                var seeded = await worker.ExecuteAsync(new(NativeWorkerOperation.ProvisionReplicaBaseline, paths,
                    Baseline: new(intent, NativeReplicaProvisioning.ComputeDigest(intent))), token);
                Assert.True(seeded.Status == NativeWorkerStatus.Success, seeded.Code);
                var inspection = await worker.ExecuteAsync(new(NativeWorkerOperation.Inspect, paths), token);
                Assert.True(inspection.Status == NativeWorkerStatus.Success, inspection.Code);
                var binding = new NativeLibraryBinding(Guid.NewGuid(), key.LibraryId, local, paths.ConfigurationPath, paths.CatalogPath,
                    paths.MusicRoot, inspection.Inspection!.Capabilities.CapabilityDigest, null, 1);
                var fixture = new Fixture(root, binding, paths, origin, worker, token);
                try
                {
                    fixture.store = LiteDbDesktopPlaylistStore.Open(fixture.statePath, allowCreate: true);
                    var bindingStore = (INativeLibraryBindingStore)fixture.store;
                    Read(await bindingStore.SaveNativeLibraryBindingAsync(binding, 0, token));
                    var keys = seeded.Baseline!.Records.Select(row => new NativeEntityKeyUpdate(new(key.LibraryId, row.Kind,
                        row.StableEntityId, local, row.NativeKey, 1, row.IdentityDigest), null)).ToImmutableArray();
                    Read(await bindingStore.SaveNativeEntityKeysAsync(binding.ProfileId, binding.Revision, keys, token));
                    await fixture.ReopenAsync();
                    return fixture;
                }
                catch
                {
                    fixture.Dispose();
                    throw;
                }
            }
            catch
            {
                if (root.Exists)
                    root.Delete(true);
                throw;
            }
        }

        internal async Task ReopenAsync()
        {
            store?.Dispose();
            store = LiteDbDesktopPlaylistStore.Open(statePath, allowCreate: true);
            var journal = new NativeMaintenanceReviewStore(store);
            var scope = new LibraryBatchScope(binding.LibraryId, origin);
            batches = new LibraryBatchHandlers(scope, store, new StandaloneLibraryBatchPublisher(store));
            var effects = new NativeMaintenanceEffects(store, worker, journal, new NativeLocalAudioFileOwner(), NullLogger<NativeMaintenanceEffects>.Instance);
            var reader = new LiteDbCatalogReader(store, binding.LibraryId, paths.MusicRoot, static () => false, batchScope: scope);
            var native = new NativeWorkspaceCatalog(store, worker);
            reader.ActivateNativeCatalog(Read(await native.ReadAsync(binding, token, allowNewMappings: false)));
            var reads = new NativeLibraryReadHandlers(worker, reader, reader);
            selection = new RequestDispatcher.Builder()
                .RegisterQuery<OpenNativeMusicGrid, MusicGridResult>(reads)
                .RegisterQuery<ResolveMusicGridSelection, MusicGridSelection>(reader)
                .Build(typeof(OpenNativeMusicGrid), typeof(ResolveMusicGridSelection));
            handler = new(reader, selection, journal, effects, batches);
            batches.UseNativeManagement(new NativeManagementBatchPublication(new UnexpectedImportBatchOwner(), maintenance: handler));
        }

        internal async Task<NativeCatalogInspection> InspectAsync()
        {
            var response = await worker.ExecuteAsync(new(NativeWorkerOperation.Inspect, paths), token);
            Assert.True(response.Status == NativeWorkerStatus.Success, response.Code);
            return Assert.IsType<NativeCatalogInspection>(response.Inspection);
        }

        internal async Task<NativeMaintenanceReview> OpenReviewAsync(NativeMaintenanceAction action, ImmutableArray<Guid> tracks)
        {
            var fullResult = tracks.Length > 1;
            var requestGrid = new OpenNativeMusicGrid(surface, NativeCatalogScope.FromBinding(binding), NativeEntityKind.Item,
                ["artist:=Aster and the Coast", "id+"], InitialCount: 2);
            var grid = Read(await selection.QueryAsync(requestGrid, request, token));
            Assert.Equal(NativeBulkMaintenanceScenario.Filtered.Length, grid.Count);
            Assert.Equal(2, grid.Initial.Rows.Length);
            var resolve = new ResolveMusicGridSelection(surface, grid.ResultId, fullResult ? [] : [.. tracks.Select(track => new MusicGridRowKey(track))], [])
                { EntireResult = fullResult };
            var fields = action == NativeMaintenanceAction.WriteCatalogTags
                ? new NativeMaintenanceFieldChange[] { new(NativeEntityKind.Album, new("genre", NativeFieldKind.Text, NativeBulkMaintenanceScenario.Genre)) } : [];
            var repoint = action == NativeMaintenanceAction.Repoint
                ? new NativeRepointDestination[] { new(Assert.Single(tracks), NativeBulkMaintenanceScenario.OccupiedNight) } : [];
            return Read(await handler.HandleAsync(new OpenNativeMaintenanceReview(resolve, action, [.. fields], [.. repoint]), Context(), token));
        }

        internal async Task<NativeDeletionConsent?> ApproveAsync(NativeMaintenanceReview review) =>
            Read(await handler.HandleAsync(new ApproveNativeAudioDeletion(review.Version), Context(), token));

        internal async Task<NativeMaintenanceResult> ConfirmAsync(NativeMaintenanceReview review, Guid operationId, Guid? consent,
            ImmutableArray<NativeMaintenanceCollisionApproval> choices = default) =>
            Read(await DeliverConfirmationAsync(review, operationId, consent, choices));

        internal Task<Outcome<NativeMaintenanceResult>> DeliverConfirmationAsync(NativeMaintenanceReview review, Guid operationId, Guid? consent,
            ImmutableArray<NativeMaintenanceCollisionApproval> choices = default) =>
            handler.HandleAsync(new ConfirmNativeMaintenance(review.Version, review.Action, consent, choices.IsDefault
                ? [.. review.Collisions.Select(collision => new NativeMaintenanceCollisionApproval(collision.ItemId, collision.Disposition, collision.Revision))]
                : choices), Context(operationId), token);

        internal async Task<NativeMaintenanceResult> ResumeAsync(Guid reviewId) =>
            Read(await handler.HandleAsync(new ResumeNativeMaintenance(reviewId), Context(), token));

        internal void DropNextCatalogReply() => worker.DropNextApplyReply = true;

        internal IReadOnlyList<Guid> RecoveredNativeOperations => worker.Recovered;

        internal async Task<NativeMaintenanceReview> ChangeCollisionAsync(NativeMaintenanceReview review, NativeMaintenanceCollision collision,
            NativeMaintenanceDisposition decision) =>
            Read(await handler.HandleAsync(new ResolveNativeMaintenanceCollision(review.Version, collision.ItemId, collision.Revision, decision), Context(), token));

        internal async Task<bool> CancelAsync(NativeMaintenanceReview review) =>
            Read(await handler.HandleAsync(new CancelNativeMaintenanceReview(review.Version), Context(), token));

        internal string PathOf(string relative) => Path.Combine(paths.MusicRoot, relative);

        internal async Task<string> HashAsync(string relative) =>
            Convert.ToHexString(SHA256.HashData(await File.ReadAllBytesAsync(PathOf(relative), token)));

        private CommandContext Context(Guid? operationId = null) => new(request, operationId ?? Guid.NewGuid());

        public void Dispose()
        {
            store?.Dispose();
            root.Delete(recursive: true);
        }
    }

    private sealed class StockWorker : INativeLibraryWorker
    {
        internal bool DropNextApplyReply { get; set; }
        internal List<Guid> Recovered { get; } = [];
        private Guid? droppedOperation;

        public async Task<NativeWorkerReply> ExecuteAsync(NativeWorkerRequest request, CancellationToken cancellationToken)
        {
            var reply = await NativeCatalogRemovalIntegrationTests.RunAsync(request, cancellationToken);
            if (request.Operation != NativeWorkerOperation.ApplyMaintenance || reply.Status != NativeWorkerStatus.Success)
                return reply;
            var operation = request.Maintenance!.OperationId;
            if (DropNextApplyReply)
            {
                DropNextApplyReply = false;
                droppedOperation = operation;
                return new(NativeWorkerStatus.Pending, "fixture-native-reply-lost");
            }
            if (operation == droppedOperation)
                Recovered.Add(operation);
            return reply;
        }
    }

    private static T Read<T>(Outcome<T> outcome)
    {
        Assert.True(outcome is Outcome<T>.Success, outcome is Outcome<T>.Invalid invalid ? string.Join(", ", invalid.Issues.Select(issue => issue.Code)) : outcome.ToString());
        return ((Outcome<T>.Success)outcome).Value;
    }

    private static void WriteAudio(string path, ReviewedNativeFile blob, string title)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, Convert.FromBase64String(ValidFlac));
        using var file = TagLib.File.Create(path, TagLib.ReadStyle.None);
        file.Tag.Title = title;
        file.Tag.Genres = [blob.Genre];
        file.Tag.Comment = "retained comment";
        file.Tag.Performers = ["Aster and the Coast"];
        file.Save();
    }

    private const string ValidFlac = "ZkxhQwAAACIQABAAAAAxAAAxCsRA8AAAACC85CMGj9f07z/+v4tIECbjhAAAKCAAAAByZWZlcmVuY2UgbGliRkxBQyAxLjUuMCAyMDI1MDIxMQAAAAD/+GkIAB9AEYLTbmrujKjC4PxLLRoOoiCkL8e7+ISjCTJmoSoK6ti9MOyzSNi4AGDR";
}
