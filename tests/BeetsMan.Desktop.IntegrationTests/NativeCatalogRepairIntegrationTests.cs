using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Host.Contracts.V1;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Binds the approved same-catalog repair cases to stock beets, the Desktop CQRS routes, and the owning LiteDB.</summary>
/// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-startup-experience, ac-native-readonly-open and TEST-NATIVELIBRARY-001#ac-mock-then-bind.</remarks>
[Trait("Category", "NativeDesktop")]
public sealed partial class NativeCatalogRepairIntegrationTests
{
    /// <summary>Commits a positive repair only after review and reopens the unchanged owner and historic migration receipt.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-startup-experience preserves exact owner identity and keeps repair read-only even with a verified past removal.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SameOwnerRelocationChangesOnlyItsCatalogPathAndBindingRevision(bool verifiedRetirement)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new Fixture();
        await fixture.SeedAsync(verifiedRetirement, token);
        var before = fixture.Digests();
        NativeLibraryBinding repaired;
        using (var store = LiteDbDesktopPlaylistStore.Open(fixture.AppStore, false))
        using (var configuration = fixture.Configure(store, out var reader))
        {
            var initial = Assert.IsType<Outcome<NativeLibraryActivation>.DependencyFailure>(await configuration.OpenAsync(token));
            Assert.Equal("native-catalog-unavailable", initial.Code);
            var routes = Routes(configuration);
            var repair = Accepted(await routes.SendAsync(new PreviewNativeCatalogRepair(fixture.Paths.CatalogPath), fixture.Command(), token));
            Assert.Equal(fixture.Original, repair.Current);
            Assert.Equal(fixture.Paths, repair.Locations);
            Assert.Equal((verifiedRetirement ? 1 : 2, 1), (repair.VerifiedItems, repair.VerifiedAlbums));
            Assert.Equal(fixture.Original, await fixture.ReadBindingAsync(store, token));
            Assert.Null(reader.ActiveNativeLocalCatalogId);

            repaired = Accepted(await routes.SendAsync(new CommitNativeCatalogRepair(repair.ReviewId), fixture.Command(), token));
            Assert.Equal(fixture.Original with { CatalogPath = fixture.Paths.CatalogPath, Revision = fixture.Original.Revision + 1 }, repaired);
            Assert.Equal(repaired, Accepted(await routes.SendAsync(new CommitNativeCatalogRepair(repair.ReviewId), fixture.Command(), token)));
            Assert.Null(reader.ActiveNativeLocalCatalogId);
        }

        using (var reopened = LiteDbDesktopPlaylistStore.Open(fixture.AppStore, false))
        using (var configuration = fixture.Configure(reopened, out var reader))
        {
            var active = Accepted(await configuration.OpenAsync(token));
            Assert.True(active.Active);
            Assert.False(active.RequiresMigration);
            Assert.Equal(repaired, active.Binding);
            Assert.Equal(fixture.Original.LocalCatalogId, reader.ActiveNativeLocalCatalogId);
            Assert.Equal((verifiedRetirement ? 1 : 2, 1), (active.ItemCount, active.AlbumCount));
            var mappings = Accepted(await ((INativeLibraryBindingStore)reopened).ReadNativeEntityKeysAsync(repaired.LibraryId,
                repaired.LocalCatalogId, token));
            Assert.Equal(fixture.Reservations.AsEnumerable(), mappings.AsEnumerable());
            var historic = Assert.IsType<NativeReferenceMigrationReceipt>(Accepted(
                await reopened.ReadNativeReferenceMigrationReceiptAsync(repaired.ProfileId, repaired.MigrationReviewId!.Value, token)));
            Assert.Equal((fixture.Migration.ReviewDigest, fixture.Migration.BindingRevision, fixture.Migration.Review.Scope),
                (historic.ReviewDigest, historic.BindingRevision, historic.Review.Scope));
        }
        Assert.False(File.Exists(fixture.Original.CatalogPath));
        Assert.Equal(before, fixture.Digests());
    }

    /// <summary>Rejects coinciding numeric keys from another catalog where beets reports a different creation identity.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract requires positive independent evidence before constructing a repair review.</remarks>
    [Fact]
    public async Task ReusedNumericKeyFromAnotherCatalogDoesNotAuthorizeRepair()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new Fixture();
        await fixture.SeedAsync(retired: false, token);
        var foreign = await fixture.CreateForeignAsync(token);
        var before = fixture.Digests();
        using var store = LiteDbDesktopPlaylistStore.Open(fixture.AppStore, false);
        using var configuration = fixture.Configure(store, out _);
        var denied = Assert.IsType<Outcome<NativeCatalogRepairReview>.Conflict>(
            await Routes(configuration).SendAsync(new PreviewNativeCatalogRepair(foreign), fixture.Command(), token));
        Assert.Equal("native-catalog-repair-identity-unverified", denied.Code);
        Assert.Equal(fixture.Original, await fixture.ReadBindingAsync(store, token));
        Assert.Equal(before, fixture.Digests());
    }

    /// <summary>Refuses a reviewed reattachment if the original file returns during review or an owning reservation advances.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories compares both native availability and exact owning mapping revisions before commit.</remarks>
    [Theory]
    [InlineData(false, "native-catalog-repair-stale")]
    [InlineData(true, "native-catalog-repair-original-available")]
    public async Task CommitRechecksOldAvailabilityAndExactMappingSnapshot(bool oldReturns, string reason)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new Fixture();
        await fixture.SeedAsync(retired: false, token);
        using var store = LiteDbDesktopPlaylistStore.Open(fixture.AppStore, false);
        using var configuration = fixture.Configure(store, out _);
        var routes = Routes(configuration);
        var review = Accepted(await routes.SendAsync(new PreviewNativeCatalogRepair(fixture.Paths.CatalogPath), fixture.Command(), token));
        if (oldReturns)
            File.Copy(fixture.Paths.CatalogPath, fixture.Original.CatalogPath);
        else
        {
            var mapping = fixture.Reservations.First(key => key.EntityKind == NativeEntityKind.Item);
            var advanced = mapping with { LastObservedRevision = mapping.LastObservedRevision + 1 };
            _ = Accepted(await ((INativeLibraryBindingStore)store).SaveNativeEntityKeysAsync(fixture.Original.ProfileId,
                fixture.Original.Revision, [new(advanced, mapping.LastObservedRevision)], token));
        }
        var before = fixture.Digests();
        var denied = Assert.IsType<Outcome<NativeLibraryBinding>.Conflict>(await routes.SendAsync(
            new CommitNativeCatalogRepair(review.ReviewId), fixture.Command(), token));
        Assert.Equal(reason, denied.Code);
        Assert.Equal(fixture.Original, await fixture.ReadBindingAsync(store, token));
        Assert.Equal(before, fixture.Digests());
    }

    private static IRequestDispatcher Routes(NativeDesktopConfiguration configuration)
    {
        var builder = new RequestDispatcher.Builder();
        configuration.Register(builder);
        return builder.Build();
    }

    private static T Accepted<T>(Outcome<T> outcome)
    {
        Assert.True(outcome is Outcome<T>.Success, $"Expected the repair owner to accept the request. Received {outcome}.");
        return ((Outcome<T>.Success)outcome).Value;
    }

    /// <summary>Owns only the disposable test paths and routes native observations through the real Desktop worker.</summary>
    private sealed partial class Fixture : IDisposable, INativeLibraryWorker
    {
        private readonly DirectoryInfo scratch = Directory.CreateTempSubdirectory("beets-native-catalog-repair-");
        private readonly Guid profile = Guid.NewGuid();
        private readonly Guid library = Guid.NewGuid();
        private readonly Guid local = Guid.NewGuid();
        private readonly Guid origin = Guid.NewGuid();
        private readonly Guid albumId = Guid.NewGuid();
        private readonly Guid firstId = Guid.Parse("00000000-0000-0000-0000-000000000001");
        private readonly Guid secondId = Guid.Parse("00000000-0000-0000-0000-000000000002");
        private readonly Guid agreement = Guid.NewGuid();
        private int repairNativeWrites;
        internal NativeLibraryLocations Paths { get; private set; } = null!;
        internal NativeLibraryBinding Original { get; private set; } = null!;
        internal NativeReferenceMigrationReceipt Migration { get; private set; } = null!;
        internal ImmutableArray<NativeEntityKey> Reservations { get; private set; }
        internal string AppStore => Path.Combine(scratch.FullName, "desktop.db");

        /// <summary>Creates stock synthetic records and captures the exact mapped owner and any real verified retirement.</summary>
        /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-native-readonly-open keeps file provenance separate from app-owned reservations and migration.</remarks>
        internal async Task SeedAsync(bool retired, CancellationToken token, bool brokenConfiguration = false)
        {
            var root = scratch.CreateSubdirectory("music").FullName;
            await File.WriteAllBytesAsync(Path.Combine(root, "first.flac"), [1, 4, 9], token);
            await File.WriteAllBytesAsync(Path.Combine(root, "second.flac"), [2, 8, 18], token);
            var original = Path.Combine(scratch.FullName, "unavailable.db");
            var config = Path.Combine(scratch.FullName, "beets.yaml");
            await File.WriteAllTextAsync(config, JsonSerializer.Serialize(new { directory = root, library = original, plugins = Array.Empty<string>() }), token);
            var key = new NativeReplicaOperationKey(library, agreement, origin, Guid.NewGuid());
            Paths = await StageAsync(scratch.CreateSubdirectory("relocated").FullName, config, root, key, "1700000000", token);
            var initial = await InspectAsync(Paths, token);
            var knownAlbum = Assert.Single(initial.Albums);
            var first = Assert.Single(initial.Items, item => item.Title == "First");
            var second = Assert.Single(initial.Items, item => item.Title == "Second");
            using var store = LiteDbDesktopPlaylistStore.Open(AppStore, true);
            var repository = (INativeLibraryBindingStore)store;
            var binding = Accepted(await repository.SaveNativeLibraryBindingAsync(new(profile, library, local, config, brokenConfiguration ? Paths.CatalogPath : original, root,
                initial.Capabilities.CapabilityDigest, null, 0), 0, token));
            _ = Accepted(await repository.SaveNativeEntityKeysAsync(profile, binding.Revision,
                [new(Map(knownAlbum, albumId), null), new(Map(first, firstId), null), new(Map(second, secondId), null)], token));
            Migration = Accepted(await store.CompleteEmptyNativeReferenceMigrationAsync(Scope(store), token));
            Original = await ReadBindingAsync(store, token);
            if (retired)
                await RetireAsync(store, key, first, token);
            Reservations = Accepted(await repository.ReadNativeEntityKeysAsync(library, local, token));
            if (brokenConfiguration)
                await File.WriteAllTextAsync(config, "directory: [\n", token);
        }

        /// <summary>Stages a second catalog with the same stock key allocation but a distinct immutable creation timestamp.</summary>
        /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract exercises actual stock numeric-key reuse independently of editable values.</remarks>
        internal async Task<string> CreateForeignAsync(CancellationToken token)
        {
            var key = new NativeReplicaOperationKey(library, agreement, origin, Guid.NewGuid());
            var location = await StageAsync(scratch.CreateSubdirectory("foreign").FullName, Paths.ConfigurationPath,
                Paths.MusicRoot, key, "1700000099", token);
            var observed = await InspectAsync(location, token);
            var first = Assert.Single(observed.Items, item => item.Title == "First");
            var expected = Assert.Single(Reservations, row => row.StableEntityId == firstId);
            Assert.Equal(expected.NativeKey, first.NativeKey);
            Assert.NotEqual(expected.NativeIdentityDigest, first.IdentityDigest);
            return location.CatalogPath;
        }

        /// <summary>Executes the real stock catalog-only removal and commits its actually attributed readback in the owning journal.</summary>
        /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation distinguishes an exact retirement from mere absence.</remarks>
        private async Task RetireAsync(LiteDbDesktopPlaylistStore store, NativeReplicaOperationKey key, NativeEntityRecord first,
            CancellationToken token)
        {
            var intent = new NativeApplyIntent(1, key with { OperationId = Guid.NewGuid() }, local, NativeEntityKind.Item,
                firstId, first, null, null, 1);
            var approval = new NativeApprovedOperation(intent, NativeApprovalDigest.Compute(intent));
            Assert.Equal(NativeApplyState.Prepared, Accepted(await store.PrepareNativeApplyAsync(approval, token)).State);
            var reply = await NativeCatalogRemovalIntegrationTests.RunAsync(new(NativeWorkerOperation.Apply, Paths, approval), token);
            Assert.True(reply.Status == NativeWorkerStatus.Success, reply.Code);
            var readback = Assert.IsType<NativeMutationReadback>(reply.Mutation);
            Assert.True(readback.WasRemoved);
            Assert.Equal(intent.Key, readback.OwningOperation);
            var checkpoint = new NativeApplyCheckpoint(NativeApplyRoute.RegisteredHost, origin, null, 0, 1);
            Assert.Equal(NativeApplyState.Applied, Accepted(await store.CommitNativeApplyAsync(
                new(intent.Key, approval.ApprovedIntentDigest, readback), checkpoint, token)).State);
        }

        /// <summary>Provisions a real stock fixture at its final path without moving a catalog or altering the declared configuration.</summary>
        /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-native-readonly-open separates synthetic fixture creation from the read-only repair requests.</remarks>
        private async Task<NativeLibraryLocations> StageAsync(string stage, string config, string root, NativeReplicaOperationKey key,
            string added, CancellationToken token)
        {
            var locations = new NativeLibraryLocations(config, NativeReplicaProvisioning.CatalogPath(stage, key, local), root);
            var baseline = new NativeReplicaProvisioningIntent(1, key, local, new string('A', 64), 0, stage, locations,
            [
                new(albumId, null, new(NativeEntityKind.Album, 21, "Fixture album", "Artist", "Fixture album", "Artist",
                    null, null, "Rock", 2026, 0, 0, 0, new string('B', 64), [])),
                new(firstId, albumId, new(NativeEntityKind.Item, 31, "First", "Artist", "Fixture album", "Artist", 21,
                    "first.flac", "Rock", 2026, 1, 1, 12, new string('B', 64), [new("added", NativeFieldKind.Decimal, added)])),
                new(secondId, null, new(NativeEntityKind.Item, 32, "Second", "Artist", "", "", null,
                    "second.flac", "Rock", 2026, 1, 1, 10, new string('B', 64), []))
            ]);
            var result = await NativeCatalogRemovalIntegrationTests.RunAsync(new(NativeWorkerOperation.ProvisionReplicaBaseline,
                locations, Baseline: new(baseline, NativeReplicaProvisioning.ComputeDigest(baseline))), token);
            Assert.True(result.Status == NativeWorkerStatus.Success, result.Code);
            return locations;
        }

        internal async Task<NativeLibraryBinding> ReadBindingAsync(LiteDbDesktopPlaylistStore store, CancellationToken token) =>
            Assert.IsType<NativeLibraryBinding>(Accepted(await ((INativeLibraryBindingStore)store).ReadNativeLibraryBindingAsync(profile, token)));

        internal NativeDesktopConfiguration Configure(LiteDbDesktopPlaylistStore store, out LiteDbCatalogReader reader)
        {
            reader = new(store, library, Paths.MusicRoot, () => false);
            return new(Scope(store), store, this, reader, origin);
        }

        internal CommandContext Command() => new(new(Guid.NewGuid(), origin), Guid.NewGuid());
        private NativeReferenceMigrationScope Scope(LiteDbDesktopPlaylistStore store) => new(profile, library, store.StoreId, Paths.MusicRoot);

        private NativeEntityKey Map(NativeEntityRecord record, Guid stable) =>
            new(library, record.Kind, stable, local, record.NativeKey, 1, record.IdentityDigest);

        private static async Task<NativeCatalogInspection> InspectAsync(NativeLibraryLocations paths, CancellationToken token)
        {
            var read = await NativeCatalogRemovalIntegrationTests.RunAsync(new(NativeWorkerOperation.Inspect, paths), token);
            Assert.True(read.Status == NativeWorkerStatus.Success, read.Code);
            return Assert.IsType<NativeCatalogInspection>(read.Inspection);
        }

        public Task<NativeWorkerReply> ExecuteAsync(NativeWorkerRequest request, CancellationToken cancellationToken)
        {
            if (request.Operation != NativeWorkerOperation.Inspect)
                repairNativeWrites++;
            Assert.Equal(NativeWorkerOperation.Inspect, request.Operation);
            return NativeCatalogRemovalIntegrationTests.RunAsync(request, cancellationToken);
        }

        internal string[] Digests() => [.. new[] { Paths.CatalogPath, Paths.ConfigurationPath, Path.Combine(Paths.MusicRoot, "first.flac"),
            Path.Combine(Paths.MusicRoot, "second.flac") }.Select(path => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))))];

        public void Dispose() => scratch.Delete(recursive: true);
    }
}
