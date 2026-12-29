using System.Runtime.ExceptionServices;
using BeetsMan.MediaSetup;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class FfmpegPairReadinessBindingTests
{
    /// <summary>Exercises real Windows denial of either directory rename through setup dispatch and fresh recovery.</summary>
    /// <remarks>2026-12-28: TEST-MEDIAWORKFLOW-001#ac-windows-rollback-retry observes bounded retries, exact prior bytes, and successful recovery on the same root.</remarks>
    [Theory]
    [Trait("Platform", "Windows")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task WindowsPostPublicationRollbackDenialPreservesOwnedPairAndRecovery(bool denyPriorRestore, bool persistent)
    {
        using var fixture = new Fixture();
        var manifest = fixture.SeedManifest(hosted: false, completeManifest: true, completeArchive: true);
        var earlier = fixture.SeedPriorPairWithUnusableProbe();
        var prior = new RollbackPairDigests(earlier.EncoderSha256, earlier.ProbeSha256);
        var destination = Path.GetDirectoryName(fixture.Managed)!;
        var retained = destination + ".previous";
        var deniedDirectory = denyPriorRestore ? retained : destination;
        var expectedDenials = persistent ? 151 : 2;
        const string ownerMarker = ".beets-man-ffmpeg.json";
        FileStream? held = null;
        var failures = new HashSet<IOException>(ReferenceEqualityComparer.Instance);
        var codes = new List<int>();

        void ObserveDenial(object? sender, FirstChanceExceptionEventArgs args)
        {
            if (held is null || args.Exception is not IOException denial ||
                (denial.HResult & 0xffff) is not (5 or 32 or 33 or 1224) ||
                !denial.Message.Contains($"'{deniedDirectory}'", StringComparison.OrdinalIgnoreCase) ||
                denial.StackTrace?.Contains("System.IO.FileSystem.MoveDirectory", StringComparison.Ordinal) != true ||
                !failures.Add(denial))
                return;

            codes.Add(denial.HResult & 0xffff);
            if (!persistent && codes.Count == expectedDenials)
            {
                held.Dispose();
                held = null;
            }
        }

        fixture.AfterInstall = () =>
        {
            File.AppendAllText(fixture.ManagedProbe, "Different after installation.");
            held = File.Open(Path.Combine(deniedDirectory, ownerMarker), FileMode.Open, FileAccess.Read, FileShare.Read);
        };
        FfmpegSetupResult rejected;
        AppDomain.CurrentDomain.FirstChanceException += ObserveDenial;
        try
        {
            rejected = await fixture.DispatchAsync(manifest, []);
        }
        finally
        {
            AppDomain.CurrentDomain.FirstChanceException -= ObserveDenial;
            held?.Dispose();
        }

        Assert.Null(rejected.Runtime);
        Assert.Equal(persistent, Directory.Exists(retained));
        var restoredOrRetained = ReadRollbackDigests(persistent ? retained : destination);
        fixture.AfterInstall = null;
        RollbackPairDigests? recoveredBeforeSetupProbe = null;
        var retry = await fixture.DispatchAsync(manifest, [], onObservation: step =>
        {
            if (step.Step == FfmpegSetupStep.SetupProbe && string.Equals(step.Subject, fixture.Managed, StringComparison.Ordinal))
                recoveredBeforeSetupProbe = ReadRollbackDigests(destination);
        });
        var expected = fixture.ExpectedManaged;
        var verified = retry.Runtime?.Files;
        var reprovisioned = !retry.Reused && retry.ErrorCode is null && verified is not null &&
            string.Equals(expected.Encoder, verified.ExecutablePath, StringComparison.Ordinal) &&
            string.Equals(expected.EncoderSha256, verified.Sha256, StringComparison.Ordinal) &&
            string.Equals(expected.Probe, verified.ProbeExecutablePath, StringComparison.Ordinal) &&
            string.Equals(expected.ProbeSha256, verified.ProbeSha256, StringComparison.Ordinal);

        AssertRollbackDispatch(prior, expectedDenials, persistent,
            new(codes.Count, rejected.ErrorCode, rejected.Recovery, restoredOrRetained, recoveredBeforeSetupProbe,
                reprovisioned, Directory.Exists(retained)));
        TestContext.Current.TestOutputHelper?.WriteLine(
            $"Windows setup rollback: move={(denyPriorRestore ? "restore-prior" : "park-rejected")}, persistent={persistent}, denials={codes.Count}, " +
            $"codes={string.Join(",", codes.Distinct())}, result={rejected.ErrorCode}, recovery={rejected.Recovery}, " +
            $"encoder={restoredOrRetained?.Encoder}, probe={restoredOrRetained?.Probe}, fresh setup recovered and reprovisioned.");
    }

    /// <summary>Reads both prior files at the setup-owned directory observed by the integration test.</summary>
    /// <remarks>2026-12-28: TEST-MEDIAWORKFLOW-001#ac-windows-rollback-retry observes actual filesystem bytes at recovery.</remarks>
    private static RollbackPairDigests? ReadRollbackDigests(string directory)
    {
        var pair = ReadPair(Path.Combine(directory, "ffmpeg.exe"), Path.Combine(directory, "ffprobe.exe"));
        return pair is null ? null : new(pair.EncoderSha256, pair.ProbeSha256);
    }

    /// <summary>Checks that the setup-level rollback assertions reject missing or incorrect evidence.</summary>
    /// <remarks>2026-12-28: TEST-MEDIAWORKFLOW-001#ac-windows-rollback-retry requires the original result, both owned file digests, and fresh setup recovery.</remarks>
    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, "missing denial")]
    [InlineData(true, "short retry budget")]
    [InlineData(false, "wrong setup error")]
    [InlineData(true, "wrong recovery action")]
    [InlineData(false, "changed encoder")]
    [InlineData(true, "changed probe")]
    [InlineData(true, "pair not recovered before inspection")]
    [InlineData(false, "retry failed")]
    [InlineData(true, "retained directory left after retry")]
    public void RollbackDenialAssertionsRejectIncompleteDispatchEvidence(bool persistent, string? defect)
    {
        var prior = new RollbackPairDigests("prior encoder", "prior probe");
        var expectedDenials = persistent ? 151 : 2;
        var observation = new RollbackDispatchObservation(
            defect is "missing denial" or "short retry budget" ? expectedDenials - 1 : expectedDenials,
            defect == "wrong setup error" ? null : persistent ? "ffmpeg-provision-failed" : "compatible-encoder-discovery-failed",
            defect == "wrong recovery action" ? null : persistent ? "repair-setup" : "repair-or-select-usable-ffmpeg",
            new(defect == "changed encoder" ? "other encoder" : prior.Encoder, defect == "changed probe" ? "other probe" : prior.Probe),
            defect == "pair not recovered before inspection" ? null : prior,
            defect != "retry failed", defect == "retained directory left after retry");
        if (defect is null)
            AssertRollbackDispatch(prior, expectedDenials, persistent, observation);
        else
            Assert.ThrowsAny<XunitException>(() => AssertRollbackDispatch(prior, expectedDenials, persistent, observation));
    }

    /// <summary>Verifies the observable rollback result and recovery on the same application root.</summary>
    /// <remarks>2026-12-28: TEST-MEDIAWORKFLOW-001#ac-windows-rollback-retry keeps the same assertions across scripted and native observations.</remarks>
    private static void AssertRollbackDispatch(RollbackPairDigests prior, int expectedDenials, bool persistent,
        RollbackDispatchObservation observation)
    {
        Assert.Equal(expectedDenials, observation.Denials);
        Assert.Equal(persistent ? "ffmpeg-provision-failed" : "compatible-encoder-discovery-failed", observation.ErrorCode);
        Assert.Equal(persistent ? "repair-setup" : "repair-or-select-usable-ffmpeg", observation.Recovery);
        Assert.Equal(prior, observation.RestoredOrRetained);
        Assert.Equal(prior, observation.RecoveredBeforeSetupProbe);
        Assert.True(observation.Reprovisioned);
        Assert.False(observation.RetainedAfterRetry);
    }

    /// <summary>Records the independent digests of both owned FFmpeg files.</summary>
    /// <remarks>2026-12-28: TEST-MEDIAWORKFLOW-001#ac-windows-rollback-retry distinguishes partial restoration from complete restoration.</remarks>
    private sealed record RollbackPairDigests(string Encoder, string Probe);

    /// <summary>Records observed denial, setup result, prior-pair recovery, and final retry state.</summary>
    /// <remarks>2026-12-28: TEST-MEDIAWORKFLOW-001#ac-windows-rollback-retry verifies outcomes at the setup action boundary.</remarks>
    private sealed record RollbackDispatchObservation(int Denials, string? ErrorCode, string? Recovery,
        RollbackPairDigests? RestoredOrRetained, RollbackPairDigests? RecoveredBeforeSetupProbe,
        bool Reprovisioned, bool RetainedAfterRetry);
}
