namespace BeetsMan.MediaSetup;

/// <summary>Supplies the unchanged byte stream opened from the verified manifest's approved hosted archive URI.</summary>
public interface IFfmpegArchiveDownload
{
    /// <summary>Opens the exact requested archive. The caller verifies and disposes the stream.</summary>
    Task<Stream> OpenAsync(Uri uri, CancellationToken token);
}

/// <summary>The final setup result. A failure never grants permission to use an unverified executable.</summary>
public sealed record FfmpegSetupResult(DiscoveredFfmpeg? Runtime, bool Reused, string? ErrorCode = null, string? Recovery = null);

/// <summary>Effects emitted at the setup authority that performs them.</summary>
public enum FfmpegSetupStep { SetupProbe, Reuse, BundleRead, Download, ValidatePayload, InstallPayload, AppDiscovery }

/// <summary>Observed setup step, actual path or source, and a digest when a file or pin was checked.</summary>
public sealed record FfmpegSetupObservation(FfmpegSetupStep Step, string Subject, string? Sha256 = null);

/// <summary>Dispatches the installed package's setup action and provisions an app-owned runtime when necessary.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-wix-ffmpeg and TR-MEDIAWORKFLOW-ARCH-001#ac-contract bind setup to the exact verified runtime pair.</remarks>
public sealed class FfmpegSetupAction(FfmpegRuntimeDiscovery setupDiscovery, FfmpegRuntimeDiscovery appDiscovery,
    IFfmpegArchiveDownload downloads, Action<FfmpegSetupObservation>? observe = null)
{
    private const int WindowsRollbackRetryLimit = 150;

    /// <summary>Executes the install action. MSI repair and upgrade use the same idempotent operation. Uninstall does not invoke it.</summary>
    public async Task<FfmpegSetupResult> DispatchAsync(IReadOnlyList<string> arguments, string applicationRoot,
        IEnumerable<string> existingCandidates, IEnumerable<string> desktopCandidates, CancellationToken token)
    {
        if (arguments.Count != 2 || !string.Equals(arguments[0], FfmpegInstallLayout.InstallOperation, StringComparison.Ordinal))
            return new(null, false, "setup-action-denied", "run-the-beets-man-installer");

        try
        {
            var setup = Path.Combine(Path.GetFullPath(applicationRoot), FfmpegInstallLayout.SetupDirectoryName);
            FfmpegInstallLayout.EnsureLocalDirectories(setup);
            var manifestPath = Path.Combine(setup, FfmpegProvisioningManifest.FileName);
            FfmpegInstallLayout.EnsureLocalFile(manifestPath);
            var manifest = await FfmpegProvisioningManifest.ReadAsync(manifestPath, arguments[1], token).ConfigureAwait(false);
            var managedExecutable = FfmpegInstallLayout.ManagedExecutable(applicationRoot);
            var desktopPaths = desktopCandidates.Append(managedExecutable).ToArray();
            var existing = await setupDiscovery.DiscoverAsync(ObserveCandidates(existingCandidates), token).ConfigureAwait(false);
            if (existing is not null)
                return await ReuseAsync(desktopPaths, existing, token).ConfigureAwait(false);
            return await ProvisionAsync(setup, managedExecutable, desktopPaths, manifest, token).ConfigureAwait(false);
        }
        catch (FfmpegSetupFailure failure)
        {
            return new(null, false, failure.Code, failure.Recovery);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            return new(null, false, "ffmpeg-provision-failed", "repair-setup");
        }
    }

    private async Task<DiscoveredFfmpeg?> DiscoverInstalledAsync(IEnumerable<string> candidates, string managed, CancellationToken token)
    {
        var existing = await setupDiscovery.DiscoverAsync(ObserveCandidates(candidates), token).ConfigureAwait(false);
        if (existing is not null || !File.Exists(managed))
            return existing;

        FfmpegInstallLayout.EnsureLocalDirectories(Path.GetDirectoryName(managed)!);
        FfmpegInstallLayout.EnsureLocalFile(managed);
        FfmpegInstallLayout.EnsureLocalFile(FfmpegInstallLayout.CompanionProbe(managed));
        return await setupDiscovery.DiscoverAsync(ObserveCandidates([managed]), token).ConfigureAwait(false);
    }

    private IEnumerable<string> ObserveCandidates(IEnumerable<string> paths)
    {
        foreach (var path in paths)
        {
            observe?.Invoke(new(FfmpegSetupStep.SetupProbe, path));
            yield return path;
        }
    }

    private async Task<FfmpegSetupResult> ReuseAsync(string[] desktopPaths, DiscoveredFfmpeg existing, CancellationToken token)
    {
        observe?.Invoke(new(FfmpegSetupStep.Reuse, existing.ExecutablePath, existing.Sha256));
        return new(await ConfirmDiscoveryAsync(desktopPaths, existing.Files, token).ConfigureAwait(false), true);
    }

    private async Task<FfmpegSetupResult> ProvisionAsync(string setup, string executable, string[] desktopPaths,
        VerifiedFfmpegManifest manifest, CancellationToken token)
    {
        var binaryDirectory = Path.GetDirectoryName(executable)!;
        var owned = Path.GetDirectoryName(binaryDirectory)!;
        FfmpegInstallLayout.EnsureLocalDirectories(binaryDirectory);
        Directory.CreateDirectory(owned);
        FfmpegInstallLayout.EnsureLocalDirectories(binaryDirectory);
        var lockPath = Path.Combine(owned, "ffmpeg-setup.lock");
        FfmpegInstallLayout.EnsureLocalFile(lockPath);
        await using var gate = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);

        RecoverPriorInstall(binaryDirectory);
        var installed = await DiscoverInstalledAsync([], executable, token).ConfigureAwait(false);
        if (installed is not null)
            return await ReuseAsync(desktopPaths, installed, token).ConfigureAwait(false);

        VerifyOwnedDestination(binaryDirectory);
        var stage = Directory.CreateDirectory(Path.Combine(owned, ".provision-" + Guid.NewGuid().ToString("N")));
        try
        {
            var stagedBinaryDirectory = Directory.CreateDirectory(Path.Combine(stage.FullName, "bin")).FullName;
            await PrepareAsync(setup, stage.FullName, stagedBinaryDirectory, manifest, token).ConfigureAwait(false);
            return await PublishAsync(binaryDirectory, stagedBinaryDirectory, desktopPaths, executable,
                manifest, token).ConfigureAwait(false);
        }
        finally
        {
            DeleteStage(stage);
        }
    }

    private async Task PrepareAsync(string setup, string stage, string destination, VerifiedFfmpegManifest manifest, CancellationToken token)
    {
        var stagedArchive = Path.Combine(stage, "verified.zip");
        var locator = manifest.Contents.DownloadUri?.AbsoluteUri ?? Path.Combine(setup, FfmpegProvisioningManifest.BundleName);
        await using (var source = await OpenArchiveAsync(setup, manifest.Contents, token).ConfigureAwait(false))
        {
            observe?.Invoke(new(FfmpegSetupStep.ValidatePayload, locator, manifest.Contents.ArchiveSha256));
            await FfmpegPayloadArchive.CopyVerifiedAsync(source, stagedArchive, manifest, token).ConfigureAwait(false);
        }
        await FfmpegPayloadArchive.ExtractVerifiedAsync(stagedArchive, destination, manifest, token).ConfigureAwait(false);
        await File.WriteAllBytesAsync(Path.Combine(destination, OwnershipFile), manifest.Bytes.ToArray(), token).ConfigureAwait(false);
    }

    private async Task<Stream> OpenArchiveAsync(string setup, FfmpegProvisioningManifest manifest, CancellationToken token)
    {
        if (manifest.DownloadUri is { } uri)
        {
            observe?.Invoke(new(FfmpegSetupStep.Download, uri.AbsoluteUri));
            return await downloads.OpenAsync(uri, token).ConfigureAwait(false);
        }

        var path = Path.Combine(setup, FfmpegProvisioningManifest.BundleName);
        observe?.Invoke(new(FfmpegSetupStep.BundleRead, path));
        FfmpegInstallLayout.EnsureLocalFile(path);
        if (!File.Exists(path))
            throw new FfmpegSetupFailure("bundle-unavailable", "select-verified-download");
        return File.OpenRead(path);
    }

    /// <summary>Publishes the verified pair and restores the prior owned directory when discovery rejects it.</summary>
    /// <remarks>2026-12-28: TEST-MEDIAWORKFLOW-001#ac-windows-rollback-retry covers transient Windows rename failures while restoring the prior pair.</remarks>
    private async Task<FfmpegSetupResult> PublishAsync(string destination, string staged, string[] desktopPaths, string executable,
        VerifiedFfmpegManifest manifest, CancellationToken token)
    {
        var retained = RetainedDirectory(destination);
        VerifyOwnedDestination(destination);
        if (Directory.Exists(destination))
            Directory.Move(destination, retained);
        var moved = false;
        try
        {
            Directory.Move(staged, destination);
            moved = true;
            var probePath = FfmpegInstallLayout.CompanionProbe(executable);
            var digest = MemberDigest(manifest, executable);
            var probeDigest = MemberDigest(manifest, probePath);
            var installedHash = await ReadInstalledHashAsync(executable, token).ConfigureAwait(false);
            var installedProbeHash = await ReadInstalledHashAsync(probePath, token).ConfigureAwait(false);
            observe?.Invoke(new(FfmpegSetupStep.InstallPayload, executable, installedHash));
            if (!SameDigest(installedHash, digest) || !SameDigest(installedProbeHash, probeDigest))
                throw new FfmpegSetupFailure("payload-member-mismatch", "replace-payload-from-approved-source");
            var expected = new FfmpegExecutablePair(executable, digest, probePath, probeDigest);
            var observed = await ConfirmDiscoveryAsync(desktopPaths, expected, token).ConfigureAwait(false);
            if (Directory.Exists(retained))
                Directory.Move(retained, Path.Combine(Path.GetDirectoryName(staged)!, "retired"));
            return new(observed, false);
        }
        catch
        {
            if (moved)
                await RestoreDirectoryAsync(destination, staged).ConfigureAwait(false);
            if (Directory.Exists(retained))
                await RestoreDirectoryAsync(retained, destination).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Renames an owned directory during rollback, even if the original operation was canceled.</summary>
    /// <remarks>2026-12-28: TEST-MEDIAWORKFLOW-001#ac-windows-rollback-retry keeps the provision lock held while Windows releases its image or file handles.</remarks>
    private static Task RestoreDirectoryAsync(string source, string destination) =>
        RetryRollbackRenameAsync(() => Directory.Move(source, destination), static () => Task.Delay(100),
            OperatingSystem.IsWindows(), WindowsRollbackRetryLimit);

    /// <summary>Retries Windows rename denials within the rollback budget and propagates other failures immediately.</summary>
    /// <remarks>2026-12-28: TEST-MEDIAWORKFLOW-001#ac-windows-rollback-retry bounds retries for Windows access denial, sharing or lock violations, and mapped files.</remarks>
    internal static async Task RetryRollbackRenameAsync(Action rename, Func<Task> delay, bool windows, int retryLimit)
    {
        for (var retries = 0; ; retries++)
        {
            try
            {
                rename();
                return;
            }
            catch (IOException error) when (windows && retries < retryLimit && (error.HResult & 0xffff) is 5 or 32 or 33 or 1224)
            {
                await delay().ConfigureAwait(false);
            }
        }
    }

    private async Task<DiscoveredFfmpeg> ConfirmDiscoveryAsync(IEnumerable<string> candidates, FfmpegExecutablePair expected, CancellationToken token)
    {
        var app = await appDiscovery.DiscoverAsync(candidates, token).ConfigureAwait(false);
        if (app is not null)
            observe?.Invoke(new(FfmpegSetupStep.AppDiscovery, app.ExecutablePath, app.Sha256));
        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (app is null || !string.Equals(app.Files.ExecutablePath, expected.ExecutablePath, pathComparison) ||
            !SameDigest(app.Files.Sha256, expected.Sha256) ||
            !string.Equals(app.Files.ProbeExecutablePath, expected.ProbeExecutablePath, pathComparison) ||
            !SameDigest(app.Files.ProbeSha256, expected.ProbeSha256))
            throw new FfmpegSetupFailure("compatible-encoder-discovery-failed", "repair-or-select-usable-ffmpeg");
        return app;
    }

    private static string MemberDigest(VerifiedFfmpegManifest manifest, string path) =>
        manifest.Contents.Members.Single(member => string.Equals(member.FileName, Path.GetFileName(path), StringComparison.Ordinal)).Sha256;

    private static bool SameDigest(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static async Task<string> ReadInstalledHashAsync(string path, CancellationToken token)
    {
        await using var file = File.OpenRead(path);
        return Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(file, token).ConfigureAwait(false));
    }

    private const string OwnershipFile = ".beets-man-ffmpeg.json";

    private static string RetainedDirectory(string destination) => destination + ".previous";

    private static void RecoverPriorInstall(string destination)
    {
        var retained = RetainedDirectory(destination);
        FfmpegInstallLayout.EnsureLocalDirectories(retained);
        if (!Directory.Exists(retained))
            return;

        VerifyOwnedDestination(retained);
        VerifyOwnedDestination(destination);
        if (Directory.Exists(destination))
            Directory.Delete(destination, recursive: true);
        Directory.Move(retained, destination);
    }

    private static void VerifyOwnedDestination(string destination)
    {
        FfmpegInstallLayout.EnsureLocalDirectories(destination);
        var marker = Path.Combine(destination, OwnershipFile);
        FfmpegInstallLayout.EnsureLocalFile(marker);
        if (Directory.Exists(destination) && (!File.Exists(marker) ||
            Directory.EnumerateFileSystemEntries(destination).Any(path =>
                Path.GetFileName(path) is not ("ffmpeg.exe" or "ffprobe.exe" or OwnershipFile) || Directory.Exists(path))))
            throw new FfmpegSetupFailure("ffmpeg-destination-not-owned", "repair-setup-in-an-app-owned-directory");
    }

    private static void DeleteStage(DirectoryInfo stage)
    {
        try
        {
            stage.Delete(recursive: true);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            // Setup never resolves a private staging location. An interrupted or locked stage can be removed separately.
        }
    }
}
