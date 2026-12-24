using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Xunit;
using Xunit.Sdk;
using static BeetsMan.Desktop.Tests.NukePackagingAssertions;
using static BeetsMan.Desktop.Tests.PackagedSetupLineageAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Exercises the actual emitted fixture artifact through the existing setup authority and independent app probe.</summary>
/// <remarks>2026-12-12: Task 4 F05, FR-MEDIAWORKFLOW-001#ac-wix-ffmpeg, TR-MEDIAWORKFLOW-ARCH-001#ac-contract,
/// and TEST-MEDIAWORKFLOW-001#ac-mock-then-bind. The two archives contain distinct synthetic FFmpeg bytes and known SHA-256 pins.
/// No real MSI, tool, file installation or download is used.</remarks>
public sealed class PackagedSetupLineageMockTests
{
    private const string SetupSha = "A0319456E070E8160CD077234CC264DA32D9B7137E537B767E7EA32CE6BD5FFC";
    private const string BundlePin = "8DE3D5D8BD636EAA1416890C5CCEE0A4182FA7D96BDD15A8030B82FDA9DCCC20";
    private const string DownloadPin = "40CCC323E19921533829E22DAB620F2050B90AF908DEBDF42B0ACBF752B06CED";
    private const string BundleBinary = "9691F1216D6D28035A977A3156D8BE23271DDDA62C4ECE8CB877DFC3A6D528E4";
    private const string DownloadBinary = "0DA97FCFBD88206D7ACAB63B842BEAA6ADA99C93B8633A29350FAF4D79090937";
    private const string BundleManifest = "F4F22B681A2871E30676016D5A18CD898C8049A2FF76B004B4CBE2C8C72A3858";
    private const string DownloadManifest = "A0C988D5060841BEBBD4979AD817D1ADE751D9E758E2A30653D35ADEFD4DD739";
    private const string BundleBytes = "UEsDBBQAAAAAAAAAISg79c+8HwAAAB8AAAAOAAAAYmluL2ZmbXBlZy5leGVvZmZsaW5lLW93bmVkLWZmbXBlZy1maXh0dXJlLXYyUEsBAhQAFAAAAAAAAAAhKDv1z7wfAAAAHwAAAA4AAAAAAAAAAAAAAIABAAAAAGJpbi9mZm1wZWcuZXhlUEsFBgAAAAABAAEAPAAAAEsAAAAAAA==";
    private const string DownloadBytes = "UEsDBBQAAAAAAAAAIShOJpBNIwAAACMAAAAOAAAAYmluL2ZmbXBlZy5leGV2ZXJpZmllZC1kb3dubG9hZC1mZm1wZWctZml4dHVyZS12MlBLAQIUABQAAAAAAAAAIShOJpBNIwAAACMAAAAOAAAAAAAAAAAAAACAAQAAAABiaW4vZmZtcGVnLmV4ZVBLBQYAAAAAAQABADwAAABPAAAAAAA=";
    private const string ApprovedUri = "https://packages.example.invalid/verified/windows-ffmpeg.zip";
    private const string ExternalPath = "Tools/ffmpeg/bin/ffmpeg.exe";
    private const string AppPath = "Program Files/Beets Man/tools/bin/ffmpeg.exe";
    private const string DecoyPath = "Tools/decoy/bin/ffmpeg.exe";

    /// <summary>Proves package identity and verified setup lineage for both acquisition paths and external reuse.</summary>
    [Theory]
    [InlineData("offline")]
    [InlineData("download")]
    [InlineData("reuse-offline")]
    [InlineData("reuse-download")]
    [InlineData("same-name-substitution-refused")]
    [InlineData("wrong-download-bytes-refused")]
    public void PackagedSetupConsumesVerifiedPayloadForItsOwner(string scenario)
    {
        var (source, outcome, fault) = scenario switch
        {
            "offline" => (Source.VettedBundle, End.Ready, Fault.None),
            "download" => (Source.VerifiedDownload, End.Ready, Fault.None),
            "reuse-offline" => (Source.VettedBundle, End.Reused, Fault.None),
            "reuse-download" => (Source.VerifiedDownload, End.Reused, Fault.None),
            "same-name-substitution-refused" => (Source.VettedBundle, End.RejectedPackage, Fault.DifferentInstaller),
            "wrong-download-bytes-refused" => (Source.VerifiedDownload, End.RejectedPayload, Fault.OtherDownloadBytes),
            _ => throw new ArgumentOutOfRangeException(nameof(scenario))
        };
        Verify(Expected(source, outcome), Run(source, outcome == End.Reused, fault));
    }

    /// <summary>Rejects wrong artifacts, inputs and install actors through the same setup boundary and assertions.</summary>
    [Theory]
    [InlineData("different-installer", "exact emitted package bytes")]
    [InlineData("different-action", "bound installer action")]
    [InlineData("different-source", "exact bundle member or download URI")]
    [InlineData("different-pin", "exact package pin")]
    [InlineData("wrong-installer-actor", "intended app installer authority")]
    [InlineData("wrong-install-location", "app-owned destination")]
    [InlineData("different-extracted-member", "verified archive member")]
    [InlineData("different-discovered-binary", "Independent desktop discovery")]
    public void PackagedSetupRejectsSubstitution(string defect, string expectedRejection)
    {
        var fault = defect switch
        {
            "different-installer" => Fault.DifferentInstaller,
            "different-action" => Fault.DifferentAction,
            "different-source" => Fault.DifferentSource,
            "different-pin" => Fault.DifferentPin,
            "wrong-installer-actor" => Fault.DifferentActor,
            "wrong-install-location" => Fault.DifferentTarget,
            "different-extracted-member" => Fault.DifferentExtraction,
            "different-discovered-binary" => Fault.DifferentAppReadback,
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };
        var source = fault is Fault.DifferentSource or Fault.DifferentPin ? Source.VerifiedDownload : Source.VettedBundle;
        var expected = Expected(source, End.Ready);
        Verify(expected, Run(source, keepExternal: false, Fault.None));
        var observed = Run(source, keepExternal: false, fault);
        if (fault == Fault.DifferentAction)
            VerifyRefusedDispatch(observed, "setup-action-denied");
        var rejection = Assert.ThrowsAny<XunitException>(() => Verify(expected, observed));
        Assert.Contains(expectedRejection, rejection.Message, StringComparison.Ordinal);
    }

    /// <summary>Runs controlled dispatcher and discovery faults through both verified payload sources.</summary>
    [Theory]
    [InlineData("offline", "different-action", "bound installer action")]
    [InlineData("download", "different-action", "bound installer action")]
    [InlineData("offline", "different-arguments", "exact rehydrated action arguments")]
    [InlineData("download", "different-arguments", "exact rehydrated action arguments")]
    [InlineData("offline", "different-handler", "intended setup handler")]
    [InlineData("download", "different-handler", "intended setup handler")]
    [InlineData("offline", "bypass-dispatch", "through the installer dispatcher")]
    [InlineData("download", "bypass-dispatch", "through the installer dispatcher")]
    [InlineData("offline", "decoy-lookup", "Independent desktop discovery")]
    [InlineData("download", "decoy-lookup", "Independent desktop discovery")]
    [InlineData("offline", "missing-write", "separately keyed installed files")]
    [InlineData("download", "missing-write", "separately keyed installed files")]
    public void PackagedSetupRejectsBoundaryFaults(string route, string defect, string expectedRejection)
    {
        var source = route == "offline" ? Source.VettedBundle : Source.VerifiedDownload;
        var fault = defect switch
        {
            "different-action" => Fault.DifferentAction,
            "different-arguments" => Fault.DifferentArguments,
            "different-handler" => Fault.DifferentHandler,
            "bypass-dispatch" => Fault.BypassDispatch,
            "decoy-lookup" => Fault.DecoyLookup,
            "missing-write" => Fault.MissingWrite,
            _ => throw new ArgumentOutOfRangeException(nameof(defect))
        };
        var expected = Expected(source, End.Ready);
        var good = Run(source, keepExternal: false, Fault.None);
        Verify(expected, good);
        var observed = Run(source, keepExternal: false, fault);
        switch (fault)
        {
            case Fault.DifferentAction:
                VerifyRefusedDispatch(observed, "setup-action-denied");
                break;
            case Fault.DifferentArguments:
                VerifyRefusedDispatch(observed, "setup-arguments-denied");
                break;
            case Fault.DifferentHandler:
            case Fault.BypassDispatch:
                Assert.Equal(good.InstalledFile, observed.InstalledFile);
                Assert.Equal(good.Setup!.AppRuntime!.Binary, observed.Setup!.AppRuntime!.Binary);
                Assert.Equal(good.AppRead!.Lookups, observed.AppRead!.Lookups);
                break;
            case Fault.DecoyLookup:
                Assert.Equal(good.InstalledFile, observed.InstalledFile);
                Assert.Equal(good.AppRead!.BinarySha256, observed.AppRead!.BinarySha256);
                Assert.Equal(DecoyPath, observed.AppRead.Path);
                AssertMissingRuntime(observed);
                break;
            case Fault.MissingWrite:
                Assert.Equal(good.WriteRequest, observed.WriteRequest);
                Assert.Null(observed.InstalledFile);
                Assert.Equal(new[] { ExternalPath, AppPath }, observed.AppRead!.Lookups);
                Assert.Null(observed.AppRead.Path);
                AssertMissingRuntime(observed);
                break;
        }

        var rejection = Assert.ThrowsAny<XunitException>(() => Verify(expected, observed));
        Assert.Contains(expectedRejection, rejection.Message, StringComparison.Ordinal);
    }

    private static void AssertMissingRuntime(Chain observed)
    {
        Assert.Null(observed.Setup!.AppRuntime);
        Assert.Equal(new WindowsFfmpegSetupAssertions.Issue("compatible-encoder-discovery-failed", "repair-or-select-usable-ffmpeg"),
            observed.Setup.SetupIssue);
    }

    private static Expectation Expected(Source source, End outcome) => source == Source.VettedBundle
        ? new(source, "install/ffmpeg.zip", BundleManifest, BundlePin, BundleBinary, SetupSha, outcome)
        : new(source, "https://packages.example.invalid/verified/windows-ffmpeg.zip", DownloadManifest, DownloadPin, DownloadBinary, SetupSha, outcome);

    private static Chain Run(Source source, bool keepExternal, Fault fault)
    {
        var (build, artifact) = Build(source);
        var published = new Package(artifact.Path, Digest(artifact.Bytes.Span));
        var requested = fault == Fault.DifferentInstaller
            ? Build(source == Source.VettedBundle ? Source.VerifiedDownload : Source.VettedBundle).Artifact
            : artifact;
        var providedDownloads = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            [ApprovedUri] = Convert.FromBase64String(fault is Fault.OtherDownloadBytes or Fault.DifferentPin ? BundleBytes : DownloadBytes),
            ["https://packages.example.invalid/mirror/decoy.zip"] = Convert.FromBase64String(DownloadBytes)
        };
        return new InstallerOwner(providedDownloads, fault).Run(build, published, requested, keepExternal);
    }

    private static (Observation Build, NukePackagingFake.PublishedInstaller Artifact) Build(Source source)
    {
        var bundled = source == Source.VettedBundle;
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["install/ffmpeg-setup.exe"] = Utf8("reviewed-app-owned-setup-v2"),
            ["install/ffmpeg-pin.txt"] = Utf8(bundled
                ? "bundle|install/ffmpeg.zip|8DE3D5D8BD636EAA1416890C5CCEE0A4182FA7D96BDD15A8030B82FDA9DCCC20|beets-man-app"
                : "download|https://packages.example.invalid/verified/windows-ffmpeg.zip|40CCC323E19921533829E22DAB620F2050B90AF908DEBDF42B0ACBF752B06CED|beets-man-app")
        };
        if (bundled)
            files.Add("install/ffmpeg.zip", Convert.FromBase64String(BundleBytes));

        var pins = bundled ? new FileDigest[] { new("install/ffmpeg-setup.exe", SetupSha), new("install/ffmpeg-pin.txt", BundleManifest),
            new("install/ffmpeg.zip", BundlePin) } : [new("install/ffmpeg-setup.exe", SetupSha), new("install/ffmpeg-pin.txt", DownloadManifest)];
        var owner = new NukePackagingFake(PackagingHost.Windows);
        var built = owner.RunWindows(source, NukePackagingFake.Fault.None, files, pins);
        return (built, owner.ReadPublishedInstaller());
    }

    private enum Fault
    {
        None, DifferentInstaller, OtherDownloadBytes, DifferentAction, DifferentSource, DifferentPin, DifferentActor, DifferentTarget,
        DifferentExtraction, DifferentAppReadback, DifferentArguments, DifferentHandler, BypassDispatch, DecoyLookup, MissingWrite
    }

    /// <summary>Reopens the supplied output as a separate installer owner and observes actual input and write effects.</summary>
    private sealed class InstallerOwner(IReadOnlyDictionary<string, byte[]> downloads, Fault fault)
    {
        private readonly InstalledFiles installedFiles = new();
        private readonly List<Boundary> boundaries = [];
        private ActionBinding? packageAction;
        private ActionBinding? dispatched;
        private HandlerCall? handler;
        private Acquisition? acquired;
        private Extracted? extracted;
        private Written? writeRequest;
        private Discovered? appRead;

        internal Chain Run(Observation build, Package emitted, NukePackagingFake.PublishedInstaller installer, bool keepExternal)
        {
            var opened = new Package(installer.Path, Digest(installer.Bytes.Span));
            if (opened != emitted)
                return Observe("package-identity-mismatch");

            using var file = new MemoryStream(installer.Bytes.ToArray(), writable: false);
            using var msi = new ZipArchive(file, ZipArchiveMode.Read);
            var table = JsonSerializer.Deserialize<InstallTable>(ReadMember(msi, "_installer/file-and-action-tables.json"));
            if (table is null || !table.FileRows.Contains(table.Action.EntryPoint, StringComparer.Ordinal)
                || !table.FileRows.Contains(table.Action.Arguments.ManifestPath, StringComparer.Ordinal))
                return Observe("setup-binding-mismatch");

            var row = table.Action;
            var binding = new ActionBinding(row, Digest(ReadMember(msi, row.EntryPoint)), Digest(ReadMember(msi, row.Arguments.ManifestPath)));
            packageAction = binding;
            if (keepExternal)
                installedFiles.Store("external", ExternalPath, Utf8("system-ffmpeg-usable"));
            var request = fault switch
            {
                Fault.DifferentAction => binding with { Row = row with { Id = "OtherSetup" } },
                Fault.DifferentArguments => binding with { Row = row with { Arguments = row.Arguments with { Operation = "repair" } } },
                _ => binding
            };
            var (result, refusal) = fault == Fault.BypassDispatch
                ? InvokeAppHandler(request, msi, table, keepExternal)
                : Dispatch(request, msi, table, keepExternal);
            return Observe(refusal, result);

            Chain Observe(string? issue, WindowsFfmpegSetupAssertions.Observation? setup = null) =>
                new(build, emitted, opened, packageAction, dispatched, handler, acquired, extracted, writeRequest,
                    installedFiles.Read(AppPath)?.Describe(AppPath), appRead, setup, issue, boundaries.ToArray());
        }

        private (WindowsFfmpegSetupAssertions.Observation? Setup, string? Refusal) Dispatch(
            ActionBinding request, ZipArchive msi, InstallTable table, bool keepExternal)
        {
            boundaries.Add(Boundary.Dispatch);
            dispatched = request;
            switch (request.Row)
            {
                case { Id: "ProvisionFfmpeg", EntryPoint: "install/ffmpeg-setup.exe", Owner: "beets-man-app" }:
                    if (request.Row.Arguments is not { Operation: "install", ManifestPath: "install/ffmpeg-pin.txt" })
                        return (null, "setup-arguments-denied");
                    return fault == Fault.DifferentHandler
                        ? InvokeCompatibilityHandler(request, msi, table, keepExternal)
                        : InvokeAppHandler(request, msi, table, keepExternal);
                default:
                    return (null, "setup-action-denied");
            }
        }

        private (WindowsFfmpegSetupAssertions.Observation? Setup, string? Refusal) InvokeAppHandler(
            ActionBinding invocation, ZipArchive msi, InstallTable table, bool keepExternal)
        {
            boundaries.Add(Boundary.Handler);
            handler = new("app-ffmpeg-install-handler", invocation);
            return InstallFromManifest(invocation, msi, table, keepExternal);
        }

        private (WindowsFfmpegSetupAssertions.Observation? Setup, string? Refusal) InvokeCompatibilityHandler(
            ActionBinding invocation, ZipArchive msi, InstallTable table, bool keepExternal)
        {
            boundaries.Add(Boundary.Handler);
            handler = new("compatibility-install-handler", invocation);
            return InstallFromManifest(invocation, msi, table, keepExternal);
        }

        private (WindowsFfmpegSetupAssertions.Observation? Setup, string? Refusal) InstallFromManifest(
            ActionBinding invocation, ZipArchive msi, InstallTable table, bool keepExternal)
        {
            var action = invocation.Row;
            var manifest = Encoding.UTF8.GetString(ReadMember(msi, action.Arguments.ManifestPath)).Split('|', StringSplitOptions.None);
            var source = manifest[0] == "bundle" ? Source.VettedBundle : Source.VerifiedDownload;
            if (manifest.Length != 4 || manifest[3] != action.Owner || table.SetupSource != source
                || (source == Source.VettedBundle && !table.FileRows.Contains(manifest[1], StringComparer.Ordinal)))
                return (null, "setup-binding-mismatch");

            var locator = fault == Fault.DifferentSource ? "https://packages.example.invalid/mirror/decoy.zip" : manifest[1];
            var suppliedPin = fault == Fault.DifferentPin ? BundlePin : manifest[2];
            var payload = new WindowsFfmpegSetupMockTests.SetupPayload(source == Source.VettedBundle, locator, suppliedPin,
                () => Acquire(msi, source, locator, suppliedPin), Extract, (target, contents) => Install(action.Owner, target, contents), DiscoverFromDesktop);
            return (WindowsFfmpegSetupMockTests.RunPackagedSetup(payload, keepExternal), null);
        }

        private byte[] Acquire(ZipArchive msi, Source source, string locator, string pin)
        {
            boundaries.Add(Boundary.Acquire);
            var bytes = source == Source.VettedBundle ? ReadMember(msi, locator) : downloads[locator].ToArray();
            acquired = new(source, locator, pin, Digest(bytes));
            return bytes;
        }

        private byte[] Extract(byte[] bytes)
        {
            boundaries.Add(Boundary.Extract);
            var inspected = fault == Fault.DifferentExtraction ? Convert.FromBase64String(DownloadBytes) : bytes;
            using var file = new MemoryStream(inspected, writable: false);
            using var archive = new ZipArchive(file, ZipArchiveMode.Read);
            var executable = ReadMember(archive, "bin/ffmpeg.exe");
            extracted = new(Digest(inspected), "bin/ffmpeg.exe", Digest(executable));
            return executable;
        }

        private void Install(string actor, string target, byte[] contents)
        {
            boundaries.Add(Boundary.Write);
            var effectiveActor = fault == Fault.DifferentActor ? "system-installer" : actor;
            var effectiveTarget = fault == Fault.DifferentTarget ? "Windows/System32/ffmpeg.exe" : target;
            writeRequest = new(effectiveActor, effectiveTarget, Digest(contents));
            if (fault != Fault.MissingWrite)
                installedFiles.Store(effectiveActor, effectiveTarget, contents);
            if (fault == Fault.DecoyLookup)
                installedFiles.Store("external", DecoyPath, contents);
            if (fault == Fault.DifferentAppReadback)
                installedFiles.Store("external", DecoyPath, Utf8("decoy-managed-ffmpeg"));
        }

        private WindowsFfmpegSetupAssertions.Runtime? DiscoverFromDesktop()
        {
            boundaries.Add(Boundary.Discover);
            var desktop = new DesktopDiscovery(installedFiles);
            var paths = fault is Fault.DecoyLookup or Fault.DifferentAppReadback
                ? new[] { ExternalPath, DecoyPath, AppPath }
                : new[] { ExternalPath, AppPath };
            var (found, observed) = desktop.Probe(paths);
            appRead = observed;
            return found;
        }
    }

    private sealed record StoredFile(string Owner, byte[] Contents)
    {
        internal Written Describe(string path) => new(Owner, path, Digest(Contents));
    }

    /// <summary>Observes exact file keys independently of installer return values or expected candidate identities.</summary>
    private sealed class InstalledFiles
    {
        private readonly Dictionary<string, StoredFile> files = new(StringComparer.OrdinalIgnoreCase);

        internal void Store(string owner, string path, byte[] contents) => files[path] = new(owner, contents.ToArray());

        internal StoredFile? Read(string path) => files.GetValueOrDefault(path);
    }

    /// <summary>Starts from the desktop's lookup order, independently of the installer's selected path.</summary>
    private sealed class DesktopDiscovery(InstalledFiles files)
    {
        internal (WindowsFfmpegSetupAssertions.Runtime? Runtime, Discovered Observation) Probe(IEnumerable<string> paths)
        {
            var visited = new List<string>();
            foreach (var path in paths)
            {
                visited.Add(path);
                if (files.Read(path) is not { } file)
                    continue;
                var digest = Digest(file.Contents);
                return (new(new(path, digest), ["mp3", "aac", "flac"], ["mp4", "mp3", "flac"]),
                    new(path, digest, visited.ToArray()));
            }
            return (null, new(null, null, visited.ToArray()));
        }
    }

    private static byte[] ReadMember(ZipArchive archive, string name)
    {
        using var member = (archive.GetEntry(name) ?? throw new InvalidDataException($"Fixture member {name} is absent.")).Open();
        using var file = new MemoryStream();
        member.CopyTo(file);
        return file.ToArray();
    }

    private static byte[] Utf8(string value) => Encoding.UTF8.GetBytes(value);
    private static string Digest(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
