using Xunit;

namespace BeetsMan.Desktop.Tests;

/// <summary>Checks worker and installer observations for the reviewed Windows setup routes.</summary>
/// <remarks>2026-12-12: FR-MEDIAWORKFLOW-001#ac-wix-ffmpeg, TR-MEDIAWORKFLOW-ARCH-001#ac-contract,
/// and TEST-MEDIAWORKFLOW-001#ac-mock-then-bind use one oracle for simulated interactions and native qualification.</remarks>
internal static class WindowsFfmpegSetupAssertions
{
    internal enum State { Ready, SetupFailed, AppRemoved }
    internal enum Step { SetupProbe, Reuse, BundleRead, Download, ValidatePayload, InstallPayload, AppDiscovery, RemoveApp }

    internal sealed record Binary(string Path, string Sha256);
    internal sealed record Runtime(Binary Binary, string[] Encoders, string[] Containers);
    internal sealed record Interaction(Step Action, string Subject, string? Sha256 = null);
    internal sealed record Issue(string Code, string Recovery);

    internal sealed record Observation(
        string PackageFormat,
        string PackageBuilder,
        State State,
        Binary? ExistingAfter,
        string SettingsAfter,
        Runtime? AppRuntime,
        Issue? SetupIssue,
        Interaction[] Interactions);

    /// <summary>Compares independent expected state and chronological effects to the observed installer and app behavior.</summary>
    internal static void Verify(Observation expected, Observation actual)
    {
        Assert.True(string.Equals(expected.PackageFormat, actual.PackageFormat, StringComparison.Ordinal)
            && string.Equals(expected.PackageBuilder, actual.PackageBuilder, StringComparison.Ordinal),
            "Windows package must be an MSI built with WiX.");
        VerifySetupEffects(expected, actual);
    }

    /// <summary>Checks actual setup and discovery effects before native MSI inspection is available.</summary>
    internal static void VerifySetupEffects(Observation expected, Observation actual)
    {
        Assert.True(expected.ExistingAfter == actual.ExistingAfter,
            "Existing FFmpeg installation must retain the same path and bytes.");
        Assert.True(string.Equals(expected.SettingsAfter, actual.SettingsAfter, StringComparison.Ordinal),
            "Existing app settings must be preserved.");
        Assert.True(expected.State == actual.State, "Installer must only report readiness after verified app discovery.");
        Assert.True(expected.Interactions.SequenceEqual(actual.Interactions),
            "Installer interactions must preserve exact source, verification order, target, and independent post-setup discovery.");
        Assert.True(expected.SetupIssue == actual.SetupIssue,
            "Setup failure must retain the exact actionable reason and recovery choice.");

        if (expected.AppRuntime is not { } expectedRuntime)
        {
            Assert.True(actual.AppRuntime is null, "Setup must not report an unverified app runtime.");
            return;
        }

        Assert.True(actual.AppRuntime is { } observed && expectedRuntime.Binary == observed.Binary
            && expectedRuntime.Encoders.ToHashSet(StringComparer.Ordinal).SetEquals(observed.Encoders)
            && expectedRuntime.Containers.ToHashSet(StringComparer.Ordinal).SetEquals(observed.Containers),
            "Independent app discovery must report the selected executable and its observed encoder and container capabilities.");
    }
}
