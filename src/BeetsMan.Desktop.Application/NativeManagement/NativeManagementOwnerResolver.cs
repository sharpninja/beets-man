using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;

namespace BeetsMan.Desktop.Application.NativeManagement;

/// <summary>Identifies the local catalog and authorization owning a native management request.</summary>
/// <remarks>2026-12-13: TR-NATIVELIBRARY-ARCH-001#ac-contract retains the exact standalone, Registered or Direct catalog for a review and its recovery.</remarks>
/// <param name="Binding">The verified active local catalog paths and binding identity.</param>
/// <param name="OriginInstanceId">The authoring desktop instance.</param>
/// <param name="AgreementId">The selected local owner's enrolled agreement, when present.</param>
/// <param name="SnapshotId">The selected local owner's original accepted baseline, when present.</param>
public sealed record NativeManagementCatalogOwner(NativeLibraryBinding Binding, Guid OriginInstanceId, Guid? AgreementId, Guid? SnapshotId);

/// <summary>Resolves native management authorization before a repository or worker is opened.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-bulk-review and TR-NATIVELIBRARY-ARCH-001#ac-contract prevent retargeting a reviewed change after a native view switches.</remarks>
public interface INativeManagementOwnerResolver
{
    /// <summary>Checks the current active native owner and optionally its write authority.</summary>
    /// <param name="context">The caller's selected view and originating desktop identity.</param>
    /// <param name="writable">Requires the current owner to accept mutation admission.</param>
    /// <param name="token">Cancels the owner read.</param>
    /// <returns>The checked binding and authority or the typed selection failure.</returns>
    Task<Outcome<NativeManagementCatalogOwner>> ResolveAsync(RequestContext context, bool writable, CancellationToken token);
}

/// <summary>Gets the active native management scope before opening a Library result or workflow.</summary>
/// <remarks>2026-12-13: TR-NATIVELIBRARY-ARCH-001#ac-contract exposes the selected binding without granting effect or filesystem authority.</remarks>
public sealed record GetActiveNativeManagementOwner : IQuery<NativeCatalogScope?>;

/// <summary>Projects the current selected binding into its minimal typed Library identity.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query scopes presentation commands to the authorized native owner.</remarks>
public sealed class NativeManagementOwnerQuery(INativeManagementOwnerResolver owner)
    : IQueryHandler<GetActiveNativeManagementOwner, NativeCatalogScope?>
{
    /// <inheritdoc />
    public async Task<Outcome<NativeCatalogScope?>> HandleAsync(GetActiveNativeManagementOwner query, RequestContext context,
        CancellationToken token)
    {
        var resolved = await owner.ResolveAsync(context, writable: false, token).ConfigureAwait(false);
        return resolved switch
        {
            Outcome<NativeManagementCatalogOwner>.Success { Value.Binding: var binding } =>
                new Outcome<NativeCatalogScope?>.Success(new NativeCatalogScope(binding.LibraryId, binding.LocalCatalogId, binding.Revision)),
            Outcome<NativeManagementCatalogOwner>.DependencyFailure { Code: "native-management-catalog-unavailable" } =>
                new Outcome<NativeCatalogScope?>.Success(null),
            _ => LibraryBatchHandlers.CopyFailure<NativeManagementCatalogOwner, NativeCatalogScope?>(resolved)
        };
    }
}
