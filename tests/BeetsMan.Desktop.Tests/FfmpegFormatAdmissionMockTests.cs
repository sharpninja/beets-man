using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.FfmpegFormatAdmissionContract;
using static BeetsMan.Testing.FfmpegPairReadinessAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Exercises disjoint encoder and muxer listings, fallback, transactional setup and retained stream copy.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-runtime-capabilities and ac-wix-ffmpeg, TEST-MEDIAWORKFLOW-001#ac-mock-then-bind.</remarks>
public sealed class FfmpegFormatAdmissionMockTests
{
    private static readonly Pair Earlier = Files("first", 'A', 'B');
    private static readonly Pair Later = Files("later", 'C', 'D');
    private static readonly Pair ExistingManaged = Files("tools/bin", 'E', 'F');
    private static readonly Pair IncompatiblePayload = Files("tools/bin", '1', '2');
    private static readonly Pair UsablePayload = Files("tools/bin", '3', '4');

    [Theory]
    [InlineData("desktop", "unrelated")]
    [InlineData("desktop", "crossed")]
    [InlineData("reuse", "unrelated")]
    [InlineData("reuse", "crossed")]
    [InlineData("bundle", "unrelated")]
    [InlineData("bundle", "crossed")]
    [InlineData("download", "unrelated")]
    [InlineData("download", "crossed")]
    public void RejectsDisjointFormatsAndKeepsWorkingPaths(string route, string encoderCase)
    {
        var scenario = Create(route, encoderCase);
        VerifyResult(scenario, Observe(scenario, admitDisjoint: false));

        var rejection = Assert.ThrowsAny<XunitException>(() => VerifyResult(scenario, Observe(scenario, admitDisjoint: true)));
        Assert.Contains(scenario.UsesArchive ? "exact actionable failure" : "exact executable and probe",
            rejection.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DetectsRemovingSupportedStreamCopyWhenOneEncodingPairRemains()
    {
        var scenario = Create("desktop", "crossed");
        var actual = Observe(scenario, admitDisjoint: false);
        VerifyResult(scenario, actual);
        var rejection = Assert.ThrowsAny<XunitException>(() => VerifyResult(scenario, actual with { StreamCopies = ["flac:flac"] }));
        Assert.Contains("mp3:mp3", rejection.Message, StringComparison.Ordinal);
    }

    private static Evidence Observe(Scenario scenario, bool admitDisjoint)
    {
        var owner = new ToolOwner(admitDisjoint);
        if (scenario.UsesArchive)
        {
            owner.Add(ExistingManaged, scenario.Incompatible);
            var installed = owner.Install(scenario.Route, IncompatiblePayload, scenario.Incompatible);
            var first = owner.Reads.ToArray();
            owner.Reads.Clear();
            var retried = owner.Install(scenario.Route, UsablePayload, Valid);
            return new(IncompatiblePayload, UsablePayload, ExistingManaged, installed, retried, first, owner.Reads.ToArray(),
                [], [], owner.Sources.ToArray());
        }

        owner.Add(Earlier, scenario.Incompatible);
        owner.Add(Later, Valid);
        var selected = owner.Discover([Earlier.Encoder, Later.Encoder], permitWrongReadback: true);
        var retained = scenario.IsReuse ? Later : null;
        if (scenario.IsReuse)
            selected = owner.Discover([Earlier.Encoder, Later.Encoder], permitWrongReadback: true);
        return new(Earlier, Later, retained, new(selected, retained, retained is null ? null : owner.Read(Later.Encoder).Files,
                null, scenario.IsReuse, 0),
            null, owner.Reads.ToArray(), [], owner.Encodings(selected), owner.CopyRules(selected), []);
    }

    private static Pair Files(string prefix, char encoder, char probe) =>
        new(prefix + "/ffmpeg", new string(encoder, 64), prefix + "/ffprobe", new string(probe, 64));

    private sealed class ToolOwner(bool admitDisjoint)
    {
        private readonly Dictionary<string, (Pair Files, Listings Formats)> installed = new(StringComparer.Ordinal);
        internal List<ObservedListings> Reads { get; } = [];
        internal List<string> Sources { get; } = [];

        internal void Add(Pair files, Listings formats) => installed[files.Encoder] = (files, formats);

        internal (Pair Files, Listings Formats) Read(string encoder) => installed[encoder];

        internal Pair? Discover(string[] paths, bool permitWrongReadback = false)
        {
            foreach (var path in paths)
            {
                var observed = Read(path);
                Reads.Add(new(path, observed.Formats));
                if ((admitDisjoint && permitWrongReadback) || Encodings(observed.Files).Length > 0)
                    return observed.Files;
            }
            return null;
        }

        // This local availability owner independently matches the two fixture combinations.
        internal string[] Encodings(Pair? selected) =>
            selected is { } pair && Allows(pair, "flac", "flac") ? ["flac:flac"] : [];

        internal string[] CopyRules(Pair? selected) => selected is null ? [] :
            Read(selected.Encoder).Formats.Muxers.Select(muxer => muxer + ":" + muxer).ToArray();

        private bool Allows(Pair pair, string encoder, string muxer) => Read(pair.Encoder).Formats.Encoders.Contains(encoder, StringComparer.Ordinal) &&
            Read(pair.Encoder).Formats.Muxers.Contains(muxer, StringComparer.Ordinal);

        internal Observation Install(string route, Pair payload, Listings formats)
        {
            var before = Read(payload.Encoder);
            if (Discover([payload.Encoder]) is { } ready)
                return new(ready, before.Files, Read(payload.Encoder).Files, null, true, 0);

            Sources.Add(route);
            Add(payload, formats);
            var selected = Discover([payload.Encoder], permitWrongReadback: true);
            if (selected is not null)
                return new(selected, before.Files, Read(payload.Encoder).Files, null, false, 1);

            Add(before.Files, before.Formats);
            return new(null, before.Files, Read(payload.Encoder).Files, FinalDiscoveryFailure, false, 1);
        }
    }
}
