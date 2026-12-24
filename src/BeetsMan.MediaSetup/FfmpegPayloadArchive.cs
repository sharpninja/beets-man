using System.IO.Compression;
using System.Security.Cryptography;

namespace BeetsMan.MediaSetup;

/// <summary>Copies, verifies and extracts exactly the authorized FFmpeg files.</summary>
/// <remarks>FR-MEDIAWORKFLOW-001#ac-wix-ffmpeg. Caller owns a private staging directory and cleanup.</remarks>
public static class FfmpegPayloadArchive
{
    /// <summary>Writes an exact copy of the authorized archive, enforcing its declared byte length and digest.</summary>
    public static async Task CopyVerifiedAsync(Stream source, string destination, VerifiedFfmpegManifest manifest, CancellationToken token)
    {
        await using var target = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true);
        await CopyAsync(source, target, manifest.Contents.ArchiveBytes, manifest.Contents.ArchiveSha256,
            "payload-checksum-mismatch", token).ConfigureAwait(false);
    }

    /// <summary>Reads the verified archive and stages only the named runtime files.</summary>
    public static async Task ExtractVerifiedAsync(string archivePath, string destination, VerifiedFfmpegManifest manifest, CancellationToken token)
    {
        await using var input = File.OpenRead(archivePath);
        // Revalidate the same open file that is passed to ZipArchive.
        var digest = Convert.ToHexString(await SHA256.HashDataAsync(input, token).ConfigureAwait(false));
        if (input.Length != manifest.Contents.ArchiveBytes ||
            !string.Equals(digest, manifest.Contents.ArchiveSha256, StringComparison.OrdinalIgnoreCase))
            throw Mismatch("payload-checksum-mismatch");
        input.Position = 0;

        try
        {
            using var archive = new ZipArchive(input, ZipArchiveMode.Read, leaveOpen: true);
            foreach (var member in manifest.Contents.Members)
                await ExtractMemberAsync(archive, member, destination, token).ConfigureAwait(false);
        }
        catch (InvalidDataException)
        {
            throw Mismatch("payload-member-mismatch");
        }
    }

    private static async Task ExtractMemberAsync(ZipArchive archive, FfmpegPayloadMember member, string destination, CancellationToken token)
    {
        var entries = archive.Entries.Where(entry => string.Equals(entry.FullName, member.ArchivePath, StringComparison.OrdinalIgnoreCase))
            .Take(2).ToArray();
        if (entries.Length != 1 || !string.Equals(entries[0].FullName, member.ArchivePath, StringComparison.Ordinal) ||
            entries[0].Length != member.Bytes || IsLinkedEntry(entries[0]))
            throw Mismatch("payload-member-mismatch");

        await using var source = entries[0].Open();
        await using var target = new FileStream(Path.Combine(destination, member.FileName), FileMode.CreateNew,
            FileAccess.Write, FileShare.None, 81920, useAsync: true);
        await CopyAsync(source, target, member.Bytes, member.Sha256, "payload-member-mismatch", token).ConfigureAwait(false);
    }

    private static bool IsLinkedEntry(ZipArchiveEntry entry) => ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000
        || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0;

    private static async Task CopyAsync(Stream source, Stream target, long size, string expected, string failure, CancellationToken token)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[81920];
        long written = 0;
        while (await source.ReadAsync(buffer, token).ConfigureAwait(false) is var count && count > 0)
        {
            if (count > size - written)
                throw Mismatch(failure);
            await target.WriteAsync(buffer.AsMemory(0, count), token).ConfigureAwait(false);
            hash.AppendData(buffer, 0, count);
            written += count;
        }

        if (written != size || !string.Equals(Convert.ToHexString(hash.GetHashAndReset()), expected, StringComparison.OrdinalIgnoreCase))
            throw Mismatch(failure);
    }

    private static FfmpegSetupFailure Mismatch(string code) => new(code, "replace-payload-from-approved-source");
}
