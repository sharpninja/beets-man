using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;
using System.Text;
using System.Text.Json;
using Xunit;
using static BeetsMan.Testing.NativeImportedReplicaFileAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Binds the exact imported media observations to the production receiver and native filesystem.</summary>
/// <remarks>2026-12-13: FR-LIBRARYREPLICA-001#ac-baseline-resume and TEST-LIBRARYREPLICA-001#ac-mock-then-bind verify exact private slots and protected generation replacement.</remarks>
public sealed class NativeImportedReplicaFileIntegrationTests
{
    /// <summary>Enumerates the publication identity cases proven against the independent reference owner.</summary>
    /// <remarks>2026-12-16: TEST-LIBRARYREPLICA-001#ac-mock-then-bind reuses all mock-proven cases.</remarks>
    public static TheoryData<string> PublishedIdentityCases => PublishedIdentityScenarioNames();

    /// <summary>Binds the same evidence to the exact production identity matcher used for the published destination.</summary>
    /// <remarks>2026-12-16: FR-LIBRARYREPLICA-001#ac-baseline-resume and FR-NATIVELIBRARY-001#ac-import-retag
    /// exercise the Windows publication identity rule alongside the native filesystem recovery cases.</remarks>
    [Theory]
    [MemberData(nameof(PublishedIdentityCases))]
    public void PublishedImportIdentityMatchesProtectedOwner(string scenario) =>
        VerifyPublishedIdentity(ReadPublishedIdentity(scenario), NativeImportReplacementFileOwner.MatchesPublishedIdentity);

    [Theory]
    [InlineData("ExactRestart")]
    [InlineData("HeldPublicationReplay")]
    [InlineData("ChangedBeforeResume")]
    [InlineData("ChangedBeforePublish")]
    [InlineData("ChangedAfterPublish")]
    public async Task ImportedGenerationVerificationMatchesIndependentOwner(string scenario)
    {
        var current = Enum.Parse<Case>(scenario);
        var token = TestContext.Current.CancellationToken;
        using var fixture = new FileFixture();
        Verify(current, await fixture.ProbeAsync(current, token));
    }

    private sealed class FileFixture : IDisposable
    {
        private readonly DirectoryInfo receiver = Directory.CreateTempSubdirectory("beets-imported-replica-owner-");
        private readonly Guid library = Guid.NewGuid();
        private readonly Guid agreement = Guid.NewGuid();
        private readonly Guid author = Guid.NewGuid();
        private readonly Guid catalog = Guid.NewGuid();
        private readonly Guid destinationId = Guid.NewGuid();
        private readonly Guid otherId = Guid.NewGuid();
        private readonly Guid unrelatedId = Guid.NewGuid();
        private readonly byte[] wanted = Payload(29);
        private Dictionary<string, string> protectedPaths = new(StringComparer.Ordinal);

        internal async Task<Result> ProbeAsync(Case scenario, CancellationToken token)
        {
            var baselineId = Guid.NewGuid();
            await StageBaselineAsync(Offer(baselineId, Destination, destinationId, Payload(11)), Payload(11), token);
            await StageBaselineAsync(Offer(baselineId, OtherItem, otherId, Payload(53)), Payload(53), token);
            Write(Destination, Payload(11));
            Write(Unrelated, Payload(41));
            var incumbent = Stamp(PathFor(Destination));
            var prior = new NativeImportAudioStamp(Destination, incumbent.Bytes, incumbent.Hash, incumbent.Generation);
            var permitted = new NativeImportMediaDestination(prior);
            var older = Offer(Guid.NewGuid(), Destination, destinationId, Payload(17));
            using (var olderStage = await OpenImportedAsync(older, NativeReplicaMedia.Start(older.Key), permitted, token))
                await olderStage.AppendAsync(Range(older.Key, Payload(17), 0, PrefixBytes), token);

            var priorEntries = StageEntries();
            var priorBytes = priorEntries.Where(path => new FileInfo(path).Length == PrefixBytes).ToArray();
            Assert.Equal(6, priorEntries.Length);
            Assert.Equal(3, priorBytes.Length);
            foreach (var file in priorBytes)
                protectedPaths.Add(file, FindMarker(priorEntries, file));
            Assert.Equal(new[] { Digest(Payload(11).AsSpan(0, PrefixBytes)), Digest(Payload(17).AsSpan(0, PrefixBytes)),
                    Digest(Payload(53).AsSpan(0, PrefixBytes)) }.Order(StringComparer.Ordinal),
                protectedPaths.Keys.Select(path => Stamp(path).Hash).Order(StringComparer.Ordinal));

            var current = Offer(Guid.NewGuid(), Destination, destinationId, wanted);
            Assert.NotEqual(older.File.FileId, current.File.FileId);
            var unrelated = Offer(Guid.NewGuid(), Unrelated, unrelatedId, wanted);
            var unrelatedRead = NativeReplicaMediaOwner.PreviewImported(receiver.FullName, unrelated.Approval, unrelated.File.FileId, permitted);
            var initial = Read(current);
            NativeReplicaMediaCheckpoint checkpoint;
            Prefix flushed;
            using (var stage = await OpenImportedAsync(current, NativeReplicaMedia.Start(current.Key), permitted, token))
            {
                checkpoint = await stage.AppendAsync(Range(current.Key, wanted, 0, PrefixBytes), token);
                flushed = new(checkpoint.VerifiedBytes, checkpoint.PrefixSha256, stage.Publish(checkpoint, token).Status);
                Assert.False(NativeReplicaMedia.IsComplete(current.Approval, [stage.Publish(checkpoint, token)]));
            }
            var allEntries = StageEntries();
            var newEntries = allEntries.Except(priorEntries, StringComparer.Ordinal).ToArray();
            Assert.Equal(2, newEntries.Length);
            var latestSlot = Assert.Single(newEntries, path => new FileInfo(path).Length == PrefixBytes);
            Assert.Equal((PrefixBytes, Digest(wanted.AsSpan(0, PrefixBytes))), (new FileInfo(latestSlot).Length, Stamp(latestSlot).Hash));
            var owner = JsonSerializer.Deserialize(File.ReadAllBytes(FindMarker(newEntries, latestSlot)),
                NativeReplicaMediaJson.Default.NativeReplicaMediaFileKey);
            Assert.Equal(current.Key, owner);
            var partial = Read(current);
            var malformed = checkpoint with { PrefixSha256 = Digest([77]) };
            var corrupt = await NativeReplicaMediaOwner.OpenImportedStageAsync(receiver.FullName, current.Approval, malformed, permitted, token);
            Assert.Null(corrupt.Stage);
            var corruptCode = Assert.IsType<string>(corrupt.Readback.Code);

            if (scenario == Case.ChangedBeforeResume)
            {
                ChangeGeneration(Destination);
                var before = Read(current);
                var denied = await NativeReplicaMediaOwner.OpenImportedStageAsync(receiver.FullName, current.Approval, checkpoint, permitted, token);
                Assert.Null(denied.Stage);
                Assert.Equal(denied.Readback, NativeReplicaMediaOwner.PreviewImported(receiver.FullName, current.Approval, current.File.FileId, permitted));
                var after = Read(current);
                return new(initial, partial, before, after, after, after, flushed, null, corruptCode, unrelatedRead.Status, unrelatedRead.Code,
                    denied.Readback.Status, null, null, denied.Readback.VerifiedBytes, denied.Readback.Sha256);
            }

            using var restarted = await OpenImportedAsync(current, checkpoint, permitted, token);
            var resumed = new Prefix(restarted.Checkpoint.VerifiedBytes, restarted.Checkpoint.PrefixSha256, NativeReplicaMediaStatus.Partial);
            var complete = await restarted.AppendAsync(Range(current.Key, wanted, PrefixBytes, wanted.Length - PrefixBytes), token);
            Assert.Equal(wanted.Length, complete.VerifiedBytes);
            Assert.Equal(Digest(wanted), complete.PrefixSha256);
            if (scenario == Case.ChangedBeforePublish) ChangeGeneration(Destination);
            var atPublish = Read(current);
            var terminal = restarted.Publish(complete, token);
            var atReceipt = Read(current);
            if (scenario == Case.ChangedBeforePublish)
                return new(initial, partial, atPublish, atReceipt, atReceipt, atReceipt, flushed, resumed, corruptCode,
                    unrelatedRead.Status, unrelatedRead.Code, terminal.Status, null, null, terminal.VerifiedBytes, terminal.Sha256);

            var retried = scenario == Case.HeldPublicationReplay ? restarted.Publish(complete, token) :
                (await NativeReplicaMediaOwner.OpenImportedStageAsync(receiver.FullName, current.Approval, complete, permitted, token)).Readback;
            if (scenario == Case.ChangedAfterPublish) ChangeGeneration(Destination);
            var atRetry = Read(current);
            var result = await NativeReplicaMediaOwner.CompleteImportedAsync(receiver.FullName, current.Key, current.File, prior, token);
            var cleanup = result is Outcome<bool>.Success { Value: true };
            var afterCleanup = Read(current);
            if (cleanup)
            {
                var idempotent = await NativeReplicaMediaOwner.CompleteImportedAsync(receiver.FullName, current.Key, current.File, prior, token);
                Assert.True(idempotent is Outcome<bool>.Success { Value: true });
                Assert.Equal(afterCleanup.Resident, Read(current).Resident);
            }
            else
                Assert.IsType<Outcome<bool>.Conflict>(result);
            return new(initial, partial, atPublish, atReceipt, atRetry, afterCleanup, flushed, resumed, corruptCode,
                unrelatedRead.Status, unrelatedRead.Code, terminal.Status, retried.Status, cleanup, terminal.VerifiedBytes, terminal.Sha256);
        }

        private async Task StageBaselineAsync(Transfer transfer, byte[] bytes, CancellationToken token)
        {
            var admitted = await NativeReplicaMediaOwner.OpenStageAsync(receiver.FullName, transfer.Approval,
                NativeReplicaMedia.Start(transfer.Key), token);
            using var stage = Assert.IsType<NativeReplicaMediaStage>(admitted.Stage);
            var next = await stage.AppendAsync(Range(transfer.Key, bytes, 0, PrefixBytes), token);
            Assert.Equal(PrefixBytes, next.VerifiedBytes);
        }

        private async Task<NativeReplicaMediaStage> OpenImportedAsync(Transfer transfer, NativeReplicaMediaCheckpoint checkpoint,
            NativeImportMediaDestination permitted, CancellationToken token)
        {
            var admitted = await NativeReplicaMediaOwner.OpenImportedStageAsync(receiver.FullName, transfer.Approval, checkpoint, permitted, token);
            Assert.Equal(NativeReplicaMediaStatus.Partial, admitted.Readback.Status);
            return Assert.IsType<NativeReplicaMediaStage>(admitted.Stage);
        }

        private Snapshot Read(Transfer transfer) => new(Stamp(PathFor(Destination)), Stamp(PathFor(Unrelated)),
            protectedPaths.ToDictionary(pair => Path.GetRelativePath(receiver.FullName, pair.Key), pair => CombinedStamp(pair.Key, pair.Value),
                StringComparer.Ordinal),
            PrivateEntry(transfer, NativeEntityKind.Item),
            File.Exists(Path.Combine(Path.GetDirectoryName(PathFor(Destination))!, $".beetsman-replica-{transfer.File.FileId:N}.candidate")),
            PrivateEntry(transfer, NativeEntityKind.Album) is not null);

        private string[] StageEntries() => Directory.GetFiles(receiver.FullName, "*.part", SearchOption.AllDirectories);

        private static string FindMarker(string[] entries, string bytes)
        {
            var name = Path.GetFileName(bytes);
            var suffix = name[name.IndexOf('-', StringComparison.Ordinal)..];
            return Assert.Single(entries, path => !string.Equals(path, bytes, StringComparison.Ordinal) &&
                path.EndsWith(suffix, StringComparison.Ordinal));
        }

        private static FileStamp CombinedStamp(string bytes, string marker)
        {
            var stage = Stamp(bytes);
            var owner = Stamp(marker);
            return new($"{stage.Generation}/{owner.Generation}", stage.Bytes + owner.Bytes,
                Digest(Encoding.ASCII.GetBytes(stage.Hash + owner.Hash)));
        }

        private FileStamp? PrivateEntry(Transfer transfer, NativeEntityKind kind)
        {
            var id = NativeGroupEffectIdentity.Operation(transfer.Key.Scope.Baseline.OperationId, kind, transfer.File.FileId);
            try
            {
                using var scoped = DirectPeerAudioDestination.OpenDeletionQuarantine(receiver.FullName, library, catalog, id, create: false);
                return File.Exists(scoped.LocalPath) ? Stamp(scoped.LocalPath) : null;
            }
            catch (DirectoryNotFoundException) { return null; }
        }

        private static FileStamp Stamp(string fullPath)
        {
            using var stream = File.OpenRead(fullPath);
            var identity = DirectPeerAudioDestination.ReadOwnedAudioFileIdentity(stream).Identity;
            return new(identity, stream.Length, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(stream)));
        }

        private Transfer Offer(Guid operation, string path, Guid item, byte[] bytes)
        {
            var scope = new NativeReplicaMediaScope(new(library, agreement, author, operation), catalog, Digest([1]), Digest([2]));
            var file = new NativeReplicaMediaFile(NativeReplicaMedia.FileId(scope, path), path, bytes.Length, Digest(bytes), [item]);
            var manifest = new NativeReplicaMediaManifest(1, scope, [file]);
            var approval = new NativeApprovedReplicaMedia(manifest, NativeReplicaMedia.ComputeDigest(manifest));
            return new(approval, file, new(scope, approval.ApprovedManifestDigest, file.FileId));
        }

        private static NativeReplicaMediaRange Range(NativeReplicaMediaFileKey key, byte[] bytes, int offset, int count) =>
            new(key, offset, [.. bytes.AsSpan(offset, count)], Digest(bytes.AsSpan(offset, count)));

        private string PathFor(string relative) => Path.Combine(receiver.FullName, Path.Combine(relative.Split('/')));

        private void Write(string relative, byte[] bytes)
        {
            var path = PathFor(relative);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, bytes);
        }

        private void ChangeGeneration(string relative)
        {
            var path = PathFor(relative);
            var copy = path + ".different-generation";
            File.Copy(path, copy);
            File.Move(copy, path, overwrite: true);
        }

        public void Dispose() => receiver.Delete(recursive: true);
    }

    private sealed record Transfer(NativeApprovedReplicaMedia Approval, NativeReplicaMediaFile File, NativeReplicaMediaFileKey Key);
}
