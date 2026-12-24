using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BeetsMan.Host.Contracts.V1;

/// <summary>Binds all offered audio to the exact source and native metadata baseline authorized for this replica.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume uses the approved library, agreement, source and baseline operation throughout transfer.</remarks>
public sealed record NativeReplicaMediaScope(NativeReplicaOperationKey Baseline, Guid LocalCatalogId,
    string SourceManifestDigest, string MetadataApprovalDigest);

/// <summary>Describes one exact file and every stable native item that refers to that approved path.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume keeps audio identities and item memberships independent of destination native keys.</remarks>
public sealed record NativeReplicaMediaFile(Guid FileId, string RelativePath, long Length, string Sha256, Guid[] StableItemIds);

/// <summary>Lists the exact source files required for audio completeness under the approved metadata baseline.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume keeps native catalog readiness independent from file delivery.</remarks>
public sealed record NativeReplicaMediaManifest(int Version, NativeReplicaMediaScope Scope, NativeReplicaMediaFile[] Files);

/// <summary>Retains the immutable digest of the admitted media manifest.</summary>
/// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract prevents changing accepted content or memberships on restart.</remarks>
public sealed record NativeApprovedReplicaMedia(NativeReplicaMediaManifest Manifest, string ApprovedManifestDigest);

/// <summary>Identifies a file transfer within one precise approved manifest and local replica scope.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume prevents a different agreement or file from reusing a partial transfer.</remarks>
public sealed record NativeReplicaMediaFileKey(NativeReplicaMediaScope Scope, string ApprovedManifestDigest, Guid FileId);

/// <summary>Records only bytes already flushed and independently verifiable under their original file identity.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume recovers the exact durable prefix after interruption.</remarks>
public sealed record NativeReplicaMediaCheckpoint(NativeReplicaMediaFileKey File, long VerifiedBytes, string PrefixSha256);

/// <summary>Carries a contiguous bounded range and its independently checked digest.</summary>
/// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract binds every range to the same admitted file.</remarks>
public sealed record NativeReplicaMediaRange(NativeReplicaMediaFileKey File, long Offset, ImmutableArray<byte> Bytes, string Sha256);

/// <summary>Distinguishes verified audio from an incomplete, changed or competing receiver path.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume projects audio availability from independent filesystem evidence.</remarks>
public enum NativeReplicaMediaStatus
{
    Missing = 1,
    Partial = 2,
    Reused = 3,
    Complete = 4,
    Conflict = 5,
    Invalid = 6,
    Unavailable = 7
}

/// <summary>Reports the current locally observed file state and the exact verified byte count.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-baseline-resume counts only fully read-back resident or published audio as available.</remarks>
public sealed record NativeReplicaMediaReadback(NativeReplicaMediaFileKey File, NativeReplicaMediaStatus Status,
    long VerifiedBytes, string? Sha256, string? Code = null);

/// <summary>Canonicalizes the approved manifest and checks the precise association with its metadata baseline.</summary>
/// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract leaves local paths and consent enforcement at the owning boundary.</remarks>
public static class NativeReplicaMedia
{
    private const string PrivateStageDirectory = ".beetsman-peer";
    /// <summary>Bounds each independently verified audio range for Direct and Registered Host transfers.</summary>
    public const int RangeBytes = 32 * 1024;

    /// <summary>Computes the typed digest used during admission and all subsequent range requests.</summary>
    public static string ComputeDigest(NativeReplicaMediaManifest manifest) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(manifest, NativeReplicaMediaJson.Default.NativeReplicaMediaManifest)));

    /// <summary>Builds the media scope for the exact approved metadata baseline.</summary>
    public static NativeReplicaMediaScope ScopeFor(NativeApprovedReplicaBaseline baseline) => new(baseline.Intent.Key,
        baseline.Intent.LocalCatalogId, baseline.Intent.SourceManifestDigest, baseline.ApprovedIntentDigest);

    /// <summary>Derives a stable identity for a source path within this metadata baseline.</summary>
    public static Guid FileId(NativeReplicaMediaScope scope, string relativePath)
    {
        var key = scope.Baseline;
        var text = FormattableString.Invariant($"beetsman-replica-media-file-v1\n{key.LibraryId:N}\n{key.AgreementId:N}\n{key.OriginInstanceId:N}\n{key.OperationId:N}\n{scope.LocalCatalogId:N}\n{relativePath}");
        return new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(text)).AsSpan(0, 16), bigEndian: true);
    }

    /// <summary>Returns the expected initial prefix for an admitted file operation.</summary>
    public static NativeReplicaMediaCheckpoint Start(NativeReplicaMediaFileKey key) => new(key, 0, Convert.ToHexString(SHA256.HashData([])));

    /// <summary>Checks that the approved manifest has unique safe paths, exact file identities and valid content bounds.</summary>
    public static bool IsApproved(NativeApprovedReplicaMedia? approval)
    {
        if (approval?.Manifest is not { Version: 1, Scope: { Baseline: { } key } scope, Files: { } files } manifest ||
            key.LibraryId == Guid.Empty || key.AgreementId == Guid.Empty || key.OriginInstanceId == Guid.Empty || key.OperationId == Guid.Empty ||
            scope.LocalCatalogId == Guid.Empty || !IsDigest(scope.SourceManifestDigest, allowLowercase: true) || !IsDigest(scope.MetadataApprovalDigest) ||
            !IsDigest(approval.ApprovedManifestDigest)) return false;
        var ids = new HashSet<Guid>();
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var items = new HashSet<Guid>();
        return files.All(file => file is { Length: > 0, StableItemIds.Length: > 0 } && file.FileId != Guid.Empty &&
            ids.Add(file.FileId) && IsSafeRelativePath(file.RelativePath) && paths.Add(file.RelativePath) && IsDigest(file.Sha256) &&
            file.StableItemIds.All(item => item != Guid.Empty && items.Add(item))) &&
            string.Equals(approval.ApprovedManifestDigest, ComputeDigest(manifest), StringComparison.Ordinal);
    }

    /// <summary>Verifies that each approved native item with an audio path belongs to its exact offered file.</summary>
    public static bool MatchesBaseline(NativeApprovedReplicaMedia media, NativeApprovedReplicaBaseline baseline)
    {
        return baseline?.Intent is { Version: 1, Records: { } entries } intent &&
            string.Equals(baseline.ApprovedIntentDigest, NativeReplicaProvisioning.ComputeDigest(intent), StringComparison.Ordinal) &&
            MatchesBaseline(media, ScopeFor(baseline), entries);
    }

    /// <summary>Checks exact item membership from a verified native baseline's source records and accepted scope.</summary>
    public static bool MatchesBaseline(NativeApprovedReplicaMedia media, NativeReplicaMediaScope scope, IReadOnlyList<NativeReplicaBaselineEntry> entries)
    {
        if (entries is null || !IsApproved(media) || scope != media.Manifest.Scope) return false;
        var memberships = media.Manifest.Files.SelectMany(file => file.StableItemIds.Select(item => (Item: item, file.RelativePath)))
            .ToDictionary(item => item.Item, item => item.RelativePath);
        foreach (var entry in entries)
        {
            if (entry?.Record is null) return false;
            if (entry.Record.Kind != NativeEntityKind.Item || entry.Record.RelativeAudioPath is not { } path) continue;
            if (!memberships.Remove(entry.StableEntityId, out var offered) || !string.Equals(path, offered, StringComparison.Ordinal)) return false;
        }
        return memberships.Count == 0;
    }

    /// <summary>Checks that owning readbacks cover every agreed audio file at its exact approved content identity.</summary>
    /// <remarks>The caller supplies current receiver observations. Metadata readiness has its own publication transaction.</remarks>
    public static bool IsComplete(NativeApprovedReplicaMedia media, IReadOnlyCollection<NativeReplicaMediaReadback> readbacks)
    {
        if (!IsApproved(media) || media.Manifest.Files.Length != readbacks.Count) return false;
        var files = media.Manifest.Files.ToDictionary(file => file.FileId);
        foreach (var receipt in readbacks)
        {
            if (receipt is not { File: { } key, Status: NativeReplicaMediaStatus.Reused or NativeReplicaMediaStatus.Complete } ||
                key.Scope != media.Manifest.Scope || !string.Equals(key.ApprovedManifestDigest, media.ApprovedManifestDigest, StringComparison.Ordinal) ||
                !files.Remove(key.FileId, out var expected) || receipt.VerifiedBytes != expected.Length ||
                !string.Equals(receipt.Sha256, expected.Sha256, StringComparison.Ordinal)) return false;
        }
        return files.Count == 0;
    }

    /// <summary>Checks if a path is contained, portable across Windows and Linux and outside private app staging.</summary>
    public static bool IsSafeRelativePath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return false;
        var parts = path.Split('/');
        return !parts[0].Equals(PrivateStageDirectory, StringComparison.OrdinalIgnoreCase) && parts.All(part =>
            part.Length > 0 && part[^1] is not ('.' or ' ') && part.IndexOfAny(['\\', ':', '<', '>', '"', '|', '?', '*']) < 0 &&
            !part.Any(char.IsControl) && !IsDeviceName(part));
    }

    /// <summary>Recognizes an exact SHA-256 digest in the declared encoding.</summary>
    public static bool IsDigest(string? value, bool allowLowercase = false) => value is { Length: 64 } && value.All(character =>
        character is >= '0' and <= '9' or >= 'A' and <= 'F' || allowLowercase && character is >= 'a' and <= 'f');

    private static bool IsDeviceName(string part)
    {
        var separator = part.IndexOf('.', StringComparison.Ordinal);
        var stem = (separator < 0 ? part : part[..separator]).TrimEnd().ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" || stem.Length == 4 &&
            stem[3] is >= '0' and <= '9' or '¹' or '²' or '³' &&
            (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal));
    }
}

/// <summary>Serializes the transport-neutral admission and durable file-ownership records in trimmed builds.</summary>
[JsonSerializable(typeof(NativeReplicaMediaManifest))]
[JsonSerializable(typeof(NativeApprovedReplicaMedia))]
[JsonSerializable(typeof(NativeReplicaMediaFileKey))]
[JsonSerializable(typeof(NativeReplicaMediaCheckpoint))]
[JsonSerializable(typeof(NativeReplicaMediaReadback))]
public sealed partial class NativeReplicaMediaJson : JsonSerializerContext;
