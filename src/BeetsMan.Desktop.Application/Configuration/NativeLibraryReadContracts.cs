using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.Configuration;

/// <summary>Identifies the exact selected library owner and its persisted binding revision.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query and ac-inspection fence queries and diagnostic reads against selection changes.</remarks>
public readonly record struct NativeCatalogScope(Guid LibraryId, Guid LocalCatalogId, long BindingRevision)
{
    /// <summary>Creates the expected scope for the currently resolved binding.</summary>
    public static NativeCatalogScope FromBinding(NativeLibraryBinding binding) => new(binding.LibraryId, binding.LocalCatalogId, binding.Revision);
}

/// <summary>Opens a continuous music grid in the order returned by the selected native catalog.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query preserves explicit Item/Album query terms and virtualizes the complete result.</remarks>
public sealed record OpenNativeMusicGrid(Guid SurfaceId, NativeCatalogScope ExpectedOwner,
    NativeEntityKind Kind, ImmutableArray<string> Terms, int InitialCount = 64) : IQuery<MusicGridResult>
{
    /// <summary>Gets the explicit shared column sort after stock beets selects the result.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query and FR-MUSICGRID-001 retain stock order until a header sort is requested.</remarks>
    public CatalogSort? DisplaySort { get; init; }
}

/// <summary>Reads the selected catalog's statistics, supported fields and current diagnostic.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-inspection uses the configured native runtime and its owning catalog.</remarks>
public sealed record InspectNativeLibrary(NativeCatalogScope ExpectedOwner) : IQuery<NativeLibraryInspectionResult>;

/// <summary>Observes the currently selected native owner again, optionally using one explicit configuration candidate.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-inspection verifies the chosen retry resource before any separately approved repair.</remarks>
public sealed record RetryNativeLibraryInspection(NativeCatalogScope ExpectedOwner, string? ConfigurationPath = null)
    : IQuery<NativeLibraryInspectionResult>;

/// <summary>Distinguishes supported editable fields from read-only and unsupported field proposals.</summary>
public enum NativeFieldDisposition { ReadOnly, Unsupported, Editable }

/// <summary>Describes one scoped native field, its wire value representation and editability.</summary>
public sealed record NativeFieldCapability(NativeEntityKind Kind, string Name, NativeFieldKind ValueKind, NativeFieldDisposition Disposition);

/// <summary>Contains the selected native owner's Item, Album and singleton counts and total duration.</summary>
public sealed record NativeLibraryStatistics(int Items, int Albums, int Singletons, TimeSpan Duration);

/// <summary>Counts the selected catalog's media as available, missing or unavailable in its active local copy.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-inspection reports independent physical availability for the owning native library.</remarks>
public sealed record NativeLibraryMediaAvailability(int Available, int Missing, int Unavailable);

/// <summary>Identifies the recovery action appropriate to the typed underlying native failure.</summary>
public enum NativeInspectionAction { ReviewConfiguration, ReviewNativeOperation }

/// <summary>Names the failure and owning resource without projecting the raw runtime exception.</summary>
public sealed record NativeInspectionDiagnostic(string Code, NativeInspectionAction Action, string Detail,
    NativeCatalogScope Owner, NativeLibraryLocations Locations, string Subject);

/// <summary>Contains the observed ready state or actionable failure for the exact native owner.</summary>
public sealed record NativeLibraryInspectionResult(NativeCatalogScope Owner, NativeLibraryStatistics? Statistics,
    ImmutableArray<NativeFieldCapability> Fields, NativeInspectionDiagnostic? Diagnostic)
{
    /// <summary>Gets the physical availability observed for the exact owner at inspection time.</summary>
    public NativeLibraryMediaAvailability? Media { get; init; }
}

/// <summary>Observes the selected native Items through the active local media owner.</summary>
public interface INativeLibraryInspectionMedia
{
    /// <summary>Reports exact scoped counts or the typed result of losing the selected owner during inspection.</summary>
    Task<Outcome<NativeLibraryMediaAvailability>> ReadAsync(NativeLibraryBinding binding,
        NativeEntityRecord[] items, RequestContext context, CancellationToken token);
}

/// <summary>Resolves the active native owner from the dispatcher's authorized workspace selection.</summary>
public interface INativeCatalogReadScopeResolver
{
    /// <summary>Resolves the owner and effective binding for one request in its standalone, Registered or Direct scope.</summary>
    Task<Outcome<NativeLibraryBinding>> ResolveAsync(RequestContext context, CancellationToken token);
}

/// <summary>Binds an exact native readback to the shared grid result and selection owner.</summary>
public interface INativeMusicGridResultOwner
{
    /// <summary>Reserves the position of one open request before it awaits native readback.</summary>
    Guid BeginOpen(OpenNativeMusicGrid request, RequestContext context);

    /// <summary>Opens an ordered result and retains the originating native memberships for selection.</summary>
    Task<Outcome<MusicGridResult>> OpenAsync(NativeLibraryBinding binding, OpenNativeMusicGrid request,
        NativeCatalogQueryReadback readback, RequestContext context, Guid attempt, CancellationToken token);
}
