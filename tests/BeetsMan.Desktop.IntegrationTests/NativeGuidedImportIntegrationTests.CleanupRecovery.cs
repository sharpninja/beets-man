using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using BeetsMan.Desktop.Adapters.MetadataProviders;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.MetadataProviders;
using BeetsMan.Desktop.Application.NativeIntake;
using BeetsMan.Desktop.Application.NativeManagement;
using BeetsMan.Host.Contracts.V1;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using Cleanup = BeetsMan.Testing.NativeImportCleanupRecoveryAssertions;
using Oracle = BeetsMan.Testing.NativeImportModeAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class NativeGuidedImportIntegrationTests
{
    /// <summary>Binds the approved cleanup observations to actual owned LiteDB, stock beets and local file generations.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag and TEST-NATIVELIBRARY-001#ac-mock-then-bind cover committed replay.</remarks>
    [Theory]
    [InlineData("ReplacementLostReply")]
    [InlineData("ReplacementCleanupFailure")]
    [InlineData("ReplacementForeignDestination")]
    [InlineData("CopyLostReply")]
    [InlineData("CopyForeignStage")]
    [InlineData("MoveLostReply")]
    [InlineData("LegacyCopyStage")]
    [Trait("Category", "NativeDesktop")]
    public async Task CompletedImportReplaysOnlyOwnedCleanup(string scenario)
    {
        var input = Enum.Parse<Cleanup.Case>(scenario);
        var token = TestContext.Current.CancellationToken;
        using var root = new IntakeFixture();
        await root.PrepareAsync(token);

        var replacing = input is Cleanup.Case.ReplacementLostReply or Cleanup.Case.ReplacementCleanupFailure or Cleanup.Case.ReplacementForeignDestination;
        var chosen = replacing ? Oracle.DuplicateSource : Oracle.CopySource;
        var expectedPath = replacing ? Oracle.DuplicateTarget : "library/Aster/Open Water/First Light demo.flac";
        if (replacing)
        {
            using var incoming = TagLib.File.Create(root.At(chosen));
            incoming.Tag.Comment = "Reviewed cleanup candidate";
            incoming.Save();
        }
        var initialSource = Assert.IsType<Cleanup.Fingerprint>(ReadFixtureFile(root.At(chosen)));
        var operation = root.Command();
        NativeLibraryBinding binding;
        NativeImportApproval approval;
        Guid memberId;
        string destination;
        using (var store = LiteDbDesktopPlaylistStore.Open(root.AppDatabase, true))
        {
            binding = await root.BindAsync(store, token);
            var workflow = root.CreateCleanupWorkflow(store, binding, new GoneReplyStore(store, input == Cleanup.Case.LegacyCopyStage),
                new NativeImportReplacementFileOwner());
            var selected = Accepted(await workflow.HandleAsync(new SelectNativeImportSources(root.Intake, [root.At(chosen)]), root.Command(), token));
            var pending = Accepted(await workflow.HandleAsync(new BeginNativeImport(root.Intake, new NativeImportInput.Picked(selected.Token)),
                root.Command(), token));
            var offered = Assert.Single(pending.Sources);
            var reviewed = Accepted(await workflow.HandleAsync(new ReviseNativeImport(pending.Id, pending.Revision,
                [offered.Decision with
                {
                    Choice = ImportChoiceKind.KeepTags,
                    Mode = input == Cleanup.Case.MoveLostReply ? NativeGuidedImportMode.Move : NativeGuidedImportMode.Copy,
                    Collision = replacing ? NativeImportCollisionChoice.Replace : NativeImportCollisionChoice.None
                }]), root.Command(), token));
            var plan = Assert.IsType<NativeImportGroupPlan>(Assert.Single(reviewed.Sources).Plan);
            var member = Assert.Single(plan.Members);
            memberId = member.MemberId;
            destination = Assert.IsType<string>(member.Proposed.RelativeAudioPath);
            Assert.Equal(expectedPath, "library/" + destination);
            approval = Assert.IsType<NativeImportApproval>(reviewed.Approval);
            var result = await workflow.HandleAsync(new ApplyNativeImport(approval), operation, token);
            Assert.Equal("fixture-lost-completed-import-reply", Assert.IsType<Outcome<NativeImportReceipt>.DependencyFailure>(result).Code);
        }

        var locations = CleanupLocations(root, binding, operation.OperationId, memberId, replacing,
            expectedPath, chosen, input == Cleanup.Case.MoveLostReply);
        var owned = ReadScratch(locations);
        Assert.Equal(locations.Count, owned.Count);
        Assert.Equal(initialSource.Sha256, Assert.IsType<Cleanup.Fingerprint>(ReadFixtureFile(root.At(expectedPath))).Sha256);
        if (input == Cleanup.Case.ReplacementForeignDestination)
            ReplaceWithSameBytes(root.At(expectedPath));
        if (input == Cleanup.Case.CopyForeignStage)
            ReplaceWithSameBytes(locations["stage"]);

        Cleanup.State prior;
        Cleanup.State first;
        Cleanup.Receipt returnedFirst;
        using (var store = LiteDbDesktopPlaylistStore.Open(root.AppDatabase, false))
        {
            var cleanupOwner = new RecoveryReplacementOwner(input == Cleanup.Case.ReplacementCleanupFailure);
            var replay = root.CreateCleanupWorkflow(store, binding, store, cleanupOwner);
            prior = await ReadCleanupStateAsync(root, binding, store, replay, approval, operation, expectedPath, chosen, locations, token);
            var result = Accepted(await replay.HandleAsync(new ApplyNativeImport(approval), operation, token));
            returnedFirst = ReadReceipt(result);
            first = await ReadCleanupStateAsync(root, binding, store, replay, approval, operation, expectedPath, chosen, locations, token);
            if (input == Cleanup.Case.ReplacementCleanupFailure) Assert.Equal(1, cleanupOwner.FailedCalls);
        }
        using var reopened = LiteDbDesktopPlaylistStore.Open(root.AppDatabase, false);
        var retry = root.CreateCleanupWorkflow(reopened, binding, reopened, new NativeImportReplacementFileOwner());
        var returnedRetry = ReadReceipt(Accepted(await retry.HandleAsync(new ApplyNativeImport(approval), operation, token)));
        var final = await ReadCleanupStateAsync(root, binding, reopened, retry, approval, operation, expectedPath, chosen, locations, token);
        Cleanup.Verify(input, new(prior, first, final, returnedFirst, returnedRetry, owned));
    }

    private static Dictionary<string, string> CleanupLocations(IntakeFixture root, NativeLibraryBinding binding, Guid operation, Guid member,
        bool replacing, string destination, string original, bool moving)
    {
        if (replacing)
        {
            using var backup = DirectPeerAudioDestination.OpenDeletionQuarantine(binding.MusicRoot, binding.LibraryId, binding.LocalCatalogId,
                NativeGroupEffectIdentity.Operation(operation, NativeEntityKind.Item, member), create: false);
            using var proof = DirectPeerAudioDestination.OpenDeletionQuarantine(binding.MusicRoot, binding.LibraryId, binding.LocalCatalogId,
                NativeGroupEffectIdentity.Operation(operation, NativeEntityKind.Album, member), create: false);
            return new(StringComparer.Ordinal) { ["backup"] = backup.LocalPath, ["proof"] = proof.LocalPath };
        }
        var entries = new Dictionary<string, string>(StringComparer.Ordinal) { ["stage"] = Neighbour(root.At(destination), "verify") };
        if (moving) entries.Add("retirement", Neighbour(root.At(original), "retired"));
        return entries;

        string Neighbour(string path, string suffix) => Path.Combine(Path.GetDirectoryName(path)!, $".beetsman-{operation:N}-{member:N}-{suffix}.tmp");
    }

    private static async Task<Cleanup.State> ReadCleanupStateAsync(IntakeFixture root, NativeLibraryBinding binding,
        INativeManagementReviewStore store, NativeGuidedImportHandlers workflow, NativeImportApproval approval, CommandContext operation,
        string destination, string original, Dictionary<string, string> locations, CancellationToken token)
    {
        var snapshot = Accepted(await workflow.HandleAsync(new GetNativeImport(approval.ReviewId), operation.Request, token));
        var receipt = Assert.IsType<NativeImportReceipt>(snapshot.Receipt);
        var key = new NativeManagementReviewKey(binding.LibraryId, binding.LocalCatalogId, root.Origin, null, NativeManagementWorkflow.Import,
            approval.ReviewId);
        var entry = Assert.IsType<NativeManagementReviewEntry>(Accepted(await store.ReadAsync(key, token)));
        Assert.Equal(NativeManagementReviewState.Completed, entry.State);
        Assert.Equal(operation.OperationId, entry.OperationId);
        var stock = await root.ObserveAsync(token);
        return new(ReadReceipt(receipt), JsonSerializer.Serialize(stock.Catalog), entry.Revision, root.WorkerApplyRequests.Count,
            Assert.IsType<Cleanup.Fingerprint>(ReadFixtureFile(root.At(destination))), ReadFixtureFile(root.At(original)), ReadScratch(locations));
    }

    private static Cleanup.Receipt ReadReceipt(NativeImportReceipt receipt)
    {
        var result = Assert.Single(receipt.Sources);
        return new(receipt.OperationId, receipt.Approval.ReviewId, receipt.Approval.ApprovalId, result.Disposition.ToString(),
            Assert.Single(result.Files).RelativePath);
    }

    private static Dictionary<string, Cleanup.Fingerprint> ReadScratch(Dictionary<string, string> paths) => paths
        .Select(entry => (entry.Key, Observation: ReadFixtureFile(entry.Value))).Where(entry => entry.Observation is not null)
        .ToDictionary(entry => entry.Key, entry => entry.Observation!, StringComparer.Ordinal);

    private static Cleanup.Fingerprint? ReadFixtureFile(string path)
    {
        if (!File.Exists(path)) return null;
        using var file = File.OpenRead(path);
        return new(DirectPeerAudioDestination.ReadOwnedAudioFileIdentity(file).Identity,
            Convert.ToHexString(SHA256.HashData(file)));
    }

    private static void ReplaceWithSameBytes(string path)
    {
        var before = Assert.IsType<Cleanup.Fingerprint>(ReadFixtureFile(path));
        var replacement = path + ".fixture-generation";
        File.Copy(path, replacement);
        File.Move(replacement, path, overwrite: true);
        var after = Assert.IsType<Cleanup.Fingerprint>(ReadFixtureFile(path));
        Assert.Equal(before.Sha256, after.Sha256);
        Assert.NotEqual(before.Generation, after.Generation);
    }

    internal sealed partial class IntakeFixture
    {
        internal NativeGuidedImportHandlers CreateCleanupWorkflow(LiteDbDesktopPlaylistStore store, NativeLibraryBinding binding,
            INativeManagementReviewStore reviews, INativeImportReplacementFileOwner replacement) =>
            new(new Owner(binding, origin), reviews, new StockWorker(WorkerApplyRequests),
                new MetadataProviderHandlers(origin, preferences, new MetadataProviderCatalog([]), new EmbeddedMetadataReader(NullLogger.Instance)),
                new NativeImportFiles(tags, replacement), store, PrepareMediaAsync, logger: NullLogger.Instance, defaults: store);
    }

    private sealed class GoneReplyStore(INativeManagementReviewStore inner, bool legacy) : INativeManagementReviewStore
    {
        public Task<Outcome<NativeManagementReviewEntry?>> ReadAsync(NativeManagementReviewKey key, CancellationToken token) => inner.ReadAsync(key, token);

        public Task<Outcome<NativeManagementReviewEntry>> SaveAsync(NativeManagementReviewEntry entry, long revision, CancellationToken token) =>
            inner.SaveAsync(entry, revision, token);

        public Task<Outcome<(NativeManagementReviewEntry First, NativeManagementReviewEntry Second)>> SavePairAsync(NativeManagementReviewEntry first,
            long firstRevision, NativeManagementReviewEntry second, long secondRevision, CancellationToken token) =>
            inner.SavePairAsync(first, firstRevision, second, secondRevision, token);

        public Task<Outcome<LibraryBatchStageReceipt>> StageAsync(NativeManagementReviewEntry entry, long revision,
            Func<ILibraryBatchRepository, Outcome<LibraryBatchStageReceipt>> stage, CancellationToken token, NativeManagementReviewFence? fence = null) =>
            inner.StageAsync(entry, revision, stage, token, fence);

        public async Task<Outcome<NativeManagementReviewEntry>> CompleteAsync(NativeManagementReviewEntry entry,
            long revision, ImmutableArray<NativeCatalogEffectProof> effects, CancellationToken token)
        {
            if (legacy)
            {
                var payload = Assert.IsType<JsonObject>(JsonNode.Parse(entry.Payload));
                foreach (var source in Assert.IsType<JsonArray>(payload["Execution"]?["Sources"]))
                    Assert.True(Assert.IsType<JsonObject>(source).Remove("Scratch"));
                var bytes = JsonSerializer.SerializeToUtf8Bytes(payload);
                entry = entry with { Payload = bytes, PayloadSha256 = Convert.ToHexString(SHA256.HashData(bytes)) };
            }
            var result = await inner.CompleteAsync(entry, revision, effects, token);
            if (result is not Outcome<NativeManagementReviewEntry>.Success) return result;
            return new Outcome<NativeManagementReviewEntry>.DependencyFailure("fixture-lost-completed-import-reply", true);
        }
    }

    private sealed class RecoveryReplacementOwner(bool failCleanup) : INativeImportReplacementFileOwner
    {
        private readonly NativeImportReplacementFileOwner actual = new();
        internal int FailedCalls { get; private set; }

        public Task<Outcome<NativeImportAudioStamp>> InspectAsync(string root, string path, CancellationToken token) => actual.InspectAsync(root, path, token);
        public Task<Outcome<bool>> VerifyAsync(NativeImportFileReplacement intent, bool recovering, CancellationToken token) => actual.VerifyAsync(intent, recovering, token);
        public Task<Outcome<bool>> VerifyPublishedAsync(NativeImportFileReplacement intent, CancellationToken token) => actual.VerifyPublishedAsync(intent, token);
        public Task<Outcome<bool>> PublishAsync(NativeImportFileReplacement intent, CancellationToken token) => actual.PublishAsync(intent, token);
        public Task<Outcome<bool>> RestoreAsync(NativeImportFileReplacement intent, CancellationToken token) => actual.RestoreAsync(intent, token);
        public Task<NativeImportAudioStamp?> ObserveCreatedScratchAsync(string path, FileStream file, CancellationToken token) =>
            actual.ObserveCreatedScratchAsync(path, file, token);
        public Task<Outcome<bool>> CompleteScratchAsync(NativeLocalAudioFileIntent intent, CancellationToken token) => actual.CompleteScratchAsync(intent, token);

        public Task<Outcome<bool>> CompleteAsync(NativeImportFileReplacement intent, CancellationToken token)
        {
            if (!failCleanup) return actual.CompleteAsync(intent, token);
            FailedCalls++;
            throw new IOException("Fixture holds the private replacement backup for a later replay.");
        }
    }
}
