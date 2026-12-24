using System.Collections.Immutable;
using System.Security.Cryptography;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.Library;

/// <summary>Pins one native Item and its optional separately reviewed local audio bytes.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-local-review requires positive Item evidence and explicit file approval.</remarks>
public sealed record NativeRemovalEntry(Guid TrackId, long ExpectedNativeRevision, NativeEntityRecord Before, NativeLocalAudioFingerprint? Audio);

/// <summary>Retains the exact ordered preview and the native binding that supplied it.</summary>
public sealed record NativeRemovalPreview(RemovalPlan Plan, LibraryBatchScope Scope, Guid AgreementId, Guid SnapshotId, Guid LocalCatalogId,
    ImmutableArray<NativeRemovalEntry> Entries)
{
    /// <summary>Validates catalog and physical approvals without admitting any file effect to a native edit.</summary>
    public bool IsExact()
    {
        if (Scope.LibraryId == Guid.Empty || Scope.OriginInstanceId == Guid.Empty || AgreementId == Guid.Empty || SnapshotId == Guid.Empty ||
            LocalCatalogId == Guid.Empty || Scope.IsDirectPeer != Scope.NativeDirectCatalog.HasValue ||
            (Scope.NativeDirectCatalog is { } direct && (direct.AgreementId != AgreementId || direct.LocalCatalogId != LocalCatalogId)) ||
            Plan.LibraryId != (Scope.IsDirectPeer ? LocalCatalogId : Scope.LibraryId) || Plan.PlanId == Guid.Empty || Plan.CatalogRevision <= 0 ||
            !Enum.IsDefined(Plan.Mode) || Plan.ShareMembership is not null || Entries.IsDefaultOrEmpty || Plan.TrackIds.IsDefault ||
            Plan.TrackIds.Length != Entries.Length || Plan.AudioPaths.IsDefault ||
            Plan.AudioPaths.Length != (Plan.Mode == RemovalMode.CatalogAndAudio ? Entries.Length : 0))
            return false;

        var ids = new HashSet<Guid>();
        var nativeKeys = new HashSet<long>();
        var paths = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        for (var index = 0; index < Entries.Length; index++)
        {
            var entry = Entries[index];
            if (entry is null || entry.TrackId == Guid.Empty || entry.TrackId != Plan.TrackIds[index] || !ids.Add(entry.TrackId) ||
                entry.ExpectedNativeRevision is <= 0 or long.MaxValue ||
                entry.Before is not { Kind: NativeEntityKind.Item, NativeKey: > 0, Fields: not null } before ||
                !nativeKeys.Add(before.NativeKey) || !NativeReplicaEnrollmentProtocol.IsScopeDigest(before.IdentityDigest))
                return false;
            if (Plan.Mode == RemovalMode.CatalogAndAudio)
            {
                if (entry.Audio is not { Length: >= 0 } audio || !NativeReplicaMedia.IsSafeRelativePath(audio.RelativePath) ||
                    !NativeReplicaEnrollmentProtocol.IsScopeDigest(audio.Sha256) || string.IsNullOrWhiteSpace(audio.FileIdentity) ||
                    !string.Equals(audio.RelativePath, before.RelativeAudioPath, StringComparison.Ordinal) ||
                    !string.Equals(audio.RelativePath, Plan.AudioPaths[index], StringComparison.Ordinal) || !paths.Add(audio.RelativePath))
                    return false;
            }
            else if (entry.Audio is not null)
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>Derives one catalog-only operation per reviewed Item with a stable ID on restart or retry.</summary>
    public ImmutableArray<NativeApplyIntent> Effects(Guid parentOperationId)
    {
        if (parentOperationId == Guid.Empty || !IsExact())
            return [];
        return [.. Entries.Select(entry => new NativeApplyIntent(1,
            new(Scope.LibraryId, AgreementId, Scope.OriginInstanceId, ChildOperationId(parentOperationId, entry.TrackId)), LocalCatalogId,
            NativeEntityKind.Item, entry.TrackId, entry.Before, null, null, entry.ExpectedNativeRevision))];
    }

    /// <summary>Checks the exact public plan presented by the owning preview.</summary>
    public bool MatchesPlan(RemovalPlan plan) => plan.PlanId == Plan.PlanId && plan.LibraryId == Plan.LibraryId &&
        plan.CatalogRevision == Plan.CatalogRevision && plan.Mode == Plan.Mode && plan.ShareMembership is null &&
        !plan.TrackIds.IsDefault && plan.TrackIds.SequenceEqual(Plan.TrackIds) &&
        !plan.AudioPaths.IsDefault && plan.AudioPaths.SequenceEqual(Plan.AudioPaths, StringComparer.Ordinal);

    /// <summary>Compares the reviewed immutable effects and local file identity independently of deserialized array instances.</summary>
    public bool Matches(NativeRemovalPreview other, Guid parentOperationId) =>
        parentOperationId != Guid.Empty && IsExact() && other.IsExact() && other.Scope == Scope &&
        other.AgreementId == AgreementId && other.SnapshotId == SnapshotId &&
        other.LocalCatalogId == LocalCatalogId && MatchesPlan(other.Plan) &&
        Effects(parentOperationId).Select(NativeApprovalDigest.Compute)
            .SequenceEqual(other.Effects(parentOperationId).Select(NativeApprovalDigest.Compute), StringComparer.Ordinal) &&
        Entries.Select(entry => entry.Audio).SequenceEqual(other.Entries.Select(entry => entry.Audio));

    private static Guid ChildOperationId(Guid parent, Guid track)
    {
        ReadOnlySpan<byte> domain = "beetsman-native-removal-v1"u8;
        Span<byte> identity = stackalloc byte[domain.Length + 32];
        domain.CopyTo(identity);
        parent.TryWriteBytes(identity.Slice(domain.Length, 16));
        track.TryWriteBytes(identity[(domain.Length + 16)..]);
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(identity, digest);
        return new Guid(digest[..16]);
    }
}
