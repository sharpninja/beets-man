namespace BeetsMan.MediaSetup;

/// <summary>Stages the MSI manifest and embedded payload from exact operator-supplied inputs.</summary>
/// <remarks>For hosted provisioning the MSI carries only the verified manifest. Packaging never fetches the hosted archive.</remarks>
public static class WindowsInstallerProvisioningInputs
{
    /// <summary>Verifies inputs before any WiX invocation and returns the staged manifest identity.</summary>
    public static async Task<VerifiedFfmpegManifest> StageAsync(string manifestPath, string sha256, string? bundlePath,
        string destination, CancellationToken token)
    {
        FfmpegInstallLayout.EnsureLocalDirectories(destination);
        FfmpegInstallLayout.EnsureLocalFile(manifestPath);
        var manifest = await FfmpegProvisioningManifest.ReadAsync(manifestPath, sha256, token).ConfigureAwait(false);
        if (manifest.Contents.IsBundled != (bundlePath is not null))
            throw new FfmpegSetupFailure("setup-source-mismatch", "supply-the-exact-vetted-bundle-or-verified-hosted-manifest");

        var stagedManifest = Path.Combine(destination, FfmpegProvisioningManifest.FileName);
        var stagedBundle = Path.Combine(destination, FfmpegProvisioningManifest.BundleName);
        if (bundlePath is not null)
        {
            FfmpegInstallLayout.EnsureLocalFile(bundlePath);
            await using (var archive = File.OpenRead(bundlePath))
                await FfmpegPayloadArchive.CopyVerifiedAsync(archive, stagedBundle, manifest, token).ConfigureAwait(false);

            var inspection = Directory.CreateDirectory(Path.Combine(destination, ".members-" + Guid.NewGuid().ToString("N")));
            try
            {
                await FfmpegPayloadArchive.ExtractVerifiedAsync(stagedBundle, inspection.FullName, manifest, token).ConfigureAwait(false);
            }
            finally
            {
                inspection.Delete(recursive: true);
            }
        }

        await using var staged = new FileStream(stagedManifest, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        await staged.WriteAsync(manifest.Bytes, token).ConfigureAwait(false);
        return manifest;
    }
}
