using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.NativeManagement;

/// <summary>Reviews exact native catalog and media effects without changing either owner during preview.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-update-write keeps the three tag directions independently approved.</remarks>
public sealed partial class NativeTagEffectHandlers(INativeManagementOwnerResolver owners, INativeLibraryBindingStore mappings,
    INativeLibraryWorker worker, INativeManagementReviewStore reviews, INativeTagEffectFileOwner files,
    Func<RequestContext, LibraryBatchHandlers?>? batches = null) :
    ICommandHandler<PreviewEditNativeCatalogFields, NativeTagEffectReview>,
    ICommandHandler<PreviewReadNativeFileTags, NativeTagEffectReview>,
    ICommandHandler<PreviewWriteNativeFileTags, NativeTagEffectReview>,
    ICommandHandler<ApplyNativeTagTransfer, NativeTagEffectReceipt>, ICommandHandler<CancelNativeTagTransfer, bool>,
    INativeTagEffectBatchRunner
{
    /// <summary>Registers the reviewed native metadata actions with the owning dispatcher.</summary>
    public RequestDispatcher.Builder Register(RequestDispatcher.Builder builder) => builder
        .RegisterCommand<PreviewEditNativeCatalogFields, NativeTagEffectReview>(this)
        .RegisterCommand<PreviewReadNativeFileTags, NativeTagEffectReview>(this)
        .RegisterCommand<PreviewWriteNativeFileTags, NativeTagEffectReview>(this)
        .RegisterCommand<ApplyNativeTagTransfer, NativeTagEffectReceipt>(this)
        .RegisterCommand<CancelNativeTagTransfer, bool>(this);

    /// <inheritdoc />
    public async Task<Outcome<NativeTagEffectReview>> HandleAsync(PreviewEditNativeCatalogFields command, CommandContext context,
        CancellationToken token)
    {
        if (command.Targets.IsDefaultOrEmpty || command.Targets.Any(target => target is null || target.Target is null ||
            !ValidProposals(target.Target.Kind, target.Fields)))
            return Invalid<NativeTagEffectReview>("native-tag-effect-invalid-field");
        var resolved = await ObserveAsync([.. command.Targets.Select(target => target.Target)], context.Request, token).ConfigureAwait(false);
        if (resolved is not Outcome<TagObservation>.Success { Value: var observed })
            return Forward<TagObservation, NativeTagEffectReview>(resolved);

        var targets = observed.Entities.Select((entity, index) => new NativeTagEffectTarget(
            WithCatalogChanges(entity, command.Targets[index].Fields), null)).ToImmutableArray();
        return await SaveDraftAsync(observed, NativeTagEffectDirection.CatalogOnly, targets, token).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<Outcome<NativeTagEffectReview>> HandleAsync(PreviewReadNativeFileTags command, CommandContext context,
        CancellationToken token) => PreviewTransferAsync(command.Item, command.Fields, NativeTagEffectDirection.FileToCatalog,
        context.Request, token);

    /// <inheritdoc />
    public Task<Outcome<NativeTagEffectReview>> HandleAsync(PreviewWriteNativeFileTags command, CommandContext context,
        CancellationToken token) => PreviewTransferAsync(command.Item, command.Fields, NativeTagEffectDirection.CatalogToFile,
        context.Request, token);

    private async Task<Outcome<NativeTagEffectReview>> PreviewTransferAsync(NativeCatalogTagTarget input, ImmutableArray<string> fields,
        NativeTagEffectDirection direction, RequestContext context, CancellationToken token)
    {
        if (input is not { Kind: NativeEntityKind.Item } || fields.IsDefaultOrEmpty ||
            fields.Distinct(StringComparer.Ordinal).Count() != fields.Length || fields.Any(field => !Editable(input.Kind, field)))
            return Invalid<NativeTagEffectReview>("native-tag-effect-invalid-field");
        var result = await ObserveAsync([input], context, token).ConfigureAwait(false);
        if (result is not Outcome<TagObservation>.Success { Value: var observed })
            return Forward<TagObservation, NativeTagEffectReview>(result);

        var selected = observed.Entities[0];
        if (selected.Before.RelativeAudioPath is not { } relative ||
            !NativeReplicaMedia.IsSafeRelativePath(relative) ||
            await files.InspectAsync(observed.Owner.Binding.MusicRoot, relative, token).ConfigureAwait(false) is not { } media)
            return Conflict<NativeTagEffectReview>("native-tag-effect-file-unavailable");
        var read = await files.ReadFieldsAsync(observed.Owner.Binding.MusicRoot, media, fields, token).ConfigureAwait(false);
        if (read is not Outcome<ImmutableArray<NativeField>>.Success { Value: var embedded })
            return Forward<ImmutableArray<NativeField>, NativeTagEffectReview>(read);
        if (!embedded.Select(field => field.Name).SequenceEqual(fields, StringComparer.Ordinal) ||
            !ValidProposals(input.Kind, embedded))
            return Invalid<NativeTagEffectReview>("native-tag-effect-file-fields-unsupported");

        var prepared = direction == NativeTagEffectDirection.FileToCatalog ? WithCatalogChanges(selected, embedded) :
            selected with { Fields = [.. embedded.Select(before => new NativeMaintenanceFieldDelta(before,
                ReadLogicalField(selected.Before, before.Name)))] };
        return await SaveDraftAsync(observed, direction, [new(prepared, media)], token).ConfigureAwait(false);
    }

    private async Task<Outcome<NativeTagEffectReview>> SaveDraftAsync(TagObservation observed, NativeTagEffectDirection direction,
        ImmutableArray<NativeTagEffectTarget> targets, CancellationToken token)
    {
        var review = new NativeTagEffectReview(observed.Scope, Guid.NewGuid(), 1, direction, observed.Observation, targets);
        var key = ReviewKey(observed.Scope, review.ReviewId);
        var entry = Encode(new(key, 1, observed.Scope.SnapshotId, observed.Scope.BindingRevision, 0,
            NativeManagementReviewState.Draft, null, null, [], string.Empty), new(review));
        var saved = await reviews.SaveAsync(entry, 0, token).ConfigureAwait(false);
        return saved is Outcome<NativeManagementReviewEntry>.Success
            ? Success(review) : Forward<NativeManagementReviewEntry, NativeTagEffectReview>(saved);
    }

    private static NativeMaintenanceScope Scope(NativeManagementCatalogOwner owner) => new(owner.Binding.LibraryId, owner.Binding.LocalCatalogId,
        owner.OriginInstanceId, owner.Binding.ProfileId, owner.Binding.Revision, owner.AgreementId, owner.SnapshotId);

    private static NativeLibraryLocations Locations(NativeLibraryBinding binding) => new(binding.ConfigPath, binding.CatalogPath, binding.MusicRoot);

    private static NativeManagementReviewKey ReviewKey(NativeMaintenanceScope scope, Guid reviewId) =>
        new(scope.LibraryId, scope.LocalCatalogId, scope.OriginInstanceId, scope.AgreementId, NativeManagementWorkflow.TagEffect, reviewId);

    private static NativeManagementReviewEntry Encode(NativeManagementReviewEntry entry, NativeTagEffectPayload payload)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(payload, NativeTagEffectJson.Default.NativeTagEffectPayload);
        return entry with { Payload = bytes, PayloadSha256 = Convert.ToHexString(SHA256.HashData(bytes)) };
    }

    private static Outcome<T> Success<T>(T value) => new Outcome<T>.Success(value);
    private static Outcome<T> Invalid<T>(string code) => new Outcome<T>.Invalid([new(code)]);
    private static Outcome<T> Conflict<T>(string code, long? revision = null) => new Outcome<T>.Conflict(code, revision);
    private static Outcome<T> Forward<TSource, T>(Outcome<TSource> source) => LibraryBatchHandlers.CopyFailure<TSource, T>(source);

    private static Outcome<T> WorkerFailure<T>(NativeWorkerReply reply, string fallback) => reply.Status switch
    {
        NativeWorkerStatus.Invalid => Invalid<T>(reply.Code ?? fallback),
        NativeWorkerStatus.Stale or NativeWorkerStatus.Conflict => Conflict<T>(reply.Code ?? fallback),
        _ => new Outcome<T>.DependencyFailure(reply.Code ?? fallback, reply.Status != NativeWorkerStatus.Unsupported)
    };

    private sealed record TagObservation(NativeManagementCatalogOwner Owner, NativeMaintenanceScope Scope,
        NativeMaintenanceObservation Observation, ImmutableArray<NativeMaintenanceEntity> Entities);
}
