using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.Configuration;

/// <summary>Inspects one native catalog and persists selection through the owning desktop repository.</summary>
/// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-native-readonly-open, ac-effective-config and ac-legacy-selection isolate setup reads from catalog writes.</remarks>
public sealed partial class NativeLibraryHandlers(Guid profileId, Guid libraryId, INativeLibraryBindingStore store, INativeLibraryWorker worker,
    Func<CancellationToken, Task<Outcome<NativeLibraryBinding?>>>? readRegisteredBinding = null,
    INativeImportDefaultStore? nativeImportDefaults = null, Guid origin = default, Func<Guid?>? activeNativeCatalog = null) :
    IQueryHandler<GetNativeLibraryBinding, NativeLibraryBinding?>,
    IQueryHandler<GetNativeLibraryEffectiveSettings, NativeLibraryEffectiveSettings>,
    ICommandHandler<PreviewNativeLibrarySelection, NativeLibrarySelectionReview>,
    ICommandHandler<SelectNativeLibrary, NativeLibraryBinding>,
    ICommandHandler<CancelNativeLibrarySelection, bool>,
    ICommandHandler<SetNativeImportDefaultOverride, NativeLibraryEffectiveSettings>,
    IDisposable
{
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private readonly SemaphoreSlim lane = new(1, 1);
    private readonly INativeImportDefaultStore? importDefaults = nativeImportDefaults;
    private readonly Guid desktopOrigin = origin;
    private readonly Func<Guid?>? selectedNativeCatalog = activeNativeCatalog;
    private (NativeLibrarySelectionReview Review, Guid CatalogId)? pending;
    private (Guid ReviewId, NativeLibraryBinding Binding)? lastSelection;

    private Guid RepairProfileId => profileId;
    private Guid RepairLibraryId => libraryId;
    private INativeLibraryBindingStore BindingRepository => store;
    private INativeLibraryWorker LibraryWorker => worker;

    /// <summary>Registers the selection and effective settings routes for the active desktop profile.</summary>
    /// <param name="builder">The typed dispatcher composition for this workspace.</param>
    /// <returns>The dispatcher builder with the newly registered routes.</returns>
    public RequestDispatcher.Builder Register(RequestDispatcher.Builder builder) => builder
        .RegisterQuery<GetNativeLibraryBinding, NativeLibraryBinding?>(this)
        .RegisterQuery<GetNativeLibraryEffectiveSettings, NativeLibraryEffectiveSettings>(this)
        .RegisterCommand<SetNativeImportDefaultOverride, NativeLibraryEffectiveSettings>(this)
        .RegisterCommand<PreviewNativeLibrarySelection, NativeLibrarySelectionReview>(this)
        .RegisterCommand<SelectNativeLibrary, NativeLibraryBinding>(this)
        .RegisterCommand<CancelNativeLibrarySelection, bool>(this)
        .RegisterCommand<PreviewNativeCatalogRepair, NativeCatalogRepairReview>(this)
        .RegisterCommand<PreviewNativeConfigurationRepair, NativeCatalogRepairReview>(this)
        .RegisterCommand<CommitNativeCatalogRepair, NativeLibraryBinding>(this)
        .RegisterCommand<CancelNativeCatalogRepair, bool>(this);

    /// <inheritdoc />
    public Task<Outcome<NativeLibraryBinding?>> HandleAsync(GetNativeLibraryBinding query, RequestContext context, CancellationToken token) =>
        ReadSelectedBindingAsync(token);

    /// <inheritdoc />
    public async Task<Outcome<NativeLibraryEffectiveSettings>> HandleAsync(GetNativeLibraryEffectiveSettings query, RequestContext context,
        CancellationToken token)
    {
        var current = await ReadSelectedBindingAsync(token).ConfigureAwait(false);
        if (current is not Outcome<NativeLibraryBinding?>.Success { Value: var binding })
            return Forward<NativeLibraryBinding?, NativeLibraryEffectiveSettings>(current);
        if (binding is null)
            return new Outcome<NativeLibraryEffectiveSettings>.Invalid([new("native-library-selection-required")]);
        var inspected = await InspectAsync(new(binding.ConfigPath, binding.CatalogPath, binding.MusicRoot), token).ConfigureAwait(false);
        return inspected is Outcome<NativeLibraryEffectiveSettings>.Success { Value: var settings }
            ? await AddSelectedImportDefaultsAsync(binding, context, settings, token).ConfigureAwait(false) : inspected;
    }

    /// <inheritdoc />
    public async Task<Outcome<NativeLibrarySelectionReview>> HandleAsync(PreviewNativeLibrarySelection command, CommandContext context,
        CancellationToken token)
    {
        await lane.WaitAsync(token).ConfigureAwait(false);
        try
        {
            pending = null;
            if (!TryNormalize(command.Locations, out var locations))
                return new Outcome<NativeLibrarySelectionReview>.Invalid([new("invalid-native-library-locations", nameof(command.Locations))]);
            var existing = await ReadSelectedBindingAsync(token).ConfigureAwait(false);
            if (existing is not Outcome<NativeLibraryBinding?>.Success { Value: var binding })
                return Forward<NativeLibraryBinding?, NativeLibrarySelectionReview>(existing);
            if (binding is not null)
                return new Outcome<NativeLibrarySelectionReview>.Conflict("native-library-already-selected", binding.Revision);
            var inspected = await InspectAsync(locations, token).ConfigureAwait(false);
            if (inspected is not Outcome<NativeLibraryEffectiveSettings>.Success { Value: var settings })
                return Forward<NativeLibraryEffectiveSettings, NativeLibrarySelectionReview>(inspected);
            var review = new NativeLibrarySelectionReview(Guid.NewGuid(), locations, settings);
            pending = (review, Guid.NewGuid());
            return new Outcome<NativeLibrarySelectionReview>.Success(review);
        }
        finally { lane.Release(); }
    }

    /// <inheritdoc />
    public async Task<Outcome<NativeLibraryBinding>> HandleAsync(SelectNativeLibrary command, CommandContext context, CancellationToken token)
    {
        await lane.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (lastSelection is { } completed && completed.ReviewId == command.ReviewId)
                return new Outcome<NativeLibraryBinding>.Success(completed.Binding);
            if (pending is not { } selection || selection.Review.ReviewId != command.ReviewId)
                return new Outcome<NativeLibraryBinding>.Conflict("native-library-selection-stale", null);
            var locations = selection.Review.Locations;
            var inspection = await InspectAsync(locations, token).ConfigureAwait(false);
            if (inspection is not Outcome<NativeLibraryEffectiveSettings>.Success { Value: var settings })
                return Forward<NativeLibraryEffectiveSettings, NativeLibraryBinding>(inspection);
            if (!SameSettings(settings, selection.Review.Settings))
            {
                pending = null;
                return new Outcome<NativeLibraryBinding>.Conflict("native-selection-settings-changed", null);
            }
            var proposed = new NativeLibraryBinding(profileId, libraryId, selection.CatalogId, locations.ConfigurationPath,
                locations.CatalogPath, settings.MusicRoot, settings.Capabilities.CapabilityDigest, null, 0);
            var outcome = await store.SaveNativeLibraryBindingAsync(proposed, 0, token).ConfigureAwait(false);
            if (outcome is Outcome<NativeLibraryBinding>.Success { Value: var accepted })
            {
                lastSelection = (command.ReviewId, accepted);
                pending = null;
            }
            return outcome;
        }
        finally { lane.Release(); }
    }

    /// <inheritdoc />
    public async Task<Outcome<bool>> HandleAsync(CancelNativeLibrarySelection command, CommandContext context, CancellationToken token)
    {
        await lane.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var found = pending?.Review.ReviewId == command.ReviewId;
            if (found)
                pending = null;
            return new Outcome<bool>.Success(found);
        }
        finally { lane.Release(); }
    }

    /// <inheritdoc />
    public void Dispose() => lane.Dispose();

    private async Task<Outcome<NativeLibraryBinding?>> ReadSelectedBindingAsync(CancellationToken token)
    {
        var local = await store.ReadNativeLibraryBindingAsync(profileId, token).ConfigureAwait(false);
        return local is Outcome<NativeLibraryBinding?>.Success { Value: null } && readRegisteredBinding is not null
            ? await readRegisteredBinding(token).ConfigureAwait(false) : local;
    }

    /// <summary>Reads stock catalog configuration for initial native selection.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-native-readonly-open shares the read-only worker reply validation with catalog repair.</remarks>
    private async Task<Outcome<NativeLibraryEffectiveSettings>> InspectAsync(NativeLibraryLocations locations, CancellationToken token) =>
        ReadInspectionSettings(locations, await worker.ExecuteAsync(new(NativeWorkerOperation.Inspect, locations), token).ConfigureAwait(false));

    /// <summary>Projects only supported effective options from a successful stock read.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-effective-config keeps selection and catalog repair within the configured music root.</remarks>
    private static Outcome<NativeLibraryEffectiveSettings> ReadInspectionSettings(NativeLibraryLocations locations, NativeWorkerReply reply)
    {
        if (reply is { Status: NativeWorkerStatus.Success, Inspection: { Capabilities.ReadCatalog: true } inspected })
        {
            var options = inspected.Options;
            if (!string.Equals(Path.TrimEndingDirectorySeparator(options.MusicRoot), locations.MusicRoot, PathComparison))
                return new Outcome<NativeLibraryEffectiveSettings>.Invalid([new("native-music-root-does-not-match", nameof(locations.MusicRoot))]);
            return new Outcome<NativeLibraryEffectiveSettings>.Success(new([.. options.IncludedConfigurationPaths], locations.MusicRoot,
                [.. options.PathRules], options.ImportMode, options.MetadataProvider, inspected.Capabilities));
        }
        return WorkerInspectionFailure(reply);
    }

    /// <summary>Translates stock inspection errors into familiar setup outcomes.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-inspection preserves worker diagnostics across selection and repair.</remarks>
    private static Outcome<NativeLibraryEffectiveSettings> WorkerInspectionFailure(NativeWorkerReply reply) =>
        reply.Status switch
        {
            NativeWorkerStatus.Invalid or NativeWorkerStatus.Unsupported =>
                new Outcome<NativeLibraryEffectiveSettings>.Invalid([new(reply.Code ?? "native-catalog-incompatible")]),
            NativeWorkerStatus.Conflict or NativeWorkerStatus.Stale =>
                new Outcome<NativeLibraryEffectiveSettings>.Conflict(reply.Code ?? "native-library-changed", null),
            _ => new Outcome<NativeLibraryEffectiveSettings>.DependencyFailure(reply.Code ?? "native-catalog-unavailable", true)
        };

    private static bool TryNormalize(NativeLibraryLocations input, out NativeLibraryLocations locations)
    {
        locations = input;
        if (input is null || !Path.IsPathFullyQualified(input.ConfigurationPath) || !Path.IsPathFullyQualified(input.CatalogPath) ||
            !Path.IsPathFullyQualified(input.MusicRoot))
            return false;
        try
        {
            locations = new(Path.GetFullPath(input.ConfigurationPath), Path.GetFullPath(input.CatalogPath),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(input.MusicRoot)));
            return !string.Equals(locations.ConfigurationPath, locations.CatalogPath, PathComparison);
        }
        catch (ArgumentException) { return false; }
        catch (NotSupportedException) { return false; }
    }

    private static bool SameSettings(NativeLibraryEffectiveSettings current, NativeLibraryEffectiveSettings reviewed) =>
        current.Capabilities == reviewed.Capabilities && current.ImportMode == reviewed.ImportMode &&
        current.MetadataProvider == reviewed.MetadataProvider && string.Equals(current.MusicRoot, reviewed.MusicRoot, PathComparison) &&
        current.ConfigurationSources.SequenceEqual(reviewed.ConfigurationSources) && current.PathRules.SequenceEqual(reviewed.PathRules);

    private static Outcome<TTarget> Forward<TSource, TTarget>(Outcome<TSource> outcome) => outcome switch
    {
        Outcome<TSource>.Invalid invalid => new Outcome<TTarget>.Invalid(invalid.Issues),
        Outcome<TSource>.Conflict conflict => new Outcome<TTarget>.Conflict(conflict.Code, conflict.ActualRevision),
        Outcome<TSource>.Cancelled => new Outcome<TTarget>.Cancelled(),
        Outcome<TSource>.DependencyFailure failure => new Outcome<TTarget>.DependencyFailure(failure.Code, failure.Retryable),
        _ => throw new InvalidOperationException("Only failed outcomes can be forwarded.")
    };
}
