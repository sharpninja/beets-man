using System.Collections.Immutable;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;

namespace BeetsMan.Desktop.Bootstrap;

/// <summary>Routes main app requests under the configured desktop identity into the remembered Direct identity.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation keeps local conflict review available without opening the Direct key vault.</remarks>
internal sealed class DesktopDirectNativeConflictRoutes(Guid appOrigin, DirectPeerIdentityService identities,
    DirectNativeMetadataConflictHandlers reviews, DirectNativeMetadataResolutionHandler resolution,
    ICommandHandler<KeepDirectNativeLocalMetadata, DirectNativeLocalResolutionAdmission>? keepLocal = null,
    LiteDbDesktopPlaylistStore? appRecords = null, DirectNativeCatalogViews? catalogViews = null) :
    IQueryHandler<GetDirectNativeMetadataConflicts, ImmutableArray<DirectNativeMetadataConflict>>,
    IQueryHandler<ReviewDirectNativeMetadataResolution, DirectNativeMetadataResolutionReview>,
    ICommandHandler<KeepDirectNativePeerMetadata, DirectNativeMetadataResolutionReceipt>,
    ICommandHandler<KeepDirectNativeLocalMetadata, DirectNativeLocalResolutionAdmission>,
    IQueryHandler<GetDirectNativeAppRecordConflicts, ImmutableArray<DirectNativeAppRecordConflict>>,
    ICommandHandler<ResolveDirectNativeAppRecordConflict, DirectNativeAppRecordResolutionReceipt>,
    IQueryHandler<GetDirectNativeRatingConflicts, ImmutableArray<DirectNativeRatingConflict>>,
    ICommandHandler<ResolveDirectNativeRatingConflict, DirectNativeRatingResolutionReceipt>
{
    /// <summary>Registers the typed conflict routes with the main desktop dispatcher.</summary>
    internal void Register(RequestDispatcher.Builder routes) => routes
        .RegisterQuery<GetDirectNativeMetadataConflicts, ImmutableArray<DirectNativeMetadataConflict>>(this)
        .RegisterQuery<ReviewDirectNativeMetadataResolution, DirectNativeMetadataResolutionReview>(this)
        .RegisterCommand<KeepDirectNativePeerMetadata, DirectNativeMetadataResolutionReceipt>(this)
        .RegisterCommand<KeepDirectNativeLocalMetadata, DirectNativeLocalResolutionAdmission>(this)
        .RegisterQuery<GetDirectNativeAppRecordConflicts, ImmutableArray<DirectNativeAppRecordConflict>>(this)
        .RegisterCommand<ResolveDirectNativeAppRecordConflict, DirectNativeAppRecordResolutionReceipt>(this)
        .RegisterQuery<GetDirectNativeRatingConflicts, ImmutableArray<DirectNativeRatingConflict>>(this)
        .RegisterCommand<ResolveDirectNativeRatingConflict, DirectNativeRatingResolutionReceipt>(this);

    /// <inheritdoc />
    public Task<Outcome<ImmutableArray<DirectNativeMetadataConflict>>> HandleAsync(GetDirectNativeMetadataConflicts request,
        RequestContext context, CancellationToken token) => TranslateAsync(context, scoped => reviews.HandleAsync(request, scoped, token), token);

    /// <inheritdoc />
    public Task<Outcome<DirectNativeMetadataResolutionReview>> HandleAsync(ReviewDirectNativeMetadataResolution request,
        RequestContext context, CancellationToken token) => TranslateAsync(context, scoped => reviews.HandleAsync(request, scoped, token), token);

    /// <inheritdoc />
    public Task<Outcome<DirectNativeMetadataResolutionReceipt>> HandleAsync(KeepDirectNativePeerMetadata command,
        CommandContext context, CancellationToken token) => TranslateAsync(context.Request,
        scoped => resolution.HandleAsync(command, context with { Request = scoped }, token), token);

    /// <inheritdoc />
    public Task<Outcome<DirectNativeLocalResolutionAdmission>> HandleAsync(KeepDirectNativeLocalMetadata command,
        CommandContext context, CancellationToken token) => TranslateAsync(context.Request, scoped =>
        keepLocal?.HandleAsync(command, context with { Request = scoped }, token) ?? Task.FromResult<Outcome<DirectNativeLocalResolutionAdmission>>(
            new Outcome<DirectNativeLocalResolutionAdmission>.DependencyFailure("direct-native-keep-local-unavailable", false)), token);

    /// <inheritdoc />
    public Task<Outcome<ImmutableArray<DirectNativeAppRecordConflict>>> HandleAsync(GetDirectNativeAppRecordConflicts query,
        RequestContext context, CancellationToken token) => TranslateAsync(context, scoped =>
        ValidAppRecordTarget(query.Target, scoped) && appRecords is not null
            ? appRecords.ReadDirectNativeAppRecordConflictsAsync(query.Target, scoped.OriginInstanceId!.Value, token)
            : AppRecordScopeInvalid<ImmutableArray<DirectNativeAppRecordConflict>>(), token);

    /// <inheritdoc />
    public Task<Outcome<DirectNativeAppRecordResolutionReceipt>> HandleAsync(ResolveDirectNativeAppRecordConflict command,
        CommandContext context, CancellationToken token) => TranslateAsync(context.Request, scoped =>
        ValidAppRecordTarget(command.Target, scoped) && command.Expected?.Scope is not null && appRecords is not null
            ? appRecords.ResolveDirectNativeAppRecordConflictAsync(command, scoped.OriginInstanceId!.Value, context.OperationId, token)
            : AppRecordScopeInvalid<DirectNativeAppRecordResolutionReceipt>(), token);

    /// <inheritdoc />
    public Task<Outcome<ImmutableArray<DirectNativeRatingConflict>>> HandleAsync(GetDirectNativeRatingConflicts query,
        RequestContext context, CancellationToken token) => TranslateAsync(context, scoped => ReadRatingConflictsAsync(query, scoped, token), token);

    private async Task<Outcome<ImmutableArray<DirectNativeRatingConflict>>> ReadRatingConflictsAsync(GetDirectNativeRatingConflicts query,
        RequestContext scoped, CancellationToken token)
    {
        if (!ValidAppRecordTarget(query.Target, scoped) || appRecords is null)
            return RatingScopeInvalid<ImmutableArray<DirectNativeRatingConflict>>();
        var result = await appRecords.ReadDirectNativeRatingConflictsAsync(query.Target, scoped.OriginInstanceId!.Value, token).ConfigureAwait(false);
        return catalogViews is not null && result is Outcome<ImmutableArray<DirectNativeRatingConflict>>.Success { Value: var conflicts }
            ? new Outcome<ImmutableArray<DirectNativeRatingConflict>>.Success([.. conflicts.Select(conflict =>
                conflict with { TrackTitle = catalogViews.ReadNativeConflictTrackTitle(conflict.Token) })]) : result;
    }

    /// <inheritdoc />
    public Task<Outcome<DirectNativeRatingResolutionReceipt>> HandleAsync(ResolveDirectNativeRatingConflict command,
        CommandContext context, CancellationToken token) => TranslateAsync(context.Request, scoped =>
        ValidAppRecordTarget(command.Target, scoped) && command.Expected?.Scope is not null && appRecords is not null
            ? appRecords.ResolveDirectNativeRatingConflictAsync(command, scoped.OriginInstanceId!.Value, context.OperationId, token)
            : Task.FromResult(RatingScopeInvalid<DirectNativeRatingResolutionReceipt>()), token);

    private static bool ValidAppRecordTarget(DirectPeerCatalogTarget target, RequestContext context) =>
        target.AgreementId != Guid.Empty && target.LocalCatalogId != Guid.Empty &&
        (context.DirectCatalog is null || context.DirectCatalog == target);

    private static Task<Outcome<T>> AppRecordScopeInvalid<T>() => Task.FromResult<Outcome<T>>(
        new Outcome<T>.Invalid([new("direct-native-app-record-scope-invalid")]));

    private static Outcome<T> RatingScopeInvalid<T>() => new Outcome<T>.Invalid([new("direct-native-rating-scope-invalid")]);

    private async Task<Outcome<T>> TranslateAsync<T>(RequestContext context, Func<RequestContext, Task<Outcome<T>>> invoke, CancellationToken token)
    {
        if (appOrigin == Guid.Empty || context.OriginInstanceId != appOrigin || context.CorrelationId == Guid.Empty)
            return new Outcome<T>.Invalid([new("direct-native-conflict-app-origin-invalid")]);
        var result = await identities.ReadRememberedAsync(token).ConfigureAwait(false);
        if (result is not Outcome<DirectPeerIdentityRecord?>.Success { Value: var local })
            return LiteDbDesktopPlaylistStore.DirectCatalogFailure<DirectPeerIdentityRecord?, T>(result);
        return local is null ? new Outcome<T>.Invalid([new("direct-native-conflict-direct-identity-unavailable")]) :
            await invoke(context with { OriginInstanceId = local.Identity.InstanceId }).ConfigureAwait(false);
    }
}
