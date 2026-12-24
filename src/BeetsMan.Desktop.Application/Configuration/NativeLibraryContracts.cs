using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.Configuration;

/// <summary>Reads the explicitly selected native library in the active desktop profile.</summary>
/// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-legacy-selection leaves the existing profile intact before native selection.</remarks>
public sealed record GetNativeLibraryBinding : IQuery<NativeLibraryBinding?>;

/// <summary>Inspects the selected locations and prepares a revision-bound selection for display.</summary>
/// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-native-readonly-open asks the owning adapter for a read-only inspection.</remarks>
public sealed record PreviewNativeLibrarySelection(NativeLibraryLocations Locations) : ICommand<NativeLibrarySelectionReview>;

/// <summary>Records the exact locations and effective beets behavior observed during selection.</summary>
/// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-effective-config allows the listener to review only the supported effective settings.</remarks>
public sealed record NativeLibrarySelectionReview(Guid ReviewId, NativeLibraryLocations Locations, NativeLibraryEffectiveSettings Settings);

/// <summary>Confirms the exact locations already inspected within this profile.</summary>
/// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-legacy-selection binds explicit selection to the inspected proposal.</remarks>
public sealed record SelectNativeLibrary(Guid ReviewId) : ICommand<NativeLibraryBinding>;

/// <summary>Dismisses a proposed native library selection.</summary>
/// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-startup-experience allows setup cancellation without native effects.</remarks>
public sealed record CancelNativeLibrarySelection(Guid ReviewId) : ICommand<bool>;

/// <summary>Reads the effective settings for the active native binding.</summary>
/// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-effective-config uses the same selected beets configuration as the owning adapter.</remarks>
public sealed record GetNativeLibraryEffectiveSettings : IQuery<NativeLibraryEffectiveSettings>;

/// <summary>Contains the configuration fields available for display without native catalog rows or unrelated beets options.</summary>
/// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-effective-config presents the merged source paths and approved behavior.</remarks>
public sealed record NativeLibraryEffectiveSettings(ImmutableArray<string> ConfigurationSources, string MusicRoot,
    ImmutableArray<NativePathRule> PathRules, string ImportMode, string MetadataProvider, NativeAdapterCapabilities Capabilities,
    NativeLibraryBinding? Binding = null, NativeProfileImportDefaults? ProfileImportDefaults = null);

/// <summary>Revalidates the selected native binding and rebuilds its in-memory Library view.</summary>
/// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-legacy-selection waits for verified migration before switching the active Library.</remarks>
public sealed record RefreshNativeLibraryCatalog(string? ConfigurationFingerprint = null) : ICommand<NativeLibraryActivation>
{
    /// <summary>Pins the active owner when Library requests an explicit refresh.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-update-write and ac-inspection maintain the exact local catalog during a read-only refresh.</remarks>
    public NativeCatalogScope? ExpectedOwner { get; init; }
}

/// <summary>Reports whether the native Library is visible or awaiting an explicit selection or migration.</summary>
/// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-startup-experience lets startup route to the correct approved state.</remarks>
public sealed record NativeLibraryActivation(NativeLibraryBinding? Binding, bool RequiresMigration, bool Active, int ItemCount, int AlbumCount);
