using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.NativeManagement;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Bootstrap;

/// <summary>Loads one local native binding and activates its Library after the owning migration gate.</summary>
/// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-legacy-selection and FR-LIBRARY-001#ac-offline preserve the previous view until native readback is verified.</remarks>
internal sealed class NativeCatalogActivation(NativeReferenceMigrationScope scope, INativeLibraryBindingStore bindings,
    INativeReferenceMigrationStore migration, NativeWorkspaceCatalog source, LiteDbCatalogReader reader,
    Func<CancellationToken, Task<Outcome<SelectedRegisteredNativeReplica?>>> registered) :
    ICommandHandler<RefreshNativeLibraryCatalog, NativeLibraryActivation>, IDisposable
{
    private readonly SemaphoreSlim lane = new(1, 1);

    /// <inheritdoc />
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-update-write verifies the explicit Library owner's scope independently of startup repair.</remarks>
    public async Task<Outcome<NativeLibraryActivation>> HandleAsync(RefreshNativeLibraryCatalog command, CommandContext context,
        CancellationToken token)
    {
        if (command.ExpectedOwner is not { } expected)
            return await RefreshAsync(token, command.ConfigurationFingerprint).ConfigureAwait(false);
        var selected = await ((INativeManagementOwnerResolver)reader).ResolveAsync(context.Request, writable: false, token).ConfigureAwait(false);
        if (selected is not Outcome<NativeManagementCatalogOwner>.Success { Value.Binding: var binding })
            return Forward(selected);
        if (!MatchesOwner(expected, binding) || command.ConfigurationFingerprint is not null)
            return new Outcome<NativeLibraryActivation>.Conflict("native-library-binding-changed", binding.Revision);
        return await RefreshAsync(token, null, expected).ConfigureAwait(false);
    }

    /// <summary>Revalidates the selected source independently of the presentation or host connection.</summary>
    /// <param name="token">Cancels the activation before publishing the verified projection.</param>
    /// <returns>The active projection state, pending review, or the typed dependency outcome.</returns>
    internal Task<Outcome<NativeLibraryActivation>> RefreshAsync(CancellationToken token) => RefreshAsync(token, null);

    /// <summary>Reopens the selected owner and publishes only a verified current projection.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-update-write checks the expected Library owner inside the read lane.</remarks>
    private async Task<Outcome<NativeLibraryActivation>> RefreshAsync(CancellationToken token, string? configurationFingerprint,
        NativeCatalogScope? expected = null)
    {
        if (configurationFingerprint is not null && !NativeReplicaEnrollmentProtocol.IsScopeDigest(configurationFingerprint))
            return new Outcome<NativeLibraryActivation>.Invalid([new("native-configuration-repair-proof-invalid")]);
        try { await lane.WaitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return new Outcome<NativeLibraryActivation>.Cancelled(); }
        try
        {
            var found = await bindings.ReadNativeLibraryBindingAsync(scope.ProfileId, token).ConfigureAwait(false);
            if (found is not Outcome<NativeLibraryBinding?>.Success { Value: var binding })
                return Forward(found);
            if (binding is null)
                return configurationFingerprint is null
                    ? await OpenRegisteredAsync(token, expected).ConfigureAwait(false)
                    : new Outcome<NativeLibraryActivation>.Conflict("native-configuration-repair-stale", null);

            if (expected is { } current && !MatchesOwner(current, binding))
                return new Outcome<NativeLibraryActivation>.Conflict("native-library-binding-changed", binding.Revision);
            var catalog = await source.ReadAsync(binding, token, allowNewMappings: configurationFingerprint is null,
                expectedConfigurationFingerprint: configurationFingerprint).ConfigureAwait(false);
            if (catalog is not Outcome<NativeWorkspaceRows>.Success { Value: var rows })
                return Forward(catalog);
            var checkedMigration = await migration.ReadNativeReferenceMigrationStatusAsync(scope, token).ConfigureAwait(false);
            if (checkedMigration is not Outcome<NativeReferenceMigrationStatus>.Success { Value: var status })
                return Forward(checkedMigration);

            if (status.RequiresReview)
                return new Outcome<NativeLibraryActivation>.Success(new(binding, true, false, rows.Tracks.Count, rows.Albums.Count));
            if (status.Receipt is { } verified)
            {
                if (verified.Review.Scope != scope || verified.Review.ReviewId != binding.MigrationReviewId ||
                    verified.Review.LibraryId != binding.LibraryId || verified.Review.LocalCatalogId != binding.LocalCatalogId ||
                    verified.BindingRevision > binding.Revision)
                    return new Outcome<NativeLibraryActivation>.Conflict("native-library-binding-changed", verified.BindingRevision);
            }
            else
            {
                var empty = await migration.CompleteEmptyNativeReferenceMigrationAsync(scope, token).ConfigureAwait(false);
                if (empty is not Outcome<NativeReferenceMigrationReceipt>.Success { Value: var receipt })
                    return Forward(empty);
                if (receipt.Review.LibraryId != binding.LibraryId || receipt.Review.LocalCatalogId != binding.LocalCatalogId)
                    return new Outcome<NativeLibraryActivation>.Conflict("native-library-binding-changed", receipt.BindingRevision);
                binding = binding with { MigrationReviewId = receipt.Review.ReviewId, Revision = receipt.BindingRevision };
                rows = rows with { Binding = binding };
            }

            token.ThrowIfCancellationRequested();
            reader.ActivateNativeCatalog(rows);
            return new Outcome<NativeLibraryActivation>.Success(new(binding, false, true, rows.Tracks.Count, rows.Albums.Count));
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { return new Outcome<NativeLibraryActivation>.Cancelled(); }
        finally { lane.Release(); }
    }

    /// <summary>Reads only the accepted Registered native owner selected by the current workspace.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-update-write prevents changing Registered owners during explicit refresh.</remarks>
    private async Task<Outcome<NativeLibraryActivation>> OpenRegisteredAsync(CancellationToken token, NativeCatalogScope? expected)
    {
        var found = await registered(token).ConfigureAwait(false);
        if (found is not Outcome<SelectedRegisteredNativeReplica?>.Success { Value: var selected }) return Forward(found);
        if (expected is { } current && (selected is null || !MatchesOwner(current, selected.Binding)))
            return new Outcome<NativeLibraryActivation>.Conflict("native-library-binding-changed", selected?.Binding.Revision);
        if (selected is null) return new Outcome<NativeLibraryActivation>.Success(new(null, false, false, 0, 0));
        var observed = await source.ReadAsync(selected.Binding, token, allowNewMappings: false).ConfigureAwait(false);
        if (observed is not Outcome<NativeWorkspaceRows>.Success { Value: var rows }) return Forward(observed);
        token.ThrowIfCancellationRequested();
        reader.ActivateNativeCatalog(rows, selected.AgreementId, selected.SnapshotId);
        return new Outcome<NativeLibraryActivation>.Success(new(selected.Binding, false, true, rows.Tracks.Count, rows.Albums.Count));
    }

    /// <summary>Checks the exact binding identity shown by Library.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-update-write keeps the actual selected catalog independent of other desktop scopes.</remarks>
    internal static bool MatchesOwner(NativeCatalogScope expected, NativeLibraryBinding binding) => expected.LibraryId == binding.LibraryId &&
        expected.LocalCatalogId == binding.LocalCatalogId && expected.BindingRevision == binding.Revision;

    /// <inheritdoc />
    public void Dispose() => lane.Dispose();

    private static Outcome<NativeLibraryActivation> Forward<T>(Outcome<T> failure) => failure switch
    {
        Outcome<T>.Invalid invalid => new Outcome<NativeLibraryActivation>.Invalid(invalid.Issues),
        Outcome<T>.Conflict conflict => new Outcome<NativeLibraryActivation>.Conflict(conflict.Code, conflict.ActualRevision),
        Outcome<T>.Cancelled => new Outcome<NativeLibraryActivation>.Cancelled(),
        Outcome<T>.DependencyFailure dependency => new Outcome<NativeLibraryActivation>.DependencyFailure(dependency.Code, dependency.Retryable),
        _ => throw new InvalidOperationException("The native catalog operation did not report a failure.")
    };
}
