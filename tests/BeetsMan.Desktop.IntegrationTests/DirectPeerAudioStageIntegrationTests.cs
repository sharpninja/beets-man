using System.Security.Cryptography;
using BeetsMan.Desktop.Adapters.PeerSync;
using Xunit;
using static BeetsMan.Testing.DirectPeerAudioStageAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Exercises real staged media bytes and durable restart checkpoints.</summary>
/// <remarks>2026-11-30: Bind the receiver storage behavior from TEST-PEERSYNC-001.</remarks>
public sealed class DirectPeerAudioStageIntegrationTests
{
    [Fact]
    public async Task ReopenedStageKeepsOnlyVerifiedPrefixAndAcceptsExactContent()
    {
        var token = TestContext.Current.CancellationToken;
        var working = Directory.CreateTempSubdirectory("beetsman-peer-audio-");
        try
        {
            var path = Path.Combine(working.FullName, "transfer.part");
            var digest = Digest(Expected);
            var content = new DirectPeerAudioContent(Expected.Length, digest);
            DirectPeerAudioOffset checkpoint;
            await using (var initial = Stream(path))
            using (var stage = await DirectPeerAudioStage.OpenAsync(initial, content, DirectPeerAudioOffset.Empty, token))
            {
                checkpoint = await stage.AppendAsync(Range(0, Expected[..3]), token);
                await stage.AppendAsync(Range(3, Expected[3..4]), token);
                Assert.Equal(4, initial.Length);
            }

            byte[] retained;
            bool offset, chunk, length, final;
            await using (var resumed = Stream(path))
            using (var stage = await DirectPeerAudioStage.OpenAsync(resumed, content, checkpoint, token))
            {
                retained = new byte[checked((int)resumed.Length)];
                resumed.Position = 0;
                await resumed.ReadExactlyAsync(retained, token);
                offset = await RejectRangeAsync(stage, Range(4, Expected[3..]));
                chunk = await RejectRangeAsync(stage, Range(3, Expected[3..]) with { Digest = Digest([10]) });
                length = await RejectRangeAsync(stage, Range(3, Expected[2..]));
                final = await RejectRangeAsync(stage, Range(3, [4, 5, 6, 7, 8]));
                Assert.Equal(checkpoint.VerifiedBytes, resumed.Length);
                Assert.Equal(checkpoint, stage.Offset);
            }

            var corruptPath = Path.Combine(working.FullName, "corrupt.part");
            await File.WriteAllBytesAsync(corruptPath, [99, 26, 45], token);
            await using var corrupt = Stream(corruptPath);
            var badPrefix = await Assert.ThrowsAsync<InvalidDataException>(() => DirectPeerAudioStage.OpenAsync(corrupt, content, checkpoint, token));
            Assert.Equal(3, corrupt.Length);

            await using var retry = Stream(path);
            using var recovered = await DirectPeerAudioStage.OpenAsync(retry, content, checkpoint, token);
            var completed = await recovered.AppendAsync(Range(3, Expected[3..]), token);
            retry.Position = 0;
            var bytes = new byte[checked((int)retry.Length)];
            await retry.ReadExactlyAsync(bytes, token);
            Verify(new(retained, bytes, completed.VerifiedBytes, completed.PrefixDigest, recovered.IsComplete,
                offset, chunk, length, badPrefix is not null, final), digest);

            async Task<bool> RejectRangeAsync(DirectPeerAudioStage stage, DirectPeerAudioRange range) =>
                await Assert.ThrowsAsync<InvalidDataException>(() => stage.AppendAsync(range, token)) is not null;
        }
        finally { working.Delete(recursive: true); }
    }

    private static FileStream Stream(string path) => new(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None,
        bufferSize: 4096, useAsync: true);

    private static DirectPeerAudioRange Range(long offset, byte[] bytes) => new(offset, [.. bytes], Digest(bytes));

    private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
