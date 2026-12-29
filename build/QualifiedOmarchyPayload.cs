using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;

namespace BeetsMan.BuildAutomation;

/// <summary>Seals and stages the complete native Omarchy release before launcher activation.</summary>
/// <remarks>2026-12-29: Bind the published executable and bundled provider to PLAN-BEETSMAN-001 and FR-CONFIG-001#ac-defaults.</remarks>
[SupportedOSPlatform("linux")]
internal static class QualifiedOmarchyPayload
{
    internal const string ManifestName = "BeetsMan.OmarchyManifest.json";
    private const string ExecutableName = "BeetsMan.Desktop";
    private const string BundledProviderName = "BeetsMan.YouTube.zip";

    /// <summary>Records the exact relative paths, lengths, digests, and modes of the published files.</summary>
    internal static (string Path, string Sha256) Seal(string payload)
    {
        var root = Path.GetFullPath(payload);
        var manifest = Path.Combine(root, ManifestName);
        var entries = Inspect(root, manifest);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(entries);
        File.WriteAllBytes(manifest, bytes);
        return (manifest, Convert.ToHexString(SHA256.HashData(bytes)));
    }

    /// <summary>Stages only the approved payload and verifies the installed inventory before returning.</summary>
    internal static void Stage(string manifestPath, string expectedHash, string destination)
    {
        if (expectedHash.Length != 64 || !expectedHash.All(Uri.IsHexDigit))
            throw new ArgumentException("A complete Omarchy manifest SHA-256 is required.", nameof(expectedHash));
        var manifest = Path.GetFullPath(manifestPath);
        if (!string.Equals(Path.GetFileName(manifest), ManifestName, StringComparison.Ordinal))
            throw new InvalidDataException($"The qualified payload must supply {ManifestName}.");
        var bytes = File.ReadAllBytes(manifest);
        if (!string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), expectedHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The Omarchy payload manifest does not match the approved digest.");
        var approved = JsonSerializer.Deserialize<PayloadFile[]>(bytes)
            ?? throw new InvalidDataException("The qualified payload inventory is unreadable.");
        var source = Path.GetDirectoryName(manifest)!;
        if (!Inspect(source, manifest).SequenceEqual(approved))
            throw new InvalidDataException("The source payload differs from the approved Omarchy inventory.");

        foreach (var file in approved)
        {
            var target = Path.Combine(destination, file.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(Path.Combine(source, file.Path), target);
            File.SetUnixFileMode(target, file.Mode);
        }
        var deployedManifest = Path.Combine(destination, ManifestName);
        if (!Inspect(destination, deployedManifest).SequenceEqual(approved))
            throw new InvalidDataException("The staged payload differs from the approved Omarchy inventory.");
        using var stagedReceipt = new FileStream(deployedManifest, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stagedReceipt.Write(bytes);
    }

    /// <summary>Checks the required launcher and bundled provider while hashing every file in deterministic path order.</summary>
    private static PayloadFile[] Inspect(string root, string manifest)
    {
        var entries = EnumerateFiles(root).Where(path => !string.Equals(path, manifest, StringComparison.Ordinal))
            .Select(path =>
            {
                using var file = File.OpenRead(path);
                return new PayloadFile(Path.GetRelativePath(root, path), file.Length, File.GetUnixFileMode(path),
                    Convert.ToHexString(SHA256.HashData(file)));
            })
            .OrderBy(file => file.Path, StringComparer.Ordinal).ToArray();
        if (!entries.Any(file => string.Equals(file.Path, ExecutableName, StringComparison.Ordinal) &&
                (file.Mode & UnixFileMode.UserExecute) != UnixFileMode.None) ||
            !entries.Any(file => string.Equals(file.Path, BundledProviderName, StringComparison.Ordinal)))
            throw new InvalidDataException("The Omarchy payload requires its executable and bundled video provider archive.");
        return entries;
    }

    /// <summary>Enumerates payload files without following or admitting symbolic links.</summary>
    private static IEnumerable<string> EnumerateFiles(string directory)
    {
        foreach (var path in Directory.EnumerateFileSystemEntries(directory))
        {
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException($"The release payload contains a symbolic link: '{path}'.");
            if ((attributes & FileAttributes.Directory) != 0)
            {
                foreach (var file in EnumerateFiles(path))
                    yield return file;
            }
            else
                yield return path;
        }
    }

    /// <summary>Describes one file in the qualified release inventory.</summary>
    private sealed record PayloadFile(string Path, long Length, UnixFileMode Mode, string Sha256);
}
