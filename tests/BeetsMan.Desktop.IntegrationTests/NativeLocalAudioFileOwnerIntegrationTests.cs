using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed class NativeLocalAudioFileOwnerIntegrationTests
{
    /// <summary>Verifies one separately approved physical deletion while preserving independently owned bytes.</summary>
    /// <remarks>2026-12-05: TEST-LIBRARYREPLICA-001#ac-mock-then-bind observes exact reviewed file disappearance and unrelated file preservation.</remarks>
    [Fact]
    public async Task DeletesOnlyTheExactReviewedAudioAndDoesNotAcceptAbsentReplay()
    {
        using var files = new AudioFiles();
        var token = TestContext.Current.CancellationToken;
        var owner = new NativeLocalAudioFileOwner();
        var approved = await files.ReviewAsync(owner, token);

        Assert.Equal(NativeLocalAudioDeletionStatus.Deleted, (await owner.DeleteAsync(approved, Unclaimed, token)).Status);
        Assert.False(File.Exists(files.Reviewed));
        Assert.Empty(files.Quarantined());
        Assert.Equal(AudioFiles.PrivateBytes, await File.ReadAllBytesAsync(files.Unrelated, token));
        Assert.Equal(NativeLocalAudioDeletionStatus.UnattributedAbsence,
            (await owner.DeleteAsync(approved, Unclaimed, token)).Status);
    }

    /// <summary>Verifies that a remaining native reference or unavailable readback always preserves audio.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-local-review revalidates the exact owner before quarantine and immediately before deletion.</remarks>
    [Theory]
    [InlineData(false, NativeLocalAudioClaimState.Claimed, NativeLocalAudioDeletionStatus.PathClaimed)]
    [InlineData(true, NativeLocalAudioClaimState.Claimed, NativeLocalAudioDeletionStatus.PathClaimed)]
    [InlineData(true, NativeLocalAudioClaimState.Unverified, NativeLocalAudioDeletionStatus.Unavailable)]
    public async Task NativeClaimStopsDeletionAndRestoresTheVerifiedOriginal(bool afterQuarantine,
        NativeLocalAudioClaimState claim, NativeLocalAudioDeletionStatus expected)
    {
        using var files = new AudioFiles();
        var token = TestContext.Current.CancellationToken;
        var owner = new NativeLocalAudioFileOwner();
        var approved = await files.ReviewAsync(owner, token);
        var calls = 0;

        var result = await owner.DeleteAsync(approved,
            _ => Task.FromResult(++calls == 1 && afterQuarantine ? NativeLocalAudioClaimState.Unclaimed : claim), token);

        Assert.Equal(expected, result.Status);
        Assert.Equal(afterQuarantine ? 2 : 1, calls);
        Assert.Empty(files.Quarantined());
        Assert.Equal(AudioFiles.ReviewedBytes, await File.ReadAllBytesAsync(files.Reviewed, token));
        Assert.Equal(AudioFiles.PrivateBytes, await File.ReadAllBytesAsync(files.Unrelated, token));
    }

    /// <summary>Rejects an identical-byte different file and changes that occur while checking catalog ownership.</summary>
    /// <remarks>2026-12-05: TEST-LIBRARYREPLICA-001#ac-mock-then-bind does not accept a replacement as the independently approved file.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ByteIdenticalCompetingFileIsPreserved(bool duringFirstCatalogCheck)
    {
        using var files = new AudioFiles();
        var token = TestContext.Current.CancellationToken;
        var owner = new NativeLocalAudioFileOwner();
        var approved = await files.ReviewAsync(owner, token);
        var replacement = Path.Combine(files.Root, "replacement.flac");
        await File.WriteAllBytesAsync(replacement, AudioFiles.ReviewedBytes, token);
        if (!duringFirstCatalogCheck)
            ReplaceSyntheticFile();

        var result = await owner.DeleteAsync(approved, _ =>
        {
            if (duringFirstCatalogCheck)
                ReplaceSyntheticFile();
            return Unclaimed(token);
        }, token);

        Assert.Equal(NativeLocalAudioDeletionStatus.Changed, result.Status);
        var current = Assert.IsType<Outcome<NativeLocalAudioFingerprint>.Success>(await owner.InspectAsync(files.Root, AudioFiles.Relative, token)).Value;
        Assert.Equal(approved.Fingerprint.Sha256, current.Sha256);
        Assert.NotEqual(approved.Fingerprint.FileIdentity, current.FileIdentity);
        Assert.Empty(files.Quarantined());
        Assert.Equal(AudioFiles.PrivateBytes, await File.ReadAllBytesAsync(files.Unrelated, token));

        void ReplaceSyntheticFile()
        {
            File.Delete(files.Reviewed);
            File.Copy(replacement, files.Reviewed, overwrite: false);
        }
    }

    /// <summary>Resumes only an independently identified operation quarantine after simulated interruption.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation separates recovered file ownership, competing originals and unauthenticated absence.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestartPurgesOnlyAQuarantineOwnedByTheSameApprovedOperation(bool competingOriginal)
    {
        using var files = new AudioFiles();
        var token = TestContext.Current.CancellationToken;
        var owner = new NativeLocalAudioFileOwner();
        var approved = await files.ReviewAsync(owner, token);
        using var interruption = CancellationTokenSource.CreateLinkedTokenSource(token);
        var called = 0;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await owner.DeleteAsync(approved, _ =>
        {
            if (++called == 2)
                interruption.Cancel();
            interruption.Token.ThrowIfCancellationRequested();
            return Unclaimed(interruption.Token);
        }, interruption.Token));

        Assert.False(File.Exists(files.Reviewed));
        var quarantine = Assert.Single(files.Quarantined());
        Assert.Equal(AudioFiles.ReviewedBytes, await File.ReadAllBytesAsync(quarantine, token));
        var restarted = new NativeLocalAudioFileOwner();
        Assert.Equal(NativeLocalAudioDeletionStatus.UnattributedAbsence,
            (await restarted.DeleteAsync(approved with { OperationId = Guid.NewGuid() }, Unclaimed, token)).Status);
        if (competingOriginal)
            await File.WriteAllBytesAsync(files.Reviewed, AudioFiles.PrivateBytes, token);

        var result = await restarted.DeleteAsync(approved, Unclaimed, token);

        Assert.Equal(competingOriginal ? NativeLocalAudioDeletionStatus.Changed : NativeLocalAudioDeletionStatus.Deleted, result.Status);
        if (competingOriginal)
        {
            Assert.Equal(AudioFiles.PrivateBytes, await File.ReadAllBytesAsync(files.Reviewed, token));
            Assert.Equal(AudioFiles.ReviewedBytes, await File.ReadAllBytesAsync(Assert.Single(files.Quarantined()), token));
        }
        else
        {
            Assert.False(File.Exists(files.Reviewed));
            Assert.Empty(files.Quarantined());
        }
        Assert.Equal(AudioFiles.PrivateBytes, await File.ReadAllBytesAsync(files.Unrelated, token));
    }

    /// <summary>Refuses a substituted symlink without traversing it or altering its target.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-local-review reuses contained no-follow access when a replacement points outside the reviewed owner.</remarks>
    [Fact]
    public async Task SymbolicLinkReplacementLeavesItsTargetUntouched()
    {
        if (!OperatingSystem.IsLinux())
            return;
        using var files = new AudioFiles();
        var token = TestContext.Current.CancellationToken;
        var owner = new NativeLocalAudioFileOwner();
        var approved = await files.ReviewAsync(owner, token);
        File.Delete(files.Reviewed);
        File.CreateSymbolicLink(files.Reviewed, files.Unrelated);

        Assert.Equal(NativeLocalAudioDeletionStatus.Changed, (await owner.DeleteAsync(approved, Unclaimed, token)).Status);
        Assert.NotNull(new FileInfo(files.Reviewed).LinkTarget);
        Assert.Equal(AudioFiles.PrivateBytes, await File.ReadAllBytesAsync(files.Unrelated, token));
        Assert.Empty(files.Quarantined());
    }

    private static Task<NativeLocalAudioClaimState> Unclaimed(CancellationToken token) => Task.FromResult(NativeLocalAudioClaimState.Unclaimed);

    private sealed class AudioFiles : IDisposable
    {
        internal const string Relative = "reviewed/approved.flac";
        internal static readonly byte[] ReviewedBytes = [2, 3, 11, 5];
        internal static readonly byte[] PrivateBytes = [7, 13, 23];
        private readonly DirectoryInfo temporary = Directory.CreateTempSubdirectory("beets-native-local-delete-");

        internal AudioFiles()
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Reviewed)!);
            File.WriteAllBytes(Reviewed, ReviewedBytes);
            File.WriteAllBytes(Unrelated, PrivateBytes);
        }

        internal string Root => temporary.FullName;
        internal string Reviewed => Path.Combine(Root, "reviewed", "approved.flac");
        internal string Unrelated => Path.Combine(Root, "unrelated.flac");

        internal string[] Quarantined()
        {
            var directory = Path.Combine(Root, ".beetsman-peer");
            return Directory.Exists(directory) ? Directory.GetFiles(directory, "*.quarantine") : [];
        }

        internal async Task<NativeLocalAudioFileIntent> ReviewAsync(NativeLocalAudioFileOwner owner, CancellationToken token)
        {
            var preview = Assert.IsType<Outcome<NativeLocalAudioFingerprint>.Success>(await owner.InspectAsync(Root, Relative, token)).Value;
            return new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Root, preview);
        }

        public void Dispose() => temporary.Delete(recursive: true);
    }
}
