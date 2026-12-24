using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BeetsMan.MediaSetup;

/// <summary>One exact Windows-runtime file authorized for extraction.</summary>
public sealed record FfmpegPayloadMember(string ArchivePath, string FileName, long Bytes, string Sha256);

/// <summary>Build- and setup-owned pins for an explicitly chosen Windows x64 distribution.</summary>
/// <remarks>The package supplies the manifest digest through the installer action. Hosted redirects still require matching bytes.</remarks>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-wix-ffmpeg and TR-MEDIAWORKFLOW-ARCH-001#ac-contract require the manifest to authorize both runtime executables.</remarks>
public sealed record FfmpegProvisioningManifest(int SchemaVersion, string Distribution, string Version,
    long ArchiveBytes, string ArchiveSha256, Uri? DownloadUri, IReadOnlyList<FfmpegPayloadMember> Members)
{
    /// <summary>The setup manifest's fixed installed filename.</summary>
    public const string FileName = "ffmpeg-manifest.json";

    /// <summary>The bundled archive's fixed installed filename.</summary>
    public const string BundleName = "ffmpeg-payload.zip";

    /// <summary>The provisioning route derived from the verified manifest.</summary>
    [JsonIgnore]
    public bool IsBundled => DownloadUri is null;

    internal const long MaximumMemberBytes = 512 * 1024 * 1024;
    private const int MaximumManifestBytes = 256 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    };

    /// <summary>Reopens and parses the exact trusted UTF-8 manifest after checking its SHA-256.</summary>
    public static async Task<VerifiedFfmpegManifest> ReadAsync(string path, string expectedSha256, CancellationToken token)
    {
        if (!IsDigest(expectedSha256))
            throw InvalidManifest();

        try
        {
            await using var input = File.OpenRead(path);
            if (input.Length is <= 0 or > MaximumManifestBytes)
                throw InvalidManifest();

            var bytes = new byte[(int)input.Length];
            await input.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
            if (input.ReadByte() != -1 ||
                !string.Equals(Convert.ToHexString(SHA256.HashData(bytes)), expectedSha256, StringComparison.OrdinalIgnoreCase))
                throw InvalidManifest();

            var manifest = JsonSerializer.Deserialize<FfmpegProvisioningManifest>(bytes, JsonOptions);
            if (manifest is null || !manifest.IsValid())
                throw InvalidManifest();
            return new(manifest, bytes);
        }
        catch (Exception error) when (error is JsonException or EndOfStreamException or FileNotFoundException or DirectoryNotFoundException)
        {
            throw InvalidManifest();
        }
    }

    private bool IsValid() => SchemaVersion == 1 && !string.IsNullOrWhiteSpace(Distribution) && !string.IsNullOrWhiteSpace(Version)
        && ArchiveBytes is > 0 and <= MaximumMemberBytes && IsDigest(ArchiveSha256) && IsAllowedSource(DownloadUri)
        && Members is { Count: 2 } && Members.All(IsValidMember)
        && Members.Count(member => string.Equals(member.FileName, "ffmpeg.exe", StringComparison.Ordinal)) == 1
        && Members.Count(member => string.Equals(member.FileName, "ffprobe.exe", StringComparison.Ordinal)) == 1
        && Members.Select(member => member.ArchivePath).Distinct(StringComparer.OrdinalIgnoreCase).Count() == Members.Count;

    private static bool IsAllowedSource(Uri? uri) => uri is null ||
        (uri.IsAbsoluteUri && string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.Ordinal)
         && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0);

    private static bool IsValidMember(FfmpegPayloadMember? member) => member is not null
        && member.FileName is "ffmpeg.exe" or "ffprobe.exe"
        && member.Bytes is > 0 and <= MaximumMemberBytes && IsDigest(member.Sha256)
        && !string.IsNullOrWhiteSpace(member.ArchivePath)
        && member.ArchivePath.Split('/').All(segment => segment is not ("" or "." or "..") &&
            segment.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.'))
        && string.Equals(member.ArchivePath.Split('/')[^1], member.FileName, StringComparison.OrdinalIgnoreCase);

    private static bool IsDigest(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
    private static FfmpegSetupFailure InvalidManifest() => new("ffmpeg-manifest-invalid", "run-setup-with-verified-manifest");
}

/// <summary>The verified manifest and the exact bytes to carry forward into the installer.</summary>
public sealed class VerifiedFfmpegManifest
{
    internal VerifiedFfmpegManifest(FfmpegProvisioningManifest contents, byte[] bytes)
    {
        Contents = contents;
        Bytes = bytes;
    }

    /// <summary>Typed payload authorization.</summary>
    public FfmpegProvisioningManifest Contents { get; }

    /// <summary>Exact verified manifest content for packaging or ownership readback.</summary>
    public ReadOnlyMemory<byte> Bytes { get; }
}

/// <summary>A setup failure with a stable code and actionable recovery.</summary>
public sealed class FfmpegSetupFailure(string code, string recovery) : IOException(code)
{
    /// <summary>The reason for refusing or failing setup.</summary>
    public string Code { get; } = code;

    /// <summary>The step the operator can take to recover.</summary>
    public string Recovery { get; } = recovery;
}
