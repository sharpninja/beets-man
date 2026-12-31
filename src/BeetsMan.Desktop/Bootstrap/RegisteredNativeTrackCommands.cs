using System.Collections.Concurrent;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Bootstrap;

/// <summary>Uses the currently selected registered replica for ordinary track tag commands.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-local-review retains the exact local approval while the registered Host is unavailable.</remarks>
internal sealed class RegisteredNativeTrackCommands(LiteDbDesktopPlaylistStore store, LiteDbCatalogReader reader, INativeLibraryWorker worker,
    LibraryBatchScope scope, LibraryBatchHandlers batches, INativeLocalAudioFileOwner? audio = null)
    : IRegisteredNativeTrackCommands, IRegisteredNativeRemoval, IQueryHandler<GetTrackTags, TrackTagSnapshot>,
    ICommandHandler<EditTrackTags, LibraryJobReceipt>, IQueryHandler<GetLibraryJob, LibraryJobStatus>,
    IQueryHandler<GetRemovalPlan, RemovalPlan>, ICommandHandler<RemoveTracks, LibraryJobReceipt>
{
    private readonly ConcurrentDictionary<SelectedRegisteredNativeReplica, SelectedTrackCommands> handlers = new();
    private readonly NativeWorkspaceCatalog native = new(store, worker);
    private readonly INativeLocalAudioFileOwner audioOwner = audio ?? new NativeLocalAudioFileOwner();

    /// <summary>Exposes the selected local tag owner even when no Host transport is configured.</summary>
    internal void RegisterLocalOnly(RequestDispatcher.Builder routes) => routes
        .RegisterQuery<GetTrackTags, TrackTagSnapshot>(this)
        .RegisterCommand<EditTrackTags, LibraryJobReceipt>(this)
        .RegisterQuery<GetLibraryJob, LibraryJobStatus>(this)
        .RegisterQuery<GetRemovalPlan, RemovalPlan>(this)
        .RegisterCommand<RemoveTracks, LibraryJobReceipt>(this);

    /// <inheritdoc />
    public async Task<Outcome<TrackTagSnapshot>?> TryReadTagsAsync(GetTrackTags query, RequestContext context, CancellationToken token)
    {
        var checkedOwner = await SelectAsync(context, false, token).ConfigureAwait(false);
        return checkedOwner switch
        {
            null => null,
            Outcome<SelectedTrackCommands>.Success { Value: var owner } => await owner.Tags.HandleAsync(query, context, token).ConfigureAwait(false),
            _ => LiteDbDesktopPlaylistStore.DirectCatalogFailure<SelectedTrackCommands, TrackTagSnapshot>(checkedOwner)
        };
    }

    /// <inheritdoc />
    public async Task<Outcome<LibraryJobReceipt>?> TryEditTagsAsync(EditTrackTags command, CommandContext context, CancellationToken token)
    {
        var checkedOwner = await SelectAsync(context.Request, true, token).ConfigureAwait(false);
        return checkedOwner switch
        {
            null => null,
            Outcome<SelectedTrackCommands>.Success { Value: var owner } => await owner.Tags.HandleAsync(command, context, token).ConfigureAwait(false),
            _ => LiteDbDesktopPlaylistStore.DirectCatalogFailure<SelectedTrackCommands, LibraryJobReceipt>(checkedOwner)
        };
    }

    public async Task<Outcome<RemovalPlan>?> TryPreviewRemovalAsync(GetRemovalPlan query, RequestContext context, CancellationToken token)
    {
        var checkedOwner = await SelectAsync(context, true, token).ConfigureAwait(false);
        return checkedOwner switch
        {
            null => null,
            Outcome<SelectedTrackCommands>.Success { Value: var owner } => await owner.Removal.HandleAsync(query, context, token).ConfigureAwait(false),
            _ => LiteDbDesktopPlaylistStore.DirectCatalogFailure<SelectedTrackCommands, RemovalPlan>(checkedOwner)
        };
    }

    public async Task<Outcome<LibraryJobReceipt>?> TryRemoveAsync(RemoveTracks command, CommandContext context, CancellationToken token)
    {
        var checkedOwner = await SelectAsync(context.Request, true, token).ConfigureAwait(false);
        return checkedOwner switch
        {
            null => null,
            Outcome<SelectedTrackCommands>.Success { Value: var owner } => await owner.Removal.HandleAsync(command, context, token).ConfigureAwait(false),
            _ => LiteDbDesktopPlaylistStore.DirectCatalogFailure<SelectedTrackCommands, LibraryJobReceipt>(checkedOwner)
        };
    }

    /// <inheritdoc />
    public async Task<Outcome<LibraryJobStatus>?> TryReadJobAsync(GetLibraryJob query, RequestContext context, CancellationToken token)
    {
        var checkedOwner = await SelectAsync(context, false, token).ConfigureAwait(false);
        if (checkedOwner is null) return null;
        if (checkedOwner is not Outcome<SelectedTrackCommands>.Success { Value: var owner })
            return LiteDbDesktopPlaylistStore.DirectCatalogFailure<SelectedTrackCommands, LibraryJobStatus>(checkedOwner);
        var job = await owner.Removal.ReadJobAsync(query, context, token).ConfigureAwait(false);
        if (job is Outcome<LibraryJobStatus>.Invalid { Issues: [{ Code: "library-job-not-found" }] })
            job = await owner.Tags.HandleAsync(query, context, token).ConfigureAwait(false);
        return job is Outcome<LibraryJobStatus>.Invalid { Issues: [{ Code: "library-job-not-found" }] } ? null : job;
    }

    private async Task<Outcome<SelectedTrackCommands>?> SelectAsync(RequestContext request, bool writable, CancellationToken token)
    {
        if (!reader.HasRegisteredNativeSelection)
            return null;
        if (request.OriginInstanceId != scope.OriginInstanceId || request.DirectCatalog is not null || request.CorrelationId == Guid.Empty)
            return new Outcome<SelectedTrackCommands>.Invalid([new("native-registered-origin-invalid")]);
        var selected = await store.ReadSelectedRegisteredNativeReplicaAsync(scope.LibraryId, scope.OriginInstanceId, token).ConfigureAwait(false);
        if (selected is not Outcome<SelectedRegisteredNativeReplica?>.Success { Value: var current })
            return LiteDbDesktopPlaylistStore.DirectCatalogFailure<SelectedRegisteredNativeReplica?, SelectedTrackCommands>(selected);
        if (current is null || !reader.UsesNativeSelection(current.Binding, current.AgreementId, current.SnapshotId))
            return new Outcome<SelectedTrackCommands>.Conflict("native-registered-activation-changed", null);
        if (writable)
        {
            var allowed = await store.CheckNativeReplicaTagEditAsync(scope, current.AgreementId, current.Binding.LocalCatalogId, token).ConfigureAwait(false);
            if (allowed is not Outcome<bool>.Success)
                return LiteDbDesktopPlaylistStore.DirectCatalogFailure<bool, SelectedTrackCommands>(allowed);
        }
        return new Outcome<SelectedTrackCommands>.Success(handlers.GetOrAdd(current, Create));

        SelectedTrackCommands Create(SelectedRegisteredNativeReplica selection) => new(
            new(scope.LibraryId, selection.AgreementId, selection.Binding.LocalCatalogId, scope.OriginInstanceId,
                new NativeReplicaTrackTags(store, worker, native, selection.Binding, scope, selection.AgreementId, scope.LibraryId), batches, scope.LibraryId),
            new(scope, scope.LibraryId, new NativeReplicaRemoval(store, worker, native, reader, scope, selection.Binding,
                selection.AgreementId, selection.SnapshotId, audioOwner), batches));
    }

    /// <summary>Reads tags from the selected registered replica or the standalone catalog's local projection.</summary>
    /// <remarks>2026-12-31: Open standalone Track Details without a Host under FR-PLAYBACKPROFILE-001#ac-track-details and FR-MEDIAWORKFLOW-001#ac-explicit-provider.</remarks>
    async Task<Outcome<TrackTagSnapshot>> IQueryHandler<GetTrackTags, TrackTagSnapshot>.HandleAsync(GetTrackTags query,
        RequestContext context, CancellationToken token)
    {
        var registered = await TryReadTagsAsync(query, context, token).ConfigureAwait(false);
        if (registered is not null)
            return registered;
        if (context.OriginInstanceId != scope.OriginInstanceId || context.DirectCatalog is not null || context.CorrelationId == Guid.Empty)
            return new Outcome<TrackTagSnapshot>.Invalid([new("native-standalone-origin-invalid")]);

        return await reader.ReadStandaloneTrackTagsAsync(scope, query.TrackId, token).ConfigureAwait(false);
    }

    async Task<Outcome<LibraryJobReceipt>> ICommandHandler<EditTrackTags, LibraryJobReceipt>.HandleAsync(EditTrackTags command,
        CommandContext context, CancellationToken token) => await TryEditTagsAsync(command, context, token).ConfigureAwait(false) ??
            HostUnavailable<LibraryJobReceipt>();

    async Task<Outcome<LibraryJobStatus>> IQueryHandler<GetLibraryJob, LibraryJobStatus>.HandleAsync(GetLibraryJob query,
        RequestContext context, CancellationToken token) => await TryReadJobAsync(query, context, token).ConfigureAwait(false) ??
            HostUnavailable<LibraryJobStatus>();

    async Task<Outcome<RemovalPlan>> IQueryHandler<GetRemovalPlan, RemovalPlan>.HandleAsync(GetRemovalPlan query,
        RequestContext context, CancellationToken token) => await TryPreviewRemovalAsync(query, context, token).ConfigureAwait(false) ??
            HostUnavailable<RemovalPlan>();

    async Task<Outcome<LibraryJobReceipt>> ICommandHandler<RemoveTracks, LibraryJobReceipt>.HandleAsync(RemoveTracks command,
        CommandContext context, CancellationToken token) => await TryRemoveAsync(command, context, token).ConfigureAwait(false) ??
            HostUnavailable<LibraryJobReceipt>();

    private sealed record SelectedTrackCommands(NativeReplicaTagHandlers Tags, NativeReplicaRemovalHandlers Removal);

    private static Outcome<T> HostUnavailable<T>() => new Outcome<T>.DependencyFailure("library-host-unconfigured", true);
}
