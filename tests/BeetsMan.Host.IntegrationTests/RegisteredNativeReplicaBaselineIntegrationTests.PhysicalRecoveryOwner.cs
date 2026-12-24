using BeetsMan.Host.Adapters.Persistence;
using BeetsMan.Host.Application;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Host.Tests;
using LiteDB;
using Xunit;
using static BeetsMan.Testing.RegisteredHostNativeRecoveryAssertions;

namespace BeetsMan.Host.IntegrationTests;

public sealed partial class RegisteredNativeReplicaBaselineIntegrationTests
{
    /// <summary>Reopens one real prepared Host edit with a cloned catalog, then with its original physical owner.</summary>
    /// <remarks>2026-12-06: TEST-LIBRARYREPLICA-001#ac-mock-then-bind verifies actual worker requests, unchanged proof and checked publication.</remarks>
    [Theory]
    [Trait("Category", "NativeDesktop")]
    [InlineData("catalog")]
    [InlineData("all locations")]
    [InlineData("legacy")]
    public async Task RegisteredPreparedNativeEditRetriesOnlyOnOriginalPhysicalOwner(string changed)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(90));
        var token = deadline.Token;
        var folder = Directory.CreateTempSubdirectory("beets-host-physical-recovery-");
        try
        {
            var files = Prepare(folder.FullName);
            var stock = new StockRepointOwner();
            var original = await SeedRepointHostAsync(folder.FullName, files.Database, files.Locations.MusicRoot, stock, token);
            var operation = Guid.NewGuid();
            var key = new NativeReplicaOperationKey(Library, Agreement, Desktop, operation);
            var remote = RegisteredDesktopFiles.Create(folder.FullName, Desktop);
            var interrupted = new ObservedPreparedHostWorker(stock, pauseFirstApply: true);
            var prepared = await PrepareHostRecoveryAsync(files.Database, files.Stage, original, remote, interrupted, operation, token);
            Assert.Equal(NativeApplyState.Prepared, prepared.Journal.State);
            var digest = prepared.Journal.Approval.ApprovedIntentDigest;
            var expectedOwner = Physical(original);
            var legacy = changed == "legacy";
            var allLocations = changed == "all locations";
            var clone = await ClonePreparedOwnerAsync(folder, original, allLocations, token);
            var pinned = await stock.InspectAsync(original, token);
            var copied = await stock.InspectAsync(clone, token);
            Assert.Equal(CatalogIdentity(pinned), CatalogIdentity(copied));
            if (!allLocations)
            {
                Assert.True(NativeMetadataReplicaValues.SameEditableValues(Assert.Single(pinned.Albums), Assert.Single(copied.Albums)));
                Assert.True(NativeMetadataReplicaValues.SameEditableValues(Assert.Single(pinned.Items), Assert.Single(copied.Items)));
            }
            var originalBytes = Sha(original.CatalogPath);
            var originalConfig = Sha(original.ConfigurationPath);
            var originalMedia = (await stock.ObserveAsync(original, token)).MediaHashes;
            var clonedBytes = Sha(clone.CatalogPath);

            if (legacy)
                RemovePhysicalOwnerPin(files.Database, key);
            var changedWorker = new PhysicalRecoveryWorker(new StockRepointOwner());
            using (var reopened = LiteDbHostPlaylistStore.Open(files.Database, false, new Clock()))
            {
                var wrongOwner = new HostRegisteredNativeEdits(Library, clone, changedWorker, reopened);
                Assert.Equal(new RegisteredNativeRecoveryPass(Completed: 0, Held: 1, Retry: 0),
                    Result(await wrongOwner.RecoverPreparedAsync(token)));
                var rejected = await wrongOwner.SubmitAsync(Library, new(Library, Desktop), prepared.Source, token);
                Assert.True(rejected is HostOutcome<RegisteredNativeEditReceipt>.Rejected { Conflict: true }, rejected.ToString());
            }
            HoldsOriginalPhysicalOwner(ReadPhysicalRecovery(files.Database, key, changedWorker), legacy ? null : expectedOwner, digest, 43);
            Assert.Equal(originalBytes, Sha(original.CatalogPath));
            Assert.Equal(clonedBytes, Sha(clone.CatalogPath));

            var restored = new PhysicalRecoveryWorker(new StockRepointOwner());
            using (var reopened = LiteDbHostPlaylistStore.Open(files.Database, false, new Clock()))
            {
                var originalOwner = new HostRegisteredNativeEdits(Library, original, restored, reopened);
                var expectedPass = new RegisteredNativeRecoveryPass(Completed: legacy ? 0 : 1, Held: legacy ? 1 : 0, Retry: 0);
                Assert.Equal(expectedPass, Result(await originalOwner.RecoverPreparedAsync(token)));
                Assert.Equal(0, Result(await originalOwner.RecoverPreparedAsync(token)).Completed);
            }

            var after = ReadPhysicalRecovery(files.Database, key, restored);
            if (legacy)
                HoldsOriginalPhysicalOwner(after, null, digest, 43);
            else
                ReplaysOnRestoredPhysicalOwner(after, expectedOwner, digest, 43);
            Assert.Equal(legacy ? "Before" : RecoveredHostTitle, Assert.Single((await stock.InspectAsync(original, token)).Items).Title);
            Assert.Equal("Before", Assert.Single((await stock.InspectAsync(clone, token)).Items).Title);
            Assert.Equal(clonedBytes, Sha(clone.CatalogPath));
            Assert.Equal(originalConfig, Sha(original.ConfigurationPath));
            Assert.Equal(originalMedia, (await stock.ObserveAsync(original, token)).MediaHashes);
        }
        finally { folder.Delete(recursive: true); }
    }

    private static PhysicalOwner Physical(NativeLibraryLocations owner) => new(owner.ConfigurationPath, owner.CatalogPath, owner.MusicRoot);

    private static (long Key, string Identity, string Title)[] CatalogIdentity(NativeCatalogInspection records) =>
        [.. records.Albums.Concat(records.Items).Select(row => (row.NativeKey, row.IdentityDigest, row.Title))];

    private static async Task<NativeLibraryLocations> ClonePreparedOwnerAsync(DirectoryInfo folder, NativeLibraryLocations original,
        bool allLocations, CancellationToken token)
    {
        var directory = folder.CreateSubdirectory("clone");
        var archive = Path.Combine(directory.FullName, "library.db");
        File.Copy(original.CatalogPath, archive);
        if (!allLocations)
            return original with { CatalogPath = archive };

        var music = directory.CreateSubdirectory("music").FullName;
        var clone = new NativeLibraryLocations(Path.Combine(directory.FullName, "beets.yaml"), archive, music);
        foreach (var audio in Directory.EnumerateFiles(original.MusicRoot, "*", SearchOption.AllDirectories))
        {
            var path = Path.Combine(music, Path.GetRelativePath(original.MusicRoot, audio));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.Copy(audio, path);
        }
        await WriteRepointConfigAsync(clone, "host/$track", token);
        return clone;
    }

    private static void RemovePhysicalOwnerPin(string database, NativeReplicaOperationKey key)
    {
        using var store = new LiteDatabase(database);
        var journal = store.GetCollection<BsonDocument>("native_apply_journal");
        var row = RegisteredPhysicalRecoveryRow(journal, key);
        Assert.True(row["RegisteredNativeEditProof"].AsDocument.Remove("PhysicalOwner"));
        Assert.True(journal.Update(row));
    }

    private static PhysicalRecovery ReadPhysicalRecovery(string database, NativeReplicaOperationKey key, PhysicalRecoveryWorker worker)
    {
        using var store = new LiteDatabase(database);
        var row = RegisteredPhysicalRecoveryRow(store.GetCollection<BsonDocument>("native_apply_journal"), key);
        var proof = row["RegisteredNativeEditProof"]["PhysicalOwner"];
        var saved = proof.IsDocument ? new PhysicalOwner(proof["ConfigurationPath"].AsString,
            proof["CatalogPath"].AsString, proof["MusicRoot"].AsString) : null;
        var head = store.GetCollection<BsonDocument>("revision_heads").FindById(key.LibraryId)["CurrentRevision"].AsInt64;
        var receipts = store.GetCollection<BsonDocument>("operation_receipts").FindAll()
            .Count(receipt => receipt["OperationId"].IsGuid && receipt["OperationId"].AsGuid == key.OperationId);
        return new(saved, row["ApprovedIntentDigest"].AsString, row["State"].AsString == nameof(NativeApplyState.Prepared),
            [.. worker.Owners], worker.Effects, head, receipts);
    }

    private static BsonDocument RegisteredPhysicalRecoveryRow(ILiteCollection<BsonDocument> journal, NativeReplicaOperationKey key) =>
        Assert.Single(journal.FindAll(), row => row["OperationId"].IsGuid && row["OperationId"].AsGuid == key.OperationId);

    private sealed class PhysicalRecoveryWorker(StockRepointOwner owner) : INativeLibraryWorker
    {
        internal List<PhysicalOwner> Owners { get; } = [];
        internal int Effects { get; private set; }

        public async Task<NativeWorkerReply> ExecuteAsync(NativeWorkerRequest request, CancellationToken token)
        {
            Owners.Add(Physical(request.Locations));
            var result = await owner.ExecuteAsync(request, token);
            if (request.Operation == NativeWorkerOperation.Apply && result.Status == NativeWorkerStatus.Success)
                Effects++;
            return result;
        }
    }
}
