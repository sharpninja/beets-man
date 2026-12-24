using System.Security.Cryptography;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.NativeIntake;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using Xunit;
using Import = BeetsMan.Testing.NativeImportModeAssertions;
using Oracle = BeetsMan.Testing.NativeImportReplicaMediaAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class NativeGuidedImportIntegrationTests
{
    /// <summary>Reopens the exact authored stock child and its independently verified media generation after restart.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag and FR-LIBRARYREPLICA-001#ac-native-pending-track, ac-durable-reconciliation distinguish same-path replacement, new audio, and a retag.</remarks>
    [Theory]
    [InlineData(NativeGuidedImportMode.Copy, NativeImportCollisionChoice.None)]
    [InlineData(NativeGuidedImportMode.Move, NativeImportCollisionChoice.None)]
    [InlineData(NativeGuidedImportMode.InPlace, NativeImportCollisionChoice.None)]
    [InlineData(NativeGuidedImportMode.Copy, NativeImportCollisionChoice.KeepBoth)]
    [InlineData(NativeGuidedImportMode.Copy, NativeImportCollisionChoice.Replace)]
    [InlineData(NativeGuidedImportMode.Retag, NativeImportCollisionChoice.None)]
    [Trait("Category", "NativeDesktop")]
    public async Task ReplicaOutboxRetainsTheAuthorizedMediaGeneration(NativeGuidedImportMode mode, NativeImportCollisionChoice collision)
    {
        var token = TestContext.Current.CancellationToken;
        using var root = new IntakeFixture();
        await root.PrepareAsync(token);
        var selectedPath = mode switch
        {
            NativeGuidedImportMode.Move => Import.MoveSource,
            NativeGuidedImportMode.InPlace => Import.InPlaceSource,
            NativeGuidedImportMode.Retag => Import.RetagTarget,
            _ => collision == NativeImportCollisionChoice.None ? Import.CopySource : Import.DuplicateSource
        };
        var currentHash = await HashFileAsync(root.At(selectedPath), token);
        var priorHash = collision == NativeImportCollisionChoice.Replace ? await HashFileAsync(root.At(Import.DuplicateTarget), token) : null;
        if (priorHash is not null)
        {
            using var changed = TagLib.File.Create(root.At(selectedPath));
            changed.Tag.Comment = "The replacement is a new generation";
            changed.Save();
            currentHash = await HashFileAsync(root.At(selectedPath), token);
            Assert.NotEqual(priorHash, currentHash);
        }
        var length = new FileInfo(root.At(selectedPath)).Length;
        var command = root.Command();
        NativeImportSourceResult applied;
        NativeWorkerRequest originalApply;
        using (var store = LiteDbDesktopPlaylistStore.Open(root.AppDatabase, true))
        {
            var binding = await root.BindAsync(store, token);
            var handler = root.Create(store, binding);
            var input = await SelectInputAsync();
            var review = Accepted(await handler.HandleAsync(new BeginNativeImport(root.Intake, input), root.Command(), token));
            var decision = Assert.Single(review.Sources).Decision with { Mode = mode, Choice = ImportChoiceKind.KeepTags, Collision = collision };
            review = Accepted(await handler.HandleAsync(new ReviseNativeImport(review.Id, review.Revision, [decision]), root.Command(), token));
            var approval = Assert.IsType<NativeImportApproval>(review.Approval);
            applied = Assert.Single(Accepted(await handler.HandleAsync(new ApplyNativeImport(approval), command, token)).Sources);
            Assert.Equal(priorHash is not null ? NativeImportDisposition.Replaced : mode == NativeGuidedImportMode.Retag
                ? NativeImportDisposition.Retagged : NativeImportDisposition.Imported, applied.Disposition);
            originalApply = Assert.Single(root.WorkerApplyRequests);
            var selectedItem = Assert.Single(applied.Items);
            var keys = Accepted(await ((INativeLibraryBindingStore)store).ReadNativeEntityKeysAsync(binding.LibraryId, binding.LocalCatalogId, token));
            var stable = Assert.Single(keys, key => key.EntityKind == NativeEntityKind.Item && key.NativeKey == selectedItem.NativeKey);
            Oracle.VerifyRegisteredSelection(enrolled: false, store.ReadRegisteredNativeMediaAvailability(binding,
                stable.StableEntityId, selectedItem.RelativeAudioPath, verifyContent: true)?.Availability);

            async Task<NativeImportInput> SelectInputAsync()
            {
                if (mode == NativeGuidedImportMode.Retag)
                    return new NativeImportInput.ExistingTracks([new(root.Retag, 1)]);
                var selected = Accepted(await handler.HandleAsync(new SelectNativeImportSources(root.Intake, [root.At(selectedPath)]),
                    root.Command(), token));
                return new NativeImportInput.Picked(selected.Token);
            }
        }

        await VerifyOutboxGenerationAsync(root, command.OperationId, originalApply, applied, currentHash, length, priorHash, token);
    }

    /// <summary>Compares the persisted data with fresh stock and file observations under the exact parent operation.</summary>
    private static async Task VerifyOutboxGenerationAsync(IntakeFixture root, Guid parent, NativeWorkerRequest original,
        NativeImportSourceResult applied, string currentHash, long length, string? priorHash, CancellationToken token)
    {
        var verified = await NativeCatalogRemovalIntegrationTests.RunAsync(original with { Operation = NativeWorkerOperation.ReadImportGroupOutcome }, token);
        Assert.True(verified.Status == NativeWorkerStatus.Success, verified.Code);
        var proof = Assert.IsType<NativeImportGroupReadback>(verified.ImportGroup?.Readback);
        var expected = new List<Oracle.Effect>();
        foreach (var effect in proof.Effects)
        {
            var intent = effect.Approval.Intent;
            Oracle.Media? media = null;
            if (intent.TargetKind == NativeEntityKind.Item && applied.Disposition != NativeImportDisposition.Retagged)
            {
                var acceptedPath = Assert.IsType<string>(intent.Accepted!.RelativeAudioPath);
                Assert.Equal(currentHash, await HashFileAsync(root.At("library/" + acceptedPath), token));
                if (priorHash is not null)
                {
                    Assert.Equal(Import.DuplicateTarget, "library/" + acceptedPath);
                    Assert.Equal(root.Duplicate, intent.StableEntityId);
                }
                media = new(acceptedPath, length, currentHash, priorHash);
            }
            expected.Add(new(intent.StableEntityId, intent.Key.OperationId, effect.Approval.ApprovedIntentDigest, intent.TargetKind, media));
        }
        using var persisted = new LiteDatabase(new ConnectionString { Filename = root.AppDatabase, ReadOnly = true });
        var rows = persisted.GetCollection<BsonDocument>("native_edit_outbox")
            .Find(Query.EQ("Intent.NativeManagementParentOperationId", parent)).ToArray();
        var actual = expected.Select(expectedEffect => ReadEffect(Assert.Single(rows,
            row => row["_id"]["OperationId"].AsGuid == expectedEffect.Operation))).ToArray();
        Assert.Equal(expected.Count, rows.Length);
        Oracle.Verify(expected, actual);
    }

    /// <summary>Reads the persisted delivery generation independently of submitters' in-memory results.</summary>
    private static Oracle.Effect ReadEffect(BsonDocument row)
    {
        var intent = row["Intent"].AsDocument;
        var record = intent["NativeImportMedia"];
        var media = record.IsNull ? null : new Oracle.Media(record["RelativePath"].AsString, record["Length"].AsInt64,
            record["Sha256"].AsString, record["PreviousSha256"].IsNull ? null : record["PreviousSha256"].AsString);
        return new(row["StableEntityId"].AsGuid, row["_id"]["OperationId"].AsGuid, intent["ApprovedIntentDigest"].AsString,
            (NativeEntityKind)intent["Operation"]["TargetKind"].AsInt32, media);
    }

    private static async Task<string> HashFileAsync(string path, CancellationToken token)
    {
        await using var file = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(file, token));
    }
}
