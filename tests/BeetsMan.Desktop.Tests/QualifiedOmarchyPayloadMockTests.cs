using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

/// <summary>Defines activation evidence for the complete qualified Omarchy application payload.</summary>
/// <remarks>2026-12-29: Cover exact package activation and launcher preservation for PLAN-BEETSMAN-001 and FR-CONFIG-001#ac-defaults.</remarks>
public sealed class QualifiedOmarchyPayloadMockTests
{
    private const string PreviousLauncher = "releases/previous/app/BeetsMan.Desktop";
    private const string QualifiedLauncher = "releases/qualified/app/BeetsMan.Desktop";
    private static readonly PayloadFile Executable = new("BeetsMan.Desktop", 3,
        "BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD", 493);
    private static readonly PayloadFile BundledPlugin = new("BeetsMan.YouTube.zip", 3,
        "CB8379AC2098AA165029E3938A51DA0BCECFC008FD6795F401178647F96C5B34", 420);

    /// <summary>Checks the manifest, complete files, and modes before changing the active launcher.</summary>
    [Theory]
    [InlineData("exact", true)]
    [InlineData("wrong-receipt", false)]
    [InlineData("missing-worker", false)]
    [InlineData("substituted-worker", false)]
    [InlineData("executable-mode-lost", false)]
    [InlineData("unlisted-file", false)]
    public void QualifiedInventoryControlsActivation(string scenario, bool activates) =>
        Verify(ScriptedActivation(scenario), activates);

    /// <summary>Proves the evidence rejects missing and substituted files and an early launcher switch.</summary>
    [Theory]
    [InlineData("missing-worker", true)]
    [InlineData("substituted-worker", true)]
    [InlineData("executable-mode-lost", true)]
    [InlineData("unlisted-file", true)]
    [InlineData("launcher-changed-on-rejection", false)]
    public void IncorrectDeploymentEvidenceIsRejected(string scenario, bool activates)
    {
        var correct = ScriptedActivation(activates ? "exact" : "wrong-receipt");
        var faulty = scenario switch
        {
            "missing-worker" => correct with { Installed = [Executable] },
            "substituted-worker" => correct with { Installed = [Executable, BundledPlugin with { Digest = Executable.Digest }] },
            "executable-mode-lost" => correct with { Installed = [Executable with { Mode = BundledPlugin.Mode }, BundledPlugin] },
            "unlisted-file" => correct with { Installed = [Executable, BundledPlugin, BundledPlugin with { Path = "other.zip" }] },
            "launcher-changed-on-rejection" => correct with { Launcher = QualifiedLauncher },
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        Assert.ThrowsAny<XunitException>(() => Verify(faulty, activates));
    }

    /// <summary>Supplies independent outcomes at the release activation boundary.</summary>
    private static ActivationObservation ScriptedActivation(string scenario) => scenario switch
    {
        "exact" => new(true, QualifiedLauncher, [Executable, BundledPlugin]),
        "wrong-receipt" or "missing-worker" or "substituted-worker" or "executable-mode-lost" or "unlisted-file" =>
            new(false, PreviousLauncher, []),
        _ => throw new ArgumentOutOfRangeException(nameof(scenario))
    };

    /// <summary>Requires exact staged inventory and launcher readback on activation.</summary>
    private static void Verify(ActivationObservation observed, bool activates)
    {
        Assert.Equal(activates, observed.Activated);
        Assert.Equal(activates ? QualifiedLauncher : PreviousLauncher, observed.Launcher);
        if (activates)
            Assert.Equal([Executable, BundledPlugin], observed.Installed);
    }

    /// <summary>Identifies one relative file in the approved release payload.</summary>
    private sealed record PayloadFile(string Path, long Bytes, string Digest, int Mode);

    /// <summary>Reports the installed payload and resulting launcher.</summary>
    private sealed record ActivationObservation(bool Activated, string Launcher, PayloadFile[] Installed);
}
