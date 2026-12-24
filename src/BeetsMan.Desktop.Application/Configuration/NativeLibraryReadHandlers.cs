using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.Configuration;

/// <summary>Routes scoped native catalog query, inspection and diagnostic retry through the selected worker.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query and ac-inspection use read-only stock snapshots and publish only verified owner results.</remarks>
public sealed class NativeLibraryReadHandlers(INativeLibraryWorker worker, INativeCatalogReadScopeResolver scopes,
    INativeMusicGridResultOwner grid, INativeLibraryInspectionMedia? media = null) :
    IQueryHandler<OpenNativeMusicGrid, MusicGridResult>,
    IQueryHandler<InspectNativeLibrary, NativeLibraryInspectionResult>,
    IQueryHandler<RetryNativeLibraryInspection, NativeLibraryInspectionResult>
{
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
        ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    /// <summary>Registers the native read actions with the same dispatcher used by the shared grid.</summary>
    public RequestDispatcher.Builder Register(RequestDispatcher.Builder builder) => builder
        .RegisterQuery<OpenNativeMusicGrid, MusicGridResult>(this)
        .RegisterQuery<InspectNativeLibrary, NativeLibraryInspectionResult>(this)
        .RegisterQuery<RetryNativeLibraryInspection, NativeLibraryInspectionResult>(this);

    /// <inheritdoc />
    public async Task<Outcome<MusicGridResult>> HandleAsync(OpenNativeMusicGrid query, RequestContext context, CancellationToken token)
    {
        if (query.SurfaceId == Guid.Empty || !Enum.IsDefined(query.Kind) || query.Terms.IsDefault ||
            query.Terms.Any(term => term is null || term.Contains('\0')))
            return new Outcome<MusicGridResult>.Invalid([new("native-query-terms-invalid", nameof(query.Terms))]);
        // FR-NATIVELIBRARY-001#ac-native-query keeps header sorts separate from stock terms (2026-12-13).
        if (query.DisplaySort is { } sort && (!Enum.IsDefined(sort.Key) || sort.Key == CatalogSortKey.PlaylistOrder ||
            sort.Grouping != CatalogGrouping.None || sort.PreservePlaylistOccurrences))
            return new Outcome<MusicGridResult>.Invalid([new("native-query-display-sort-invalid", nameof(query.DisplaySort))]);
        var attempt = grid.BeginOpen(query, context);
        var resolved = await ResolveAsync(query.ExpectedOwner, context, token).ConfigureAwait(false);
        if (resolved is not Outcome<NativeLibraryBinding>.Success { Value: var owner })
            return LibraryBatchHandlers.CopyFailure<NativeLibraryBinding, MusicGridResult>(resolved);

        var request = new NativeWorkerRequest(NativeWorkerOperation.Query, Locations(owner), Query: new(query.Kind, [.. query.Terms]));
        var reply = await worker.ExecuteAsync(request, token).ConfigureAwait(false);
        var current = await ResolveAsync(query.ExpectedOwner, context, token, owner).ConfigureAwait(false);
        if (current is not Outcome<NativeLibraryBinding>.Success)
            return LibraryBatchHandlers.CopyFailure<NativeLibraryBinding, MusicGridResult>(current);
        return reply.Status switch
        {
            NativeWorkerStatus.Success when reply.Query is { } read && read.Kind == query.Kind &&
                read.Matches is not null && read.Matches.All(match => match is { Entity: { } entity, AlbumItems: not null } &&
                    entity.Kind == query.Kind && (query.Kind == NativeEntityKind.Album || match.AlbumItems.Length == 0)) =>
                await grid.OpenAsync(owner, query, read, context, attempt, token).ConfigureAwait(false),
            NativeWorkerStatus.Success => new Outcome<MusicGridResult>.DependencyFailure("native-query-readback-invalid", true),
            NativeWorkerStatus.Invalid => new Outcome<MusicGridResult>.Invalid([new(reply.Code ?? "native-query-terms-invalid", nameof(query.Terms))]),
            NativeWorkerStatus.Stale or NativeWorkerStatus.Conflict =>
                new Outcome<MusicGridResult>.Conflict(reply.Code ?? "native-query-owner-changed", owner.Revision),
            _ => new Outcome<MusicGridResult>.DependencyFailure(reply.Code ?? "native-query-unavailable", reply.Status != NativeWorkerStatus.Unsupported)
        };
    }

    /// <inheritdoc />
    public Task<Outcome<NativeLibraryInspectionResult>> HandleAsync(InspectNativeLibrary query, RequestContext context, CancellationToken token) =>
        InspectAsync(query.ExpectedOwner, null, context, token);

    /// <inheritdoc />
    public Task<Outcome<NativeLibraryInspectionResult>> HandleAsync(RetryNativeLibraryInspection query, RequestContext context, CancellationToken token) =>
        InspectAsync(query.ExpectedOwner, query.ConfigurationPath, context, token);

    private async Task<Outcome<NativeLibraryInspectionResult>> InspectAsync(NativeCatalogScope scope, string? selectedConfiguration,
        RequestContext context, CancellationToken token)
    {
        if (selectedConfiguration is not null && !TryGetQualifiedPath(selectedConfiguration, out selectedConfiguration))
            return new Outcome<NativeLibraryInspectionResult>.Invalid([new("native-inspection-configuration-invalid", "ConfigurationPath")]);
        var resolved = await ResolveAsync(scope, context, token).ConfigureAwait(false);
        if (resolved is not Outcome<NativeLibraryBinding>.Success { Value: var owner })
            return LibraryBatchHandlers.CopyFailure<NativeLibraryBinding, NativeLibraryInspectionResult>(resolved);

        var locations = Locations(owner);
        var checksCandidate = selectedConfiguration is not null &&
            !string.Equals(selectedConfiguration, locations.ConfigurationPath, PathComparison);
        var inspected = checksCandidate ? locations with { ConfigurationPath = selectedConfiguration! } : locations;
        var reply = await worker.ExecuteAsync(new(NativeWorkerOperation.Inspect, inspected,
            VerifyConfigurationRepair: checksCandidate), token).ConfigureAwait(false);
        var current = await ResolveAsync(scope, context, token, owner).ConfigureAwait(false);
        if (current is not Outcome<NativeLibraryBinding>.Success)
            return LibraryBatchHandlers.CopyFailure<NativeLibraryBinding, NativeLibraryInspectionResult>(current);

        if (reply is { Status: NativeWorkerStatus.Success, Inspection: { Capabilities: { ReadCatalog: true } capabilities } stock } &&
            string.Equals(capabilities.CapabilityDigest, owner.CapabilityDigest, StringComparison.Ordinal) &&
            (!checksCandidate || NativeReplicaEnrollmentProtocol.IsScopeDigest(stock.ConfigurationFingerprint)) &&
            TryGetStatistics(stock, out var statistics))
        {
            var inspection = new NativeLibraryInspectionResult(scope, statistics, NativeFieldCapabilities.Describe(capabilities), null);
            if (media is null)
                return new Outcome<NativeLibraryInspectionResult>.Success(inspection);
            var availability = await media.ReadAsync(owner, stock.Items, context, token).ConfigureAwait(false);
            if (availability is not Outcome<NativeLibraryMediaAvailability>.Success { Value: var counts })
                return LibraryBatchHandlers.CopyFailure<NativeLibraryMediaAvailability, NativeLibraryInspectionResult>(availability);
            var selected = await ResolveAsync(scope, context, token, owner).ConfigureAwait(false);
            return selected is Outcome<NativeLibraryBinding>.Success
                ? new Outcome<NativeLibraryInspectionResult>.Success(inspection with { Media = counts })
                : LibraryBatchHandlers.CopyFailure<NativeLibraryBinding, NativeLibraryInspectionResult>(selected);
        }

        var code = reply.Status == NativeWorkerStatus.Success ? "native-inspection-readback-invalid" : reply.Code ?? "native-inspection-unavailable";
        var diagnostic = DescribeFailure(code, reply.DiagnosticSubject, scope, inspected);
        return new Outcome<NativeLibraryInspectionResult>.Success(new(scope, null, [], diagnostic));
    }

    private async Task<Outcome<NativeLibraryBinding>> ResolveAsync(NativeCatalogScope scope, RequestContext context, CancellationToken token,
        NativeLibraryBinding? prior = null)
    {
        var selected = await scopes.ResolveAsync(context, token).ConfigureAwait(false);
        if (selected is Outcome<NativeLibraryBinding>.Success { Value: var owner } &&
            (scope != NativeCatalogScope.FromBinding(owner) || (prior is not null && prior != owner)))
            return new Outcome<NativeLibraryBinding>.Conflict("native-query-owner-changed", owner.Revision);
        return selected;
    }

    private static NativeLibraryLocations Locations(NativeLibraryBinding owner) => new(owner.ConfigPath, owner.CatalogPath, owner.MusicRoot);

    private static bool TryGetStatistics(NativeCatalogInspection inspection, out NativeLibraryStatistics? statistics)
    {
        statistics = null;
        if (inspection.Items is null || inspection.Albums is null ||
            inspection.Items.Any(item => item is null || item.Kind != NativeEntityKind.Item ||
                !double.IsFinite(item.DurationSeconds) || item.DurationSeconds < 0) ||
            inspection.Albums.Any(album => album is null || album.Kind != NativeEntityKind.Album))
            return false;

        var seconds = inspection.Items.Sum(item => item.DurationSeconds);
        if (seconds >= TimeSpan.MaxValue.TotalSeconds)
            return false;
        statistics = new(inspection.Items.Length, inspection.Albums.Length,
            inspection.Items.Count(item => item.AlbumNativeKey is null), TimeSpan.FromSeconds(seconds));
        return true;
    }

    private static NativeInspectionDiagnostic DescribeFailure(string code, string? reportedSubject, NativeCatalogScope owner,
        NativeLibraryLocations locations)
    {
        if (NativeConfigurationRepairErrors.IsRepairable(code))
        {
            var subject = code.StartsWith("native-config-include-", StringComparison.Ordinal) &&
                TryGetQualifiedPath(reportedSubject, out var include) ? include! : locations.ConfigurationPath;
            return new(code, NativeInspectionAction.ReviewConfiguration,
                "Choose a valid configuration for the selected native library.", owner, locations, subject);
        }

        var resource = code.StartsWith("native-catalog-", StringComparison.Ordinal) ? locations.CatalogPath :
            code == "native-library-api-unavailable" && TryGetQualifiedPath(reportedSubject, out var module) ? module! : "beets";
        return new(code, NativeInspectionAction.ReviewNativeOperation,
            "Retry inspection after checking the native beets installation and the selected catalog.", owner, locations, resource);
    }

    private static bool TryGetQualifiedPath(string? path, out string? qualified)
    {
        qualified = null;
        if (path is null || !Path.IsPathFullyQualified(path) || path.Any(char.IsControl))
            return false;
        try { qualified = Path.GetFullPath(path); }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }
        return true;
    }
}
