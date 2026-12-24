using System.Security.Cryptography;
using System.Text.Json;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.NativeManagement;
using LiteDB;
using Xunit;

namespace BeetsMan.Host.IntegrationTests;

public sealed partial class LiteDbC4EntityParityTests
{
    private const string NativeManagementReviewSymbol = "desktopNativeManagementReview";

    /// <summary>Includes the exact desktop-owned native workflow collection in the strict role-specific inventory.</summary>
    /// <remarks>2026-12-13: TR-NATIVELIBRARY-ARCH-001#ac-contract and TEST-RECORDS-002 bind the Task 3 owner without changing the earlier native replica projection.</remarks>
    private static (string Role, string Collection) ReadNativeManagementReviewInventory()
    {
        var model = Read(Prefix + "Slice003Model");
        var entity = Assert.Single(Entities.Matches(model), match => string.Equals(match.Groups[1].Value, NativeManagementReviewSymbol, StringComparison.Ordinal));
        var role = entity.Groups[2].Value;
        var collection = entity.Groups[3].Value;
        var shape = entity.Groups[4].Value;
        Assert.Equal(("Desktop", "native_management_reviews"), (role, collection));
        Assert.StartsWith("_id: (LibraryId, LocalCatalogId, OriginInstanceId, AgreementId, Workflow, ReviewId).", shape, StringComparison.Ordinal);
        using var inventory = JsonDocument.Parse(Read(Prefix + "Slice003Inventory"));
        var row = Assert.Single(inventory.RootElement.EnumerateArray(), item => string.Equals(item.GetProperty("symbol").GetString(), NativeManagementReviewSymbol, StringComparison.Ordinal));
        Assert.Equal(role, row.GetProperty("role").GetString());
        Assert.Equal(collection, row.GetProperty("collection").GetString());
        Assert.Equal(shape, row.GetProperty("documentShape").GetString());

        var expected = new (string Target, string Meaning)[]
        {
            ("desktopNativeBinding", "Exact local catalog and binding revision select the authorized owner"),
            ("desktopBatchEntry", "The original operation and batch identify the private staged review"),
            ("desktopNativeOutbox", "Verified committed catalog effects retain the original operation lineage")
        };
        var edges = Relationships.Matches(model).Where(match => string.Equals(match.Groups[1].Value, NativeManagementReviewSymbol, StringComparison.Ordinal))
            .Select(match => (match.Groups[2].Value, match.Groups[3].Value));
        Assert.Equal(expected, edges);
        Assert.Equal(expected, row.GetProperty("relationships").EnumerateArray().Select(edge =>
            (edge.GetProperty("to").GetString()!, edge.GetProperty("meaning").GetString()!)));
        return (role, collection);
    }

    /// <summary>Compares the owning repository's exact private address, nullable scope and binary fields with raw BSON.</summary>
    /// <remarks>2026-12-13: TR-NATIVELIBRARY-ARCH-001#ac-contract verifies both standalone and agreement-scoped records using an independent database reader.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeManagementReviewMatchesDocumentedPrivateDesktopOwner(bool enrolled)
    {
        var (_, collection) = ReadNativeManagementReviewInventory();
        var token = TestContext.Current.CancellationToken;
        using var folder = new ScopedNativeManagementReviewFolder();
        var databasePath = Path.Combine(folder.FullName, "desktop-review.db");
        var key = new NativeManagementReviewKey(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), enrolled ? Guid.NewGuid() : null,
            NativeManagementWorkflow.Import, Guid.NewGuid());
        var snapshot = enrolled ? Guid.NewGuid() : (Guid?)null;
        var payload = new byte[] { 1, 42, 255 };
        var digest = Convert.ToHexString(SHA256.HashData(payload));
        var entry = new NativeManagementReviewEntry(key, 1, snapshot, 3, 0, NativeManagementReviewState.Draft, null, null, payload, digest);

        using (var store = LiteDbDesktopPlaylistStore.Open(databasePath, allowCreate: true))
        {
            INativeManagementReviewStore repository = store;
            var saved = Assert.IsType<Outcome<NativeManagementReviewEntry>.Success>(
                await repository.SaveAsync(entry, expectedRevision: 0, token));
            Assert.Equal(1L, saved.Value.Revision);
        }

        using (var store = LiteDbDesktopPlaylistStore.Open(databasePath, allowCreate: false))
        {
            INativeManagementReviewStore repository = store;
            var reopened = Assert.IsType<Outcome<NativeManagementReviewEntry?>.Success>(await repository.ReadAsync(key, token)).Value;
            Assert.NotNull(reopened);
            Assert.Equal(key, reopened.Key);
            Assert.Equal(snapshot, reopened.SnapshotId);
            Assert.Equal(payload, reopened.Payload);
            Assert.Equal(digest, reopened.PayloadSha256);
            Assert.Null(Assert.IsType<Outcome<NativeManagementReviewEntry?>.Success>(
                await repository.ReadAsync(key with { LocalCatalogId = Guid.NewGuid() }, token)).Value);
        }

        using var observer = new LiteDatabase(new ConnectionString { Filename = databasePath, ReadOnly = true });
        var raw = Assert.Single(observer.GetCollection<BsonDocument>(collection).FindAll());
        var expectedFields = new[]
        {
            "_id", "AgreementId", "BatchId", "BindingRevision", "LibraryId", "LocalCatalogId", "OperationId",
            "OriginInstanceId", "Payload", "PayloadSha256", "ReviewId", "Revision", "SnapshotId", "State", "Version", "Workflow"
        };
        Assert.Equal(expectedFields.Order(StringComparer.Ordinal), raw.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(FormattableString.Invariant($"{key.LibraryId:N}/{key.LocalCatalogId:N}/{key.OriginInstanceId:N}/{key.AgreementId.GetValueOrDefault():N}/{(int)key.Workflow}/{key.ReviewId:N}"),
            raw["_id"].AsString);
        Assert.Equal((key.LibraryId, key.LocalCatalogId, key.OriginInstanceId, key.ReviewId),
            (raw["LibraryId"].AsGuid, raw["LocalCatalogId"].AsGuid, raw["OriginInstanceId"].AsGuid, raw["ReviewId"].AsGuid));
        Assert.Equal(key.AgreementId, raw["AgreementId"].IsNull ? (Guid?)null : raw["AgreementId"].AsGuid);
        Assert.Equal(snapshot, raw["SnapshotId"].IsNull ? (Guid?)null : raw["SnapshotId"].AsGuid);
        Assert.True(raw["BatchId"].IsNull && raw["OperationId"].IsNull);
        Assert.True(raw["Revision"].IsInt64 && raw["BindingRevision"].IsInt64);
        Assert.True(raw["Version"].IsInt32 && raw["State"].IsInt32 && raw["Workflow"].IsInt32);
        Assert.True(raw["Payload"].IsBinary && raw["PayloadSha256"].IsString);
        Assert.Equal((1L, 3L), (raw["Revision"].AsInt64, raw["BindingRevision"].AsInt64));
        Assert.Equal((1, (int)NativeManagementWorkflow.Import, (int)NativeManagementReviewState.Draft),
            (raw["Version"].AsInt32, raw["Workflow"].AsInt32, raw["State"].AsInt32));
        Assert.Equal(payload, raw["Payload"].AsBinary);
        Assert.Equal(digest, raw["PayloadSha256"].AsString);

        VerifyNativeManagementCompletionWitnesses();
    }

    /// <summary>Checks the optional completion field and its exact owner and batch references.</summary>
    /// <remarks>2026-12-13: TEST-RECORDS-002 retains the actual private review, batch and native outbox links.</remarks>
    private static void VerifyNativeManagementCompletionWitnesses()
    {
        var completion = ReadProductionSources()["Desktop.LiteDbNativeManagementPublication"];
        Assert.Contains("NativeManagementChildren = \"CatalogOperationIds\"", completion, StringComparison.Ordinal);
        Assert.Contains("stored[NativeManagementChildren] = ids;", completion, StringComparison.Ordinal);
        Assert.Contains("binding.LibraryId != entry.Key.LibraryId || binding.Revision != entry.BindingRevision", completion, StringComparison.Ordinal);
        Assert.Contains("ManagementBatchSeal(repo, scope, batch, entry.Key, operation)", completion, StringComparison.Ordinal);
        Assert.Contains("row[\"Intent\"].AsDocument[NativeManagementParentReview] = review.Key.ReviewId;", completion, StringComparison.Ordinal);
    }

    private sealed class ScopedNativeManagementReviewFolder : IDisposable
    {
        private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("beets-native-management-c4-");

        internal string FullName => folder.FullName;

        public void Dispose() => folder.Delete(recursive: true);
    }
}
