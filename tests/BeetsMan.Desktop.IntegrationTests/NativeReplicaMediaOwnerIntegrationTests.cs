using System.Security.Cryptography;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Host.Contracts.V1;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Reads and writes disposable native replica audio through the real contained filesystem owner.</summary>
/// <remarks>2026-12-05: TEST-LIBRARYREPLICA-001#ac-mock-then-bind verifies the audio portion of the baseline recovery with production path and byte ownership.</remarks>
public sealed class NativeReplicaMediaOwnerIntegrationTests
{
    [Fact]
    public async Task ApprovedAudioResumesAndPublishesWithoutChangingForeignBytes()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("beets-native-replica-media-");
        try
        {
            var source = directory.CreateSubdirectory("source").FullName;
            var receiver = directory.CreateSubdirectory("receiver").FullName;
            var audio = Audio();
            await File.WriteAllBytesAsync(Path.Combine(source, "shared.flac"), audio, token);
            await File.WriteAllBytesAsync(Path.Combine(source, "competing.flac"), [1, 2, 3], token);
            var baseline = Baseline(directory.FullName, receiver, "shared.flac", "shared.flac", "competing.flac");
            var approved = await NativeReplicaMediaOwner.CaptureManifestAsync(source, baseline, token);
            Assert.True(NativeReplicaMedia.MatchesBaseline(approved, baseline));
            var shared = Assert.Single(approved.Manifest.Files, file => file.RelativePath == "shared.flac");
            var competing = Assert.Single(approved.Manifest.Files, file => file.RelativePath == "competing.flac");
            Assert.Equal(baseline.Intent.Records.Take(2).Select(entry => entry.StableEntityId).Order(), shared.StableItemIds);
            Assert.False(NativeReplicaMedia.MatchesBaseline(Approve(approved.Manifest with { Files = [shared] }), baseline));

            var preview = NativeReplicaMediaOwner.Preview(receiver, approved, shared.FileId);
            Assert.Equal(NativeReplicaMediaStatus.Missing, preview.Status);
            Assert.Empty(Directory.GetFileSystemEntries(receiver));
            Assert.Throws<InvalidDataException>(() => NativeReplicaMediaOwner.Preview(receiver,
                Approve(approved.Manifest with { Files = [shared with { RelativePath = "../unrelated.flac" }] }), shared.FileId));
            Assert.Empty(Directory.GetFileSystemEntries(receiver));

            var first = await NativeReplicaMediaOwner.OpenStageAsync(receiver, approved, NativeReplicaMedia.Start(preview.File), token);
            NativeReplicaMediaCheckpoint checkpoint;
            using (var stage = Assert.IsType<NativeReplicaMediaStage>(first.Stage))
            using (var sender = await NativeReplicaMediaOwner.OpenSourceAsync(source, approved, shared.FileId, token))
            {
                var range = await sender.ReadAsync(preview.File, 0, NativeReplicaMediaSource.ChunkBytes, token);
                await Assert.ThrowsAsync<InvalidDataException>(() => stage.AppendAsync(range with { Sha256 = Digest([42]) }, token));
                checkpoint = await stage.AppendAsync(range, token);
                Assert.Equal(NativeReplicaMediaStatus.Partial, stage.Publish(checkpoint, token).Status);
            }
            Assert.False(File.Exists(Path.Combine(receiver, "shared.flac")));

            var partialBefore = StageFingerprints(receiver);
            var foreign = Approve(approved.Manifest with
            {
                Scope = approved.Manifest.Scope with { Baseline = approved.Manifest.Scope.Baseline with { AgreementId = Guid.NewGuid() } }
            });
            var foreignKey = NativeReplicaMediaOwner.Preview(receiver, foreign, shared.FileId).File;
            var foreignStage = await NativeReplicaMediaOwner.OpenStageAsync(receiver, foreign, NativeReplicaMedia.Start(foreignKey), token);
            Assert.Equal("native-media-stage-owner-conflict", foreignStage.Readback.Code);
            Assert.Null(foreignStage.Stage);
            var differentItem = Approve(approved.Manifest with
            {
                Files = [.. approved.Manifest.Files.Select(file => file.FileId == shared.FileId
                    ? file with { StableItemIds = [Guid.NewGuid()] } : file)]
            });
            Assert.False(NativeReplicaMedia.MatchesBaseline(differentItem, baseline));
            var differentKey = NativeReplicaMediaOwner.Preview(receiver, differentItem, shared.FileId).File;
            var differentStage = await NativeReplicaMediaOwner.OpenStageAsync(receiver, differentItem, NativeReplicaMedia.Start(differentKey), token);
            Assert.Equal("native-media-stage-owner-conflict", differentStage.Readback.Code);
            Assert.Null(differentStage.Stage);
            var corrupt = await NativeReplicaMediaOwner.OpenStageAsync(receiver, approved, checkpoint with { PrefixSha256 = Digest([99]) }, token);
            Assert.Equal("native-media-prefix-conflict", corrupt.Readback.Code);
            Assert.Null(corrupt.Stage);
            Assert.Equal(partialBefore, StageFingerprints(receiver));

            var recovered = await NativeReplicaMediaOwner.OpenStageAsync(receiver, approved, checkpoint, token);
            using (var stage = Assert.IsType<NativeReplicaMediaStage>(recovered.Stage))
            using (var sender = await NativeReplicaMediaOwner.OpenSourceAsync(source, approved, shared.FileId, token))
            {
                Assert.Equal(checkpoint, stage.Checkpoint);
                var range = await sender.ReadAsync(preview.File, checkpoint.VerifiedBytes, audio.Length - (int)checkpoint.VerifiedBytes, token);
                var complete = await stage.AppendAsync(range, token);
                Assert.Equal(NativeReplicaMediaStatus.Conflict, stage.Publish(checkpoint, token).Status);
                var readback = stage.Publish(complete, token);
                Assert.Equal((NativeReplicaMediaStatus.Complete, (long)audio.Length, Digest(audio)), (readback.Status, readback.VerifiedBytes, readback.Sha256));
            }
            Assert.Equal(audio, await File.ReadAllBytesAsync(Path.Combine(receiver, "shared.flac"), token));
            var reused = NativeReplicaMediaOwner.Preview(receiver, approved, shared.FileId);
            Assert.Equal(NativeReplicaMediaStatus.Reused, reused.Status);
            Assert.False(NativeReplicaMedia.IsComplete(approved, [reused]));

            var missing = NativeReplicaMediaOwner.Preview(receiver, approved, competing.FileId);
            var next = await NativeReplicaMediaOwner.OpenStageAsync(receiver, approved, NativeReplicaMedia.Start(missing.File), token);
            using var competingStage = Assert.IsType<NativeReplicaMediaStage>(next.Stage);
            using var competingSource = await NativeReplicaMediaOwner.OpenSourceAsync(source, approved, competing.FileId, token);
            var competingRange = await competingSource.ReadAsync(missing.File, 0, 3, token);
            var competingCheckpoint = await competingStage.AppendAsync(competingRange, token);
            await File.WriteAllBytesAsync(Path.Combine(receiver, "competing.flac"), [7, 8, 9], token);
            var blocked = competingStage.Publish(competingCheckpoint, token);
            Assert.Equal(NativeReplicaMediaStatus.Conflict, blocked.Status);
            Assert.False(NativeReplicaMedia.IsComplete(approved, [reused, blocked]));
            Assert.Equal([7, 8, 9], await File.ReadAllBytesAsync(Path.Combine(receiver, "competing.flac"), token));
            Assert.Equal(audio, await File.ReadAllBytesAsync(Path.Combine(source, "shared.flac"), token));
        }
        finally { directory.Delete(recursive: true); }
    }

    [Fact]
    public async Task PinnedSenderRejectsSameLengthChangeDuringTransferAndAtResume()
    {
        var token = TestContext.Current.CancellationToken;
        var directory = Directory.CreateTempSubdirectory("beets-native-replica-source-");
        try
        {
            var filename = Path.Combine(directory.FullName, "track.flac");
            var audio = Audio();
            await File.WriteAllBytesAsync(filename, audio, token);
            var baseline = Baseline(directory.FullName, directory.FullName, "track.flac");
            var approval = await NativeReplicaMediaOwner.CaptureManifestAsync(directory.FullName, baseline, token);
            var file = Assert.Single(approval.Manifest.Files);
            var original = NativeReplicaMediaOwner.Preview(directory.FullName, approval, file.FileId);
            Assert.True(NativeReplicaMedia.IsComplete(approval, [original]));
            var key = original.File;
            audio[^1] ^= 0xff;
            using (var sender = await NativeReplicaMediaOwner.OpenSourceAsync(directory.FullName, approval, file.FileId, token))
            {
                var chunkSize = NativeReplicaMediaSource.ChunkBytes;
                var initial = await sender.ReadAsync(key, 0, chunkSize, token);
                Assert.Equal(Digest(audio[..chunkSize]), initial.Sha256);
                if (OperatingSystem.IsLinux())
                {
                    await File.WriteAllBytesAsync(filename, audio, token);
                    await Assert.ThrowsAsync<InvalidDataException>(() => sender.ReadAsync(key, chunkSize, audio.Length - chunkSize, token));
                    Assert.Equal(initial.Sha256, (await sender.ReadAsync(key, 0, chunkSize, token)).Sha256);
                }
            }
            if (!OperatingSystem.IsLinux()) await File.WriteAllBytesAsync(filename, audio, token);
            await Assert.ThrowsAsync<InvalidDataException>(() => NativeReplicaMediaOwner.OpenSourceAsync(directory.FullName, approval, file.FileId, token));
        }
        finally { directory.Delete(recursive: true); }
    }

    private static NativeApprovedReplicaBaseline Baseline(string owner, string root, params string[] paths)
    {
        var key = new NativeReplicaOperationKey(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var local = Guid.NewGuid();
        var locations = new NativeLibraryLocations(Path.Combine(owner, "config.yaml"), NativeReplicaProvisioning.CatalogPath(owner, key, local), root);
        var rows = paths.Select((path, index) => new NativeReplicaBaselineEntry(Guid.NewGuid(), null,
            new NativeEntityRecord(NativeEntityKind.Item, index + 1, $"Fixture {index}", "", "", "", null, path, "", 0, 0, 0, 0, "", []))).ToArray();
        var intent = new NativeReplicaProvisioningIntent(1, key, local, Digest([77]), 0, owner, locations, rows);
        return new(intent, NativeReplicaProvisioning.ComputeDigest(intent));
    }

    private static NativeApprovedReplicaMedia Approve(NativeReplicaMediaManifest manifest) => new(manifest, NativeReplicaMedia.ComputeDigest(manifest));

    private static string[] StageFingerprints(string root) => Directory.EnumerateFiles(root, "*.part", SearchOption.AllDirectories)
        .Order(StringComparer.Ordinal).Select(path => Digest(File.ReadAllBytes(path))).ToArray();

    private static byte[] Audio() => Enumerable.Range(0, NativeReplicaMediaSource.ChunkBytes + 5).Select(index => (byte)(index % 251)).ToArray();

    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
