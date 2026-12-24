using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.Configuration;

/// <summary>Reviews reattachment of the same unavailable local native catalog at another path.</summary>
/// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-startup-experience and ac-native-readonly-open inspect the chosen file before changing its recorded path.</remarks>
public sealed record PreviewNativeCatalogRepair(string CatalogPath) : ICommand<NativeCatalogRepairReview>;

/// <summary>Inspects a replacement configuration for the exact selected local catalog and music root.</summary>
/// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-startup-experience and ac-inspection support the approved Choose configuration repair action.</remarks>
public sealed record PreviewNativeConfigurationRepair(string ConfigurationPath) : ICommand<NativeCatalogRepairReview>;

/// <summary>Distinguishes replacement of the selected catalog file from its configuration file.</summary>
public enum NativeCatalogRepairTarget { Catalog, Configuration }

/// <summary>Recognizes native configuration failures before the catalog opens.</summary>
public static class NativeConfigurationRepairErrors
{
    /// <summary>Reports whether a static or effective configuration failure can use the owning configuration chooser.</summary>
    public static bool IsRepairable(string? code) => code is "native-config-unavailable" or "native-config-invalid" or
        "native-config-include-unavailable" or "native-config-include-invalid" or "native-config-include-cycle" or
        "native-effective-config-unavailable" or "native-config-music-root-unavailable" or "native-music-root-does-not-match" or
        "native-config-catalog-does-not-match";
}

/// <summary>Commits the specifically reviewed native catalog path after independently rechecking its owner.</summary>
/// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-startup-experience preserves profile, library, catalog and migration identities.</remarks>
public sealed record CommitNativeCatalogRepair(Guid ReviewId) : ICommand<NativeLibraryBinding>;

/// <summary>Discards a pending same-catalog reattachment review.</summary>
/// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-startup-experience keeps browsing and cancellation free of owning-store effects.</remarks>
public sealed record CancelNativeCatalogRepair(Guid ReviewId) : ICommand<bool>;

/// <summary>Shows the current binding, candidate locations and settings, and the number of positively matched identities.</summary>
/// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-inspection exposes inspection results without revealing unrelated native metadata.</remarks>
public sealed record NativeCatalogRepairReview(Guid ReviewId, NativeLibraryBinding Current, NativeLibraryLocations Locations,
    NativeLibraryEffectiveSettings Settings, int VerifiedItems, int VerifiedAlbums)
{
    /// <summary>Gets the only location eligible for replacement by this review.</summary>
    public NativeCatalogRepairTarget Target { get; init; }
    /// <summary>Gets the exact fingerprint of all inspected configuration sources for a configuration replacement.</summary>
    public string? ConfigurationFingerprint { get; init; }
}

/// <summary>Identifies a stock-observed native row independently of editable metadata.</summary>
/// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract checks both resource kind and creation identity for each native key.</remarks>
public sealed record NativeCatalogRepairIdentity(NativeEntityKind Kind, long NativeKey, string IdentityDigest);

/// <summary>Pins an owning native mapping and whether an exact verified removal currently explains its absence.</summary>
/// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories retains the original reservation even after native removal.</remarks>
public sealed record NativeCatalogRepairWitness(NativeEntityKey Mapping, bool Retired);

/// <summary>Checks and reattaches a local binding on its existing repository lane.</summary>
/// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories compares the owning binding and exact native key reservations in one lane.</remarks>
public interface INativeCatalogRepairStore
{
    /// <summary>Matches a read-only native snapshot to the exact current mapping and qualifying retirement records.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-native-readonly-open requires positive stock evidence and rejects unknown or missing native identities.</remarks>
    Task<Outcome<ImmutableArray<NativeCatalogRepairWitness>>> ReadNativeCatalogRepairEvidenceAsync(NativeLibraryBinding current,
        ImmutableArray<NativeCatalogRepairIdentity> observed, CancellationToken cancellationToken, bool sameCatalogPath = false);

    /// <summary>Writes only the replacement path and next revision when the reviewed owning state still agrees.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-startup-experience and TR-RECORDS-ARCH-001#ac-litedb-repositories fence a stale or competing repair.</remarks>
    Task<Outcome<NativeLibraryBinding>> ReattachNativeCatalogAsync(NativeLibraryBinding current, string candidatePath,
        ImmutableArray<NativeCatalogRepairIdentity> observed, ImmutableArray<NativeCatalogRepairWitness> reviewed,
        CancellationToken cancellationToken);

    /// <summary>Commits only the reviewed configuration path and next revision, under the same catalog proof.</summary>
    Task<Outcome<NativeLibraryBinding>> ReplaceNativeConfigurationAsync(NativeLibraryBinding current, string candidatePath,
        ImmutableArray<NativeCatalogRepairIdentity> observed, ImmutableArray<NativeCatalogRepairWitness> reviewed,
        CancellationToken cancellationToken);
}
