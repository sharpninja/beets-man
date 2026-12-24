using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.FfmpegPairReadinessAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Exercises FFmpeg and FFprobe readiness with independent test-owned binary and acquisition observations.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-runtime-capabilities and ac-wix-ffmpeg, TEST-MEDIAWORKFLOW-001#ac-mock-then-bind.</remarks>
public sealed class FfmpegPairReadinessMockTests
{
    private static readonly Pair First = new("early/ffmpeg", new string('A', 64), "early/ffprobe", new string('B', 64));
    private static readonly Pair Usable = new("installed/ffmpeg", new string('C', 64), "installed/ffprobe", new string('D', 64));
    private static readonly Pair Owned = new("owned/bin/ffmpeg.exe", new string('E', 64), "owned/bin/ffprobe.exe", new string('F', 64));
    private static readonly Pair Previous = Owned with { EncoderSha256 = new('1', 64), ProbeSha256 = new('2', 64) };

    [Theory]
    [InlineData("absent")]
    [InlineData("wrong-tool")]
    [InlineData("unlaunchable")]
    [InlineData("changed")]
    public void DesktopSkipsUnreadyProbe(string fault)
    {
        var ports = new PairPorts(First, fault);
        ports.Add(Usable);
        var selected = ports.Discover(["early/ffmpeg", "installed/ffmpeg"]);
        Verify(Usable, null, null, false, 0, new(selected, null, null, null, false, 0));
        Assert.Equal(new[] { First.Probe, Usable.Probe }, ports.Probes);
        Assert.Contains("exact executable and probe", Assert.ThrowsAny<XunitException>(() =>
            Verify(Usable, null, null, false, 0, new(First, null, null, null, false, 0))).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ExistingPairIsReusedWithoutTouchingEitherFile()
    {
        var ports = new PairPorts(Usable);
        var observed = ports.Setup(Usable, Owned, "bundle", "valid");
        Verify(Usable, Usable, null, true, 0, observed);
        Assert.Equal(new[] { Usable.Probe, Usable.Probe }, ports.Probes);
        Assert.Contains("both owning files", Assert.ThrowsAny<XunitException>(() =>
            Verify(Usable, Usable, null, true, 0, observed with { After = Usable with { ProbeSha256 = Previous.ProbeSha256 } })).Message,
            StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("bundle")]
    [InlineData("download")]
    public void PairedPayloadRequiresBothMembersAndIndependentReadback(string source)
    {
        var ports = new PairPorts(Previous, "unlaunchable");
        var missing = ports.Setup(Previous, Owned, source, "single-member");
        Verify(null, Previous, "ffmpeg-manifest-invalid", false, 0, missing);
        Assert.Empty(ports.Probes);

        var accepted = ports.Setup(Previous, Owned, source, "valid");
        Verify(Owned, Previous, null, false, 1, accepted);
        Assert.Equal(source, Assert.Single(ports.Sources));
        Assert.Equal(new[] { Previous.Probe, Owned.Probe }, ports.Probes);
        Assert.Contains("exact executable and probe", Assert.ThrowsAny<XunitException>(() =>
            Verify(Owned, Previous, null, false, 1, accepted with { Selected = Owned with { ProbeSha256 = Previous.ProbeSha256 } })).Message,
            StringComparison.Ordinal);
    }

    [Fact]
    public void FailedFinalProbeReadbackRestoresThePreviousPair()
    {
        var ports = new PairPorts(Previous, "unlaunchable");
        var actual = ports.Setup(Previous, Owned, "bundle", "changed");
        Verify(null, Previous, "compatible-encoder-discovery-failed", false, 1, actual);
        Assert.Equal(new[] { Previous.Probe, Owned.Probe }, ports.Probes);
        Assert.Contains("both owning files", Assert.ThrowsAny<XunitException>(() =>
            Verify(null, Previous, "compatible-encoder-discovery-failed", false, 1, actual with { After = Owned })).Message,
            StringComparison.Ordinal);
    }

    private sealed class PairPorts
    {
        private readonly Dictionary<string, (Pair Files, string Kind)> binaries = new(StringComparer.Ordinal);
        internal List<string> Probes { get; } = [];
        internal List<string> Sources { get; } = [];

        internal PairPorts(Pair earlier, string kind = "valid") => Add(earlier, kind);

        internal void Add(Pair pair, string kind = "valid") => binaries[pair.Encoder] = (pair, kind);

        internal Pair? Discover(string[] paths)
        {
            foreach (var path in paths)
            {
                if (!binaries.TryGetValue(path, out var item))
                    continue;
                Probes.Add(item.Files.Probe);
                if (string.Equals(item.Kind, "valid", StringComparison.Ordinal))
                    return item.Files;
            }
            return null;
        }

        internal Observation Setup(Pair prior, Pair payload, string source, string payloadKind)
        {
            if (string.Equals(payloadKind, "single-member", StringComparison.Ordinal))
                return new(null, prior, Read(prior), "ffmpeg-manifest-invalid", false, 0);
            if (Discover([prior.Encoder]) is { } available)
                return new(Discover([available.Encoder]), prior, Read(prior), null, true, 0);

            Sources.Add(source);
            var previous = binaries[prior.Encoder];
            Add(payload, payloadKind);
            var runtime = Discover([payload.Encoder]);
            if (runtime is not null)
                return new(runtime, prior, Read(payload), null, false, 1);

            binaries[prior.Encoder] = previous;
            return new(null, prior, Read(prior), "compatible-encoder-discovery-failed", false, 1);
        }

        private Pair Read(Pair files) => binaries[files.Encoder].Files;
    }
}
