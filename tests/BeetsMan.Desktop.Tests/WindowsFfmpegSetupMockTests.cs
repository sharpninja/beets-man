using System.Security.Cryptography;
using System.Text;
using Xunit;
using Xunit.Sdk;
using static BeetsMan.Desktop.Tests.WindowsFfmpegSetupAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Proves the Task 4 Windows setup oracle with test-owned packages, media capabilities, and effects.</summary>
/// <remarks>2026-12-12: FR-MEDIAWORKFLOW-001#ac-wix-ffmpeg and TEST-MEDIAWORKFLOW-001#ac-mock-then-bind.
/// This fixture has no operating-system installer, tool execution, executable download, or network access.</remarks>
public sealed class WindowsFfmpegSetupMockTests
{
    private const string SystemPath = "Tools/ffmpeg/bin/ffmpeg.exe";
    private const string AppPath = "Program Files/Beets Man/tools/bin/ffmpeg.exe";
    private const string Bundle = "BeetsMan.Setup/ffmpeg.zip";
    private const string ApprovedDownload = "https://downloads.example.invalid/pinned/ffmpeg.zip";
    private const string PinnedArchive = "626BC511E577EB7327EC7D697E57027BD2173753402BAB6CDF91B45377314367";
    private const string Settings = "CADD7F7B16856F435652474EF4F81DE827856DC7B3D9806A7DB385D85EFFD01A";
    private static readonly Binary SystemFfmpeg = new(SystemPath, "87DEB63A7C65A12BB55CAC8A7F716EDEBE4FFF02DD16513EF50D5F28AE3C38A1");
    private static readonly Binary BrokenSystemFfmpeg = new(SystemPath, "0F95749B1CEE4B42500C68B96A65518924AEA0CF0E99275F79F8E405B3E72137");
    private static readonly Binary AppFfmpeg = new(AppPath, "EC65D6DD550B6B2E65C9860909695E9425832C8B5FA43A59820D9A44AD38DDB0");
    private static readonly Runtime ExpectedSystem = new(SystemFfmpeg, ["flac", "aac", "mp3"], ["flac", "mp4", "mp3"]);
    private static readonly Runtime ExpectedApp = new(AppFfmpeg, ["flac", "aac", "mp3"], ["flac", "mp4", "mp3"]);

    /// <summary>Exercises reuse, vetted acquisition, preservation on lifecycle changes, and actionable failures.</summary>
    [Theory]
    [InlineData("reuse")]
    [InlineData("offline-bundle")]
    [InlineData("approved-download")]
    [InlineData("repair-unusable")]
    [InlineData("upgrade")]
    [InlineData("uninstall")]
    [InlineData("missing-bundle")]
    [InlineData("download-unavailable")]
    [InlineData("bad-bundle-digest")]
    [InlineData("bad-download-digest")]
    [InlineData("installer-error")]
    [InlineData("no-app-encoders")]
    [InlineData("reuse-with-failed-app-probe")]
    [InlineData("app-finds-other-executable")]
    public void WixReusesOrProvisionsFfmpeg(string scenario)
    {
        var (input, expected) = Case(scenario);
        Verify(expected, new SetupFixture(input).Run());
    }

    /// <summary>Rejects wrong provider observations with the same assertions used by the successful workflows.</summary>
    [Theory]
    [InlineData("reuse", "wrong-package", "MSI built with WiX")]
    [InlineData("upgrade", "replace-existing", "same path and bytes")]
    [InlineData("uninstall", "delete-existing", "same path and bytes")]
    [InlineData("uninstall", "reset-settings", "settings must be preserved")]
    [InlineData("reuse", "download-while-reusing", "exact source")]
    [InlineData("offline-bundle", "wrong-media-owner", "exact source")]
    [InlineData("offline-bundle", "install-before-verify", "verification order")]
    [InlineData("approved-download", "wrong-download", "exact source")]
    [InlineData("bad-download-digest", "ignore-digest", "verification order")]
    [InlineData("missing-bundle", "hide-diagnostic", "actionable reason")]
    [InlineData("approved-download", "reuse-setup-probe", "independent post-setup discovery")]
    [InlineData("offline-bundle", "empty-discovery", "observed encoder")]
    [InlineData("offline-bundle", "discovery-from-other-tool", "selected executable")]
    [InlineData("no-app-encoders", "declare-ready", "only report readiness")]
    [InlineData("installer-error", "claim-discovery", "unverified app runtime")]
    public void WixFfmpegAssertionsRejectInvalidObservations(string scenario, string defect, string expectedRejection)
    {
        var (input, expected) = Case(scenario);
        var observed = new SetupFixture(input).Run();
        Verify(expected, observed);
        var wrong = CorruptObservation(observed, defect);
        var rejection = Assert.ThrowsAny<XunitException>(() => Verify(expected, wrong));
        Assert.Contains(expectedRejection, rejection.Message, StringComparison.Ordinal);
    }

    private enum Lifecycle { Install, Repair, Upgrade, Uninstall }
    private enum Existing { Missing, Usable, Broken }
    private enum Source { Bundled, Download }
    private enum Reply { Usable, Unavailable, BadDigest, InstallerFails, NoAppEncoders, WrongAppBinary }

    private sealed record Input(Lifecycle Lifecycle, Existing Existing, Source Source, Reply Reply);

    /// <summary>Supplies archive and app-owned file operations from independently reopened package inputs.</summary>
    /// <remarks>2026-12-12: FR-MEDIAWORKFLOW-001#ac-wix-ffmpeg and Task 4 review finding F05.</remarks>
    internal sealed record SetupPayload(bool IsBundle, string Identity, string Pin, Func<byte[]?> OpenArchive,
        Func<byte[], byte[]> ExtractExecutable, Action<string, byte[]> InstallExecutable, Func<Runtime?> DiscoverFromDesktop);

    /// <summary>Runs the same setup and discovery authority against inputs obtained from the emitted package.</summary>
    internal static Observation RunPackagedSetup(SetupPayload packaged, bool hasUsableInstalled) =>
        new SetupFixture(new(Lifecycle.Install, hasUsableInstalled ? Existing.Usable : Existing.Missing,
            packaged.IsBundle ? Source.Bundled : Source.Download, Reply.Usable), packaged).Run();

    private static (Input, Observation) Case(string name)
    {
        Interaction probe = new(Step.SetupProbe, SystemPath);
        Interaction reuse = new(Step.Reuse, SystemPath, SystemFfmpeg.Sha256);
        Interaction readBundle = new(Step.BundleRead, Bundle);
        Interaction download = new(Step.Download, ApprovedDownload);
        Interaction verifyBundle = new(Step.ValidatePayload, Bundle, PinnedArchive);
        Interaction verifyDownload = new(Step.ValidatePayload, ApprovedDownload, PinnedArchive);
        Interaction install = new(Step.InstallPayload, AppPath, AppFfmpeg.Sha256);
        Interaction discoverSystem = new(Step.AppDiscovery, SystemPath, SystemFfmpeg.Sha256);
        Interaction discoverApp = new(Step.AppDiscovery, AppPath, AppFfmpeg.Sha256);

        return name switch
        {
            "reuse" => (new(Lifecycle.Install, Existing.Usable, Source.Download, Reply.Usable),
                Ready(SystemFfmpeg, ExpectedSystem, [probe, reuse, discoverSystem])),
            "offline-bundle" => (new(Lifecycle.Install, Existing.Missing, Source.Bundled, Reply.Usable),
                Ready(null, ExpectedApp, [probe, readBundle, verifyBundle, install, discoverApp])),
            "approved-download" => (new(Lifecycle.Install, Existing.Missing, Source.Download, Reply.Usable),
                Ready(null, ExpectedApp, [probe, download, verifyDownload, install, discoverApp])),
            "repair-unusable" => (new(Lifecycle.Repair, Existing.Broken, Source.Bundled, Reply.Usable),
                Ready(BrokenSystemFfmpeg, ExpectedApp, [probe, readBundle, verifyBundle, install, discoverApp])),
            "upgrade" => (new(Lifecycle.Upgrade, Existing.Usable, Source.Bundled, Reply.Usable),
                Ready(SystemFfmpeg, ExpectedSystem, [probe, reuse, discoverSystem])),
            "uninstall" => (new(Lifecycle.Uninstall, Existing.Usable, Source.Bundled, Reply.Usable),
                new("MSI", "WiX", State.AppRemoved, SystemFfmpeg, Settings, null, null, [new(Step.RemoveApp, "Beets Man")])),
            "missing-bundle" => (new(Lifecycle.Install, Existing.Missing, Source.Bundled, Reply.Unavailable),
                Failed("bundle-unavailable", "select-verified-download", [probe, readBundle])),
            "download-unavailable" => (new(Lifecycle.Install, Existing.Missing, Source.Download, Reply.Unavailable),
                Failed("download-unavailable", "select-vetted-offline-bundle", [probe, download])),
            "bad-bundle-digest" => (new(Lifecycle.Install, Existing.Missing, Source.Bundled, Reply.BadDigest),
                Failed("payload-checksum-mismatch", "replace-payload-from-approved-source", [probe, readBundle, verifyBundle])),
            "bad-download-digest" => (new(Lifecycle.Install, Existing.Missing, Source.Download, Reply.BadDigest),
                Failed("payload-checksum-mismatch", "replace-payload-from-approved-source", [probe, download, verifyDownload])),
            "installer-error" => (new(Lifecycle.Install, Existing.Missing, Source.Download, Reply.InstallerFails),
                Failed("ffmpeg-provision-failed", "repair-setup", [probe, download, verifyDownload, install])),
            "no-app-encoders" => (new(Lifecycle.Install, Existing.Missing, Source.Bundled, Reply.NoAppEncoders),
                Failed("compatible-encoder-discovery-failed", "repair-or-select-usable-ffmpeg", [probe, readBundle, verifyBundle, install, discoverApp])),
            "reuse-with-failed-app-probe" => (new(Lifecycle.Install, Existing.Usable, Source.Download, Reply.NoAppEncoders),
                Failed("compatible-encoder-discovery-failed", "repair-or-select-usable-ffmpeg", [probe, reuse, discoverSystem], SystemFfmpeg)),
            "app-finds-other-executable" => (new(Lifecycle.Install, Existing.Missing, Source.Bundled, Reply.WrongAppBinary),
                Failed("compatible-encoder-discovery-failed", "repair-or-select-usable-ffmpeg", [probe, readBundle, verifyBundle, install, discoverApp])),
            _ => throw new ArgumentOutOfRangeException(nameof(name))
        };
    }

    private static Observation Ready(Binary? existing, Runtime runtime, Interaction[] interactions) =>
        new("MSI", "WiX", State.Ready, existing, Settings, runtime, null, interactions);

    private static Observation Failed(string code, string recovery, Interaction[] interactions, Binary? existing = null) =>
        new("MSI", "WiX", State.SetupFailed, existing, Settings, null, new(code, recovery), interactions);

    private static Observation CorruptObservation(Observation observed, string defect) => defect switch
    {
        "wrong-package" => observed with { PackageFormat = "MSIX" },
        "replace-existing" => observed with { ExistingAfter = BrokenSystemFfmpeg },
        "delete-existing" => observed with { ExistingAfter = null },
        "reset-settings" => observed with { SettingsAfter = "reset" },
        "download-while-reusing" => observed with { Interactions = [.. observed.Interactions, new(Step.Download, ApprovedDownload)] },
        "wrong-media-owner" => observed with
        {
            Interactions = [.. observed.Interactions[..3], new(Step.InstallPayload, SystemPath, AppFfmpeg.Sha256), observed.Interactions[4]]
        },
        "install-before-verify" => observed with
        {
            Interactions = [.. observed.Interactions[..2], observed.Interactions[3], observed.Interactions[2], observed.Interactions[4]]
        },
        "wrong-download" => observed with
        {
            Interactions = [observed.Interactions[0], new(Step.Download, "unapproved-build"), .. observed.Interactions[2..]]
        },
        "ignore-digest" => observed with { Interactions = [.. observed.Interactions, new(Step.InstallPayload, AppPath, AppFfmpeg.Sha256)] },
        "hide-diagnostic" => observed with { SetupIssue = null },
        "reuse-setup-probe" => observed with { Interactions = observed.Interactions[..^1] },
        "empty-discovery" => observed with { AppRuntime = observed.AppRuntime! with { Encoders = [] } },
        "discovery-from-other-tool" => observed with { AppRuntime = ExpectedSystem },
        "declare-ready" => observed with { State = State.Ready },
        "claim-discovery" => observed with { AppRuntime = ExpectedApp },
        _ => throw new ArgumentOutOfRangeException(nameof(defect))
    };

    /// <summary>Models each setup effect from installed state and separate package, setup, and desktop discovery inputs.</summary>
    private sealed class SetupFixture(Input input, SetupPayload? packaged = null)
    {
        private readonly List<Interaction> interactions = [];
        private readonly string? installedSystemBytes = input.Existing switch
        {
            Existing.Usable => "system-ffmpeg-usable",
            Existing.Broken => "system-ffmpeg-broken",
            _ => null
        };
        private Binary? candidate;
        private byte[]? installedAppBytes;

        internal Observation Run()
        {
            if (input.Lifecycle == Lifecycle.Uninstall)
            {
                interactions.Add(new(Step.RemoveApp, "Beets Man"));
                return Observe(State.AppRemoved);
            }

            var local = ProbeExisting();
            if (local is { Encoders.Length: > 0, Containers.Length: > 0 })
            {
                candidate = local.Binary;
                interactions.Add(new(Step.Reuse, candidate.Path, candidate.Sha256));
            }
            else if (Provision() is { } failure)
            {
                return Observe(State.SetupFailed, issue: failure);
            }

            var discovered = ProbeFromApp();
            if (discovered is null || discovered.Binary != candidate || discovered.Encoders.Length == 0 || discovered.Containers.Length == 0)
                return Observe(State.SetupFailed, issue: new("compatible-encoder-discovery-failed", "repair-or-select-usable-ffmpeg"));

            return Observe(State.Ready, discovered);
        }

        private Runtime? ProbeExisting()
        {
            interactions.Add(new(Step.SetupProbe, SystemPath));
            var binary = ReadSystemBinary();
            return binary is null ? null : input.Existing == Existing.Usable
                ? new(binary, ["mp3", "flac", "aac"], ["mp4", "flac", "mp3"])
                : new(binary, [], []);
        }

        private Issue? Provision()
        {
            var supplied = packaged ?? StandalonePayload();
            var isBundle = supplied.IsBundle;
            var payloadIdentity = supplied.Identity;
            interactions.Add(new(isBundle ? Step.BundleRead : Step.Download, payloadIdentity));
            if (supplied.OpenArchive() is not { } payload)
            {
                return isBundle
                    ? new("bundle-unavailable", "select-verified-download")
                    : new("download-unavailable", "select-vetted-offline-bundle");
            }

            interactions.Add(new(Step.ValidatePayload, payloadIdentity, supplied.Pin));
            if (!string.Equals(Digest(payload), supplied.Pin, StringComparison.Ordinal))
                return new("payload-checksum-mismatch", "replace-payload-from-approved-source");

            var executable = supplied.ExtractExecutable(payload);
            candidate = new(AppPath, Digest(executable));
            interactions.Add(new(Step.InstallPayload, candidate.Path, candidate.Sha256));
            if (input.Reply == Reply.InstallerFails)
                return new("ffmpeg-provision-failed", "repair-setup");

            supplied.InstallExecutable(candidate.Path, executable);
            return null;
        }

        private SetupPayload StandalonePayload()
        {
            var isBundle = input.Source == Source.Bundled;
            return new(isBundle, isBundle ? Bundle : ApprovedDownload, PinnedArchive,
                () => input.Reply switch
                {
                    Reply.Unavailable => null,
                    Reply.BadDigest => Encoding.UTF8.GetBytes("changed-ffmpeg-archive"),
                    _ => Encoding.UTF8.GetBytes("validated-ffmpeg-archive")
                },
                _ => Encoding.UTF8.GetBytes("verified-app-managed-bin"), (_, executable) => installedAppBytes = executable.ToArray(),
                DiscoverStandalone);
        }

        private Runtime? ProbeFromApp()
        {
            if (packaged is { } provisioned)
            {
                var observed = provisioned.DiscoverFromDesktop();
                if (observed is not null)
                    interactions.Add(new(Step.AppDiscovery, observed.Binary.Path, observed.Binary.Sha256));
                return observed;
            }

            var chosen = candidate ?? throw new InvalidOperationException("App discovery must have a selected setup candidate.");
            interactions.Add(new(Step.AppDiscovery, chosen.Path, chosen.Sha256));
            return DiscoverStandalone();
        }

        private Runtime DiscoverStandalone()
        {
            var chosen = candidate ?? throw new InvalidOperationException("App discovery must have a selected setup candidate.");
            if (input.Reply == Reply.WrongAppBinary)
                return new(new(SystemPath, Digest("other-runtime-on-path")), ["mp3", "aac", "flac"], ["mp4", "mp3", "flac"]);

            if (string.Equals(chosen.Path, AppPath, StringComparison.Ordinal) && installedAppBytes is { } contents)
            {
                return new(new(AppPath, Digest(contents)), input.Reply == Reply.NoAppEncoders ? [] : ["mp3", "aac", "flac"],
                    ["mp4", "mp3", "flac"]);
            }

            var system = ReadSystemBinary() ?? throw new InvalidOperationException("The app could not observe the previously selected runtime.");
            return new(system, input.Reply == Reply.NoAppEncoders ? [] : ["aac", "mp3", "flac"], ["mp3", "flac", "mp4"]);
        }

        private Observation Observe(State state, Runtime? runtime = null, Issue? issue = null) =>
            new("MSI", "WiX", state, ReadSystemBinary(), Digest("app-setting-value"), runtime, issue, interactions.ToArray());

        private Binary? ReadSystemBinary() =>
            installedSystemBytes is { } bytes ? new(SystemPath, Digest(bytes)) : null;

        private static string Digest(string bytes) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(bytes)));
        private static string Digest(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
    }
}
