using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.Configuration;

public sealed partial class NativeLibraryHandlers :
    ICommandHandler<PreviewNativeCatalogRepair, NativeCatalogRepairReview>,
    ICommandHandler<PreviewNativeConfigurationRepair, NativeCatalogRepairReview>,
    ICommandHandler<CommitNativeCatalogRepair, NativeLibraryBinding>,
    ICommandHandler<CancelNativeCatalogRepair, bool>
{
    private sealed record CatalogRepairInspection(NativeLibraryEffectiveSettings Settings,
        ImmutableArray<NativeCatalogRepairIdentity> Identities, string? ConfigurationFingerprint);
    private sealed record PendingCatalogRepair(NativeCatalogRepairReview Review, CatalogRepairInspection Inspection,
        ImmutableArray<NativeCatalogRepairWitness> Witnesses);

    private PendingCatalogRepair? pendingRepair;
    private (Guid ReviewId, NativeLibraryBinding Binding)? lastRepair;

    /// <summary>Inspects the alternate catalog read-only after establishing that the original is unavailable.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-startup-experience, ac-inspection and ac-native-readonly-open require positive proof of the same local owner.</remarks>
    public Task<Outcome<NativeCatalogRepairReview>> HandleAsync(PreviewNativeCatalogRepair command, CommandContext context,
        CancellationToken token) => PreviewRepairAsync(command.CatalogPath, NativeCatalogRepairTarget.Catalog, context, token);

    /// <summary>Reads a candidate YAML configuration within the same bound catalog and music root.</summary>
    public Task<Outcome<NativeCatalogRepairReview>> HandleAsync(PreviewNativeConfigurationRepair command, CommandContext context,
        CancellationToken token) => PreviewRepairAsync(command.ConfigurationPath, NativeCatalogRepairTarget.Configuration, context, token);

    private async Task<Outcome<NativeCatalogRepairReview>> PreviewRepairAsync(string path, NativeCatalogRepairTarget target,
        CommandContext context, CancellationToken token)
    {
        if (!CanRepairCatalog(context) || BindingRepository is not INativeCatalogRepairStore repairs)
            return new Outcome<NativeCatalogRepairReview>.Invalid([new("invalid-native-catalog-repair-scope")]);

        await lane.WaitAsync(token).ConfigureAwait(false);
        try
        {
            pendingRepair = null;
            var selected = await ReadLocalRepairBindingAsync(token).ConfigureAwait(false);
            if (selected is not Outcome<NativeLibraryBinding>.Success { Value: var current })
                return Forward<NativeLibraryBinding, NativeCatalogRepairReview>(selected);
            var configuration = target == NativeCatalogRepairTarget.Configuration;
            var locations = configuration ? new NativeLibraryLocations(path, current.CatalogPath, current.MusicRoot) :
                new NativeLibraryLocations(current.ConfigPath, path, current.MusicRoot);
            if (string.IsNullOrWhiteSpace(path) || !TryNormalize(locations, out var alternate) ||
                string.Equals(configuration ? alternate.ConfigurationPath : alternate.CatalogPath,
                    configuration ? current.ConfigPath : current.CatalogPath, PathComparison))
                return new Outcome<NativeCatalogRepairReview>.Invalid([new(configuration
                    ? "invalid-native-configuration-repair-path" : "invalid-native-catalog-repair-path")]);

            var inspection = await InspectRepairAsync(current, alternate, target, token).ConfigureAwait(false);
            if (inspection is not Outcome<CatalogRepairInspection>.Success { Value: var accepted })
                return Forward<CatalogRepairInspection, NativeCatalogRepairReview>(inspection);
            var evidence = await repairs.ReadNativeCatalogRepairEvidenceAsync(current, accepted.Identities, token,
                sameCatalogPath: configuration).ConfigureAwait(false);
            if (evidence is not Outcome<ImmutableArray<NativeCatalogRepairWitness>>.Success { Value: var witnesses })
                return Forward<ImmutableArray<NativeCatalogRepairWitness>, NativeCatalogRepairReview>(evidence);

            var review = new NativeCatalogRepairReview(Guid.NewGuid(), current, alternate, accepted.Settings,
                accepted.Identities.Count(row => row.Kind == NativeEntityKind.Item),
                accepted.Identities.Count(row => row.Kind == NativeEntityKind.Album))
            {
                Target = target,
                ConfigurationFingerprint = accepted.ConfigurationFingerprint
            };
            pendingRepair = new(review, accepted, witnesses);
            return new Outcome<NativeCatalogRepairReview>.Success(review);
        }
        finally { lane.Release(); }
    }

    /// <summary>Rechecks the old path, candidate stock identities, settings and owning revision before storing the reviewed path.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-startup-experience and TR-RECORDS-ARCH-001#ac-litedb-repositories prevent stale repair and preserve the original owner.</remarks>
    public async Task<Outcome<NativeLibraryBinding>> HandleAsync(CommitNativeCatalogRepair command, CommandContext context,
        CancellationToken token)
    {
        if (!CanRepairCatalog(context) || BindingRepository is not INativeCatalogRepairStore repairs || command.ReviewId == Guid.Empty)
            return new Outcome<NativeLibraryBinding>.Invalid([new("invalid-native-catalog-repair-scope")]);

        await lane.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var selected = await ReadLocalRepairBindingAsync(token).ConfigureAwait(false);
            if (selected is not Outcome<NativeLibraryBinding>.Success { Value: var current })
                return selected;
            if (lastRepair is { } completed && completed.ReviewId == command.ReviewId && completed.Binding == current)
                return selected;
            if (pendingRepair is not { } pending || pending.Review.ReviewId != command.ReviewId)
                return new Outcome<NativeLibraryBinding>.Conflict("native-catalog-repair-stale", current.Revision);

            pendingRepair = null;
            if (pending.Review.Current != current)
                return new Outcome<NativeLibraryBinding>.Conflict("native-catalog-repair-stale", current.Revision);
            var inspection = await InspectRepairAsync(current, pending.Review.Locations, pending.Review.Target, token).ConfigureAwait(false);
            if (inspection is not Outcome<CatalogRepairInspection>.Success { Value: var accepted })
                return Forward<CatalogRepairInspection, NativeLibraryBinding>(inspection);
            if (!accepted.Identities.SequenceEqual(pending.Inspection.Identities) || !SameSettings(accepted.Settings, pending.Inspection.Settings) ||
                !string.Equals(accepted.ConfigurationFingerprint, pending.Inspection.ConfigurationFingerprint, StringComparison.Ordinal))
                return new Outcome<NativeLibraryBinding>.Conflict("native-catalog-repair-stale", current.Revision);

            var saved = pending.Review.Target == NativeCatalogRepairTarget.Configuration
                ? await repairs.ReplaceNativeConfigurationAsync(current, pending.Review.Locations.ConfigurationPath, accepted.Identities,
                    pending.Witnesses, token).ConfigureAwait(false)
                : await repairs.ReattachNativeCatalogAsync(current, pending.Review.Locations.CatalogPath, accepted.Identities,
                    pending.Witnesses, token).ConfigureAwait(false);
            if (saved is Outcome<NativeLibraryBinding>.Success { Value: var reattached })
                lastRepair = (command.ReviewId, reattached);
            return saved;
        }
        finally { lane.Release(); }
    }

    /// <summary>Clears the exact uncommitted review without opening either file.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-startup-experience keeps cancellation free of catalog and binding changes.</remarks>
    public async Task<Outcome<bool>> HandleAsync(CancelNativeCatalogRepair command, CommandContext context, CancellationToken token)
    {
        if (!CanRepairCatalog(context) || command.ReviewId == Guid.Empty)
            return new Outcome<bool>.Invalid([new("invalid-native-catalog-repair-scope")]);

        await lane.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var found = pendingRepair?.Review.ReviewId == command.ReviewId;
            if (found)
                pendingRepair = null;
            return new Outcome<bool>.Success(found);
        }
        finally { lane.Release(); }
    }

    /// <summary>Limits repair to the configured owner and excludes a selected Direct or read-only Registered fallback.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-startup-experience does not grant authority to rebind a peer catalog.</remarks>
    private bool CanRepairCatalog(CommandContext context) => CanEditLocalDefaults(context.Request) && context.OperationId != Guid.Empty;

    /// <summary>Reads the configured local owner without consulting the Registered fallback.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract keeps the original local binding isolated from separately approved replicas.</remarks>
    private async Task<Outcome<NativeLibraryBinding>> ReadLocalRepairBindingAsync(CancellationToken token)
    {
        var selected = await BindingRepository.ReadNativeLibraryBindingAsync(RepairProfileId, token).ConfigureAwait(false);
        if (selected is not Outcome<NativeLibraryBinding?>.Success { Value: var binding })
            return Forward<NativeLibraryBinding?, NativeLibraryBinding>(selected);
        return binding is not null && binding.ProfileId == RepairProfileId && binding.LibraryId == RepairLibraryId
            ? new Outcome<NativeLibraryBinding>.Success(binding)
            : new Outcome<NativeLibraryBinding>.Conflict("native-catalog-repair-owner-unavailable", binding?.Revision);
    }

    /// <summary>Checks the original worker code and obtains the candidate's exact immutable stock identities.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-native-readonly-open scopes both invocations to Inspect and retains the reviewed capability boundary.</remarks>
    private async Task<Outcome<CatalogRepairInspection>> InspectRepairAsync(NativeLibraryBinding current, NativeLibraryLocations alternate,
        NativeCatalogRepairTarget target, CancellationToken token)
    {
        var original = await LibraryWorker.ExecuteAsync(new(NativeWorkerOperation.Inspect,
            new(current.ConfigPath, current.CatalogPath, current.MusicRoot)), token).ConfigureAwait(false);
        var configuration = target == NativeCatalogRepairTarget.Configuration;
        var repairable = configuration
            ? original.Status is NativeWorkerStatus.Unavailable or NativeWorkerStatus.Invalid &&
                NativeConfigurationRepairErrors.IsRepairable(original.Code)
            : original is { Status: NativeWorkerStatus.Unavailable, Code: "native-catalog-unavailable" };
        if (!repairable)
        {
            return original.Status == NativeWorkerStatus.Success
                ? new Outcome<CatalogRepairInspection>.Conflict(configuration ? "native-configuration-repair-original-available" :
                    "native-catalog-repair-original-available", current.Revision)
                : Forward<NativeLibraryEffectiveSettings, CatalogRepairInspection>(WorkerInspectionFailure(original));
        }

        var candidate = await LibraryWorker.ExecuteAsync(new(NativeWorkerOperation.Inspect, alternate,
            VerifyConfigurationRepair: configuration), token).ConfigureAwait(false);
        var read = ReadInspectionSettings(alternate, candidate);
        if (read is not Outcome<NativeLibraryEffectiveSettings>.Success { Value: var settings })
            return Forward<NativeLibraryEffectiveSettings, CatalogRepairInspection>(read);
        if (!string.Equals(settings.Capabilities.CapabilityDigest, current.CapabilityDigest, StringComparison.Ordinal))
            return new Outcome<CatalogRepairInspection>.Conflict("native-catalog-repair-capabilities-changed", current.Revision);

        var stock = candidate.Inspection!;
        if (configuration && !NativeReplicaEnrollmentProtocol.IsScopeDigest(stock.ConfigurationFingerprint))
            return new Outcome<CatalogRepairInspection>.DependencyFailure("native-configuration-repair-proof-unavailable", true);
        if (stock.Items.Any(row => row.Kind != NativeEntityKind.Item) || stock.Albums.Any(row => row.Kind != NativeEntityKind.Album))
            return new Outcome<CatalogRepairInspection>.Conflict("native-catalog-repair-identity-unverified", current.Revision);
        var identities = stock.Items.Concat(stock.Albums).Select(row => new NativeCatalogRepairIdentity(row.Kind, row.NativeKey, row.IdentityDigest));
        return new Outcome<CatalogRepairInspection>.Success(new(settings,
            [.. identities.OrderBy(row => row.Kind).ThenBy(row => row.NativeKey)], stock.ConfigurationFingerprint));
    }
}
