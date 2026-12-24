using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;
using Microsoft.Extensions.Logging;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Applies ordinary track-tag requests to the selected desktop-owned native catalog.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-local-review uses independent native readback without writing linked audio.</remarks>
internal sealed class NativeReplicaTrackTags(LiteDbDesktopPlaylistStore store, INativeLibraryWorker worker,
    NativeWorkspaceCatalog native, NativeLibraryBinding binding, LibraryBatchScope scope, Guid agreement, Guid jobOwner) : INativeReplicaTrackTags
{
    private readonly INativeEditOutbox outbox = store;

    /// <inheritdoc />
    public async Task<Outcome<NativeReplicaTagBaseline>> ReadAsync(Guid trackId, CancellationToken token)
    {
        var opened = await native.ReadAsync(binding, token, allowNewMappings: false).ConfigureAwait(false);
        if (opened is not Outcome<NativeWorkspaceRows>.Success { Value: var rows })
            return LiteDbDesktopPlaylistStore.DirectCatalogFailure<NativeWorkspaceRows, NativeReplicaTagBaseline>(opened);
        var item = rows.NativeRecords.FirstOrDefault(candidate => candidate.StableEntityId == trackId && candidate.Record.Kind == NativeEntityKind.Item);
        return item is not null && rows.Tracks.TryGetValue(trackId, out var track) && track["SourceRevision"].AsInt64 > 0
            ? new Outcome<NativeReplicaTagBaseline>.Success(new(item.Record, track["SourceRevision"].AsInt64))
            : new Outcome<NativeReplicaTagBaseline>.Invalid([new("native-replica-track-not-found")]);
    }

    /// <inheritdoc />
    public async Task<Outcome<LibraryJobReceipt>> WriteAsync(Guid trackId, long expectedRevision, ImmutableSortedDictionary<string, string?> patch,
        Guid operationId, CancellationToken token)
    {
        var prepared = await store.PrepareNativeReplicaTagEditAsync(scope, agreement, binding.LocalCatalogId, operationId, trackId, expectedRevision, patch, null, token)
            .ConfigureAwait(false);
        if (prepared is Outcome<NativeEditOutboxEntry?>.Success { Value: null })
        {
            var read = await ReadAsync(trackId, token).ConfigureAwait(false);
            if (read is not Outcome<NativeReplicaTagBaseline>.Success { Value: var current })
                return LiteDbDesktopPlaylistStore.DirectCatalogFailure<NativeReplicaTagBaseline, LibraryJobReceipt>(read);
            prepared = await store.PrepareNativeReplicaTagEditAsync(scope, agreement, binding.LocalCatalogId, operationId, trackId, expectedRevision, patch, current, token)
                .ConfigureAwait(false);
        }
        if (prepared is not Outcome<NativeEditOutboxEntry?>.Success accepted)
            return LiteDbDesktopPlaylistStore.DirectCatalogFailure<NativeEditOutboxEntry?, LibraryJobReceipt>(prepared);
        if (accepted.Value is not { } entry)
            return new Outcome<LibraryJobReceipt>.DependencyFailure("native-edit-local-approval-unavailable", true);
        if (entry.AcceptedNativeRevision is { } prior)
            return Published(operationId, prior);

        var completed = await CompleteAsync(outbox, worker, entry, token).ConfigureAwait(false);
        return completed switch
        {
            Outcome<NativeEditOutboxEntry>.Success { Value.AcceptedNativeRevision: { } revision } => Published(operationId, revision),
            Outcome<NativeEditOutboxEntry>.Success => new Outcome<LibraryJobReceipt>.DependencyFailure("native-edit-readback-unavailable", true),
            _ => LiteDbDesktopPlaylistStore.DirectCatalogFailure<NativeEditOutboxEntry, LibraryJobReceipt>(completed)
        };
    }

    /// <inheritdoc />
    public async Task<Outcome<LibraryJobStatus>> ReadJobAsync(Guid jobId, CancellationToken token)
    {
        var stored = await store.ReadNativeReplicaTagEditAsync(scope, agreement, binding.LocalCatalogId, jobId, token).ConfigureAwait(false);
        if (stored is not Outcome<NativeEditOutboxEntry?>.Success { Value: var edit })
            return LiteDbDesktopPlaylistStore.DirectCatalogFailure<NativeEditOutboxEntry?, LibraryJobStatus>(stored);
        return edit is null ? new Outcome<LibraryJobStatus>.Invalid([new("library-job-not-found")]) :
            new Outcome<LibraryJobStatus>.Success(new(jobId, jobOwner, edit.AcceptedNativeRevision ?? 1,
                edit.AcceptedNativeRevision.HasValue ? LibraryJobPhase.Published : LibraryJobPhase.Running, CatalogRevision: edit.AcceptedNativeRevision));
    }

    private Outcome<LibraryJobReceipt> Published(Guid id, long revision) =>
        new Outcome<LibraryJobReceipt>.Success(new(id, jobOwner, revision));

    /// <summary>Resumes interrupted ordinary tag edits from their original approvals before exposing new desktop commands.</summary>
    internal static async Task ResumePendingAsync(LiteDbDesktopPlaylistStore store, INativeLibraryWorker worker, Guid origin, ILogger logger,
        CancellationToken token)
    {
        var pending = await store.ReadPendingNativeReplicaTagEditsAsync(origin, token).ConfigureAwait(false);
        if (pending is not Outcome<IReadOnlyList<NativeEditOutboxEntry>>.Success { Value: var edits })
            return;
        foreach (var entry in edits)
        {
            token.ThrowIfCancellationRequested();
            var result = await CompleteAsync(store, worker, entry, token).ConfigureAwait(false);
            if (result is Outcome<NativeEditOutboxEntry>.DependencyFailure unavailable)
                logger.LogWarning("Native edit {OperationId} still needs recovery ({Code}).", entry.Key.OperationId, unavailable.Code);
            else if (result is Outcome<NativeEditOutboxEntry>.Conflict conflict)
                logger.LogWarning("Native edit {OperationId} reached a recovery conflict ({Code}).", entry.Key.OperationId, conflict.Code);
        }
    }

    private static async Task<Outcome<NativeEditOutboxEntry>> CompleteAsync(INativeEditOutbox owner, INativeLibraryWorker worker,
        NativeEditOutboxEntry entry, CancellationToken token)
    {
        var observed = await NativeLocalBatchPublisher.ReadOrApplyAsync(worker, entry, token).ConfigureAwait(false);
        return observed is Outcome<NativeApplyVerification>.Success { Value: var readback }
            ? await owner.CompleteNativeEditAsync(entry.Key, readback, CancellationToken.None).ConfigureAwait(false)
            : LiteDbDesktopPlaylistStore.DirectCatalogFailure<NativeApplyVerification, NativeEditOutboxEntry>(observed);
    }
}
