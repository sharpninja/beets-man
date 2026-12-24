using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Resolves the exact selected catalog and commits its accepted configuration-sensitive amendment through the native outbox.</summary>
internal sealed class NativeConfiguredItemWorkspace(NativeReferenceMigrationScope scope, LiteDbDesktopPlaylistStore store,
    INativeLibraryWorker worker, LiteDbCatalogReader reader, Guid origin) : INativeConfiguredItemWriteOwner
{
    private readonly NativeWorkspaceCatalog native = new(store, worker);

    public async Task<Outcome<NativeConfiguredItemWriteReview>> PreviewAsync(Guid review, Guid item, string title, string? path,
        CancellationToken token)
    {
        var selected = await ReadSelectionAsync(token).ConfigureAwait(false);
        if (selected is not Outcome<ConfiguredOwner>.Success { Value: var owner })
            return Forward<ConfiguredOwner, NativeConfiguredItemWriteReview>(selected);
        var opened = await native.ReadAsync(owner.Binding, token, allowNewMappings: false).ConfigureAwait(false);
        if (opened is not Outcome<NativeWorkspaceRows>.Success { Value: var rows })
            return Forward<NativeWorkspaceRows, NativeConfiguredItemWriteReview>(opened);
        var mapped = rows.NativeRecords.FirstOrDefault(row => row.StableEntityId == item && row.Record.Kind == NativeEntityKind.Item);
        if (mapped is null || !rows.Tracks.TryGetValue(item, out var track) || !track["SourceRevision"].IsInt64 ||
            track["SourceRevision"].AsInt64 <= 0)
            return new Outcome<NativeConfiguredItemWriteReview>.Invalid([new("native-configured-item-not-found")]);
        var defaults = await ((INativeImportDefaultStore)store).ReadNativeImportDefaultAsync(owner.Binding, token).ConfigureAwait(false);
        if (defaults is not Outcome<StoredNativeImportDefault>.Success { Value: var current })
            return Forward<StoredNativeImportDefault, NativeConfiguredItemWriteReview>(defaults);
        var mode = current.Override switch { NativeImportFileOperation.Copy => "copy", NativeImportFileOperation.InPlace => "inplace", _ => null };
        var proposal = await worker.ExecuteAsync(new(NativeWorkerOperation.PreviewConfiguredItemWrite,
            new(owner.Binding.ConfigPath, owner.Binding.CatalogPath, owner.Binding.MusicRoot),
            ConfiguredItem: new(mapped.Record.NativeKey, title, path, mode)), token).ConfigureAwait(false);
        if (proposal is not { Status: NativeWorkerStatus.Success, ConfiguredItem: { } plan })
            return new Outcome<NativeConfiguredItemWriteReview>.DependencyFailure(proposal.Code ?? "native-configured-item-preview-unavailable",
                proposal.Status is NativeWorkerStatus.Pending or NativeWorkerStatus.Unavailable);
        if (plan.Before.NativeKey != mapped.Record.NativeKey || plan.Before.IdentityDigest != mapped.Record.IdentityDigest ||
            plan.Proposed.NativeKey != plan.Before.NativeKey || plan.Proposed.Title != title || plan.Policy is not { } policy ||
            policy.DefaultPathOverride != path || policy.ImportModeOverride != mode)
            return new Outcome<NativeConfiguredItemWriteReview>.Conflict("native-configured-item-preview-mismatch", null);
        return new Outcome<NativeConfiguredItemWriteReview>.Success(new(review, owner.Binding, item, track["SourceRevision"].AsInt64, plan)
            { ImportDefaultsRevision = current.Revision });
    }

    public async Task<Outcome<NativeConfiguredItemWriteReceipt?>> ReadAttemptAsync(Guid operation, CommitNativeConfiguredItemWrite command,
        CancellationToken token)
    {
        var selected = await ReadSelectionAsync(token).ConfigureAwait(false);
        if (selected is not Outcome<ConfiguredOwner>.Success { Value: var owner })
            return Forward<ConfiguredOwner, NativeConfiguredItemWriteReceipt?>(selected);
        var read = await store.ReadConfiguredItemWriteAsync(scope, owner.Binding, owner.AgreementId, origin, operation, command, token)
            .ConfigureAwait(false);
        if (read is not Outcome<NativeConfiguredItemAdmission?>.Success { Value: var admitted })
            return Forward<NativeConfiguredItemAdmission?, NativeConfiguredItemWriteReceipt?>(read);
        if (admitted is null)
            return new Outcome<NativeConfiguredItemWriteReceipt?>.Success(null);
        var completed = await CompleteAsync(admitted, token).ConfigureAwait(false);
        return completed is Outcome<NativeConfiguredItemWriteReceipt>.Success { Value: var result }
            ? new Outcome<NativeConfiguredItemWriteReceipt?>.Success(result)
            : Forward<NativeConfiguredItemWriteReceipt, NativeConfiguredItemWriteReceipt?>(completed);
    }

    public async Task<Outcome<NativeConfiguredItemWriteReceipt>> CommitAsync(Guid operation, NativeConfiguredItemWriteReview review,
        CancellationToken token)
    {
        var selected = await ReadSelectionAsync(token).ConfigureAwait(false);
        if (selected is not Outcome<ConfiguredOwner>.Success { Value: var owner })
            return Forward<ConfiguredOwner, NativeConfiguredItemWriteReceipt>(selected);
        if (owner.Binding != review.Binding)
            return new Outcome<NativeConfiguredItemWriteReceipt>.Conflict("native-configured-item-owner-changed", null);
        var prepared = await store.AdmitConfiguredItemWriteAsync(scope, origin, owner.AgreementId, operation, review, token).ConfigureAwait(false);
        return prepared is Outcome<NativeConfiguredItemAdmission>.Success { Value: var admitted }
            ? await CompleteAsync(admitted, token).ConfigureAwait(false)
            : Forward<NativeConfiguredItemAdmission, NativeConfiguredItemWriteReceipt>(prepared);
    }

    public async Task<Outcome<LibraryBatchChange.NativeMetadata>> PrepareBatchAsync(Guid operation, NativeConfiguredItemWriteReview review,
        CancellationToken token)
    {
        var selected = await ReadSelectionAsync(token).ConfigureAwait(false);
        if (selected is not Outcome<ConfiguredOwner>.Success { Value: var owner })
            return Forward<ConfiguredOwner, LibraryBatchChange.NativeMetadata>(selected);
        if (owner.Binding != review.Binding)
            return new Outcome<LibraryBatchChange.NativeMetadata>.Conflict("native-configured-item-owner-changed", null);
        var intent = LiteDbDesktopPlaylistStore.ConfiguredIntent(review, new(owner.Binding.LibraryId, origin, operation), owner.AgreementId);
        return new Outcome<LibraryBatchChange.NativeMetadata>.Success(new(intent, owner.IsRegistered ? review.NativeRevision : null));
    }

    private async Task<Outcome<ConfiguredOwner>> ReadSelectionAsync(CancellationToken token)
    {
        var local = await ((INativeLibraryBindingStore)store).ReadNativeLibraryBindingAsync(scope.ProfileId, token).ConfigureAwait(false);
        if (local is not Outcome<NativeLibraryBinding?>.Success { Value: var binding })
            return Forward<NativeLibraryBinding?, ConfiguredOwner>(local);
        if (binding is not null)
            return reader.ActiveNativeLocalCatalogId == binding.LocalCatalogId
                ? new Outcome<ConfiguredOwner>.Success(new(binding, binding.LocalCatalogId, false)) : SelectionChanged();
        var registered = await store.ReadSelectedRegisteredNativeReplicaAsync(scope.LegacyLibraryId, origin, token).ConfigureAwait(false);
        if (registered is not Outcome<SelectedRegisteredNativeReplica?>.Success { Value: var selected })
            return Forward<SelectedRegisteredNativeReplica?, ConfiguredOwner>(registered);
        return selected is not null && reader.UsesNativeSelection(selected.Binding, selected.AgreementId, selected.SnapshotId)
            ? new Outcome<ConfiguredOwner>.Success(new(selected.Binding, selected.AgreementId, true)) : SelectionChanged();
    }

    private async Task<Outcome<NativeConfiguredItemWriteReceipt>> CompleteAsync(NativeConfiguredItemAdmission admitted, CancellationToken token)
    {
        if (admitted.Entry is { AcceptedNativeRevision: not null, Readback: { } retained })
            return new Outcome<NativeConfiguredItemWriteReceipt>.Success(new(admitted.Review, retained));
        var observed = await NativeLocalBatchPublisher.ReadOrApplyAsync(worker, admitted.Entry, token).ConfigureAwait(false);
        if (observed is not Outcome<NativeApplyVerification>.Success { Value: var verification })
            return Forward<NativeApplyVerification, NativeConfiguredItemWriteReceipt>(observed);
        var completed = await ((INativeEditOutbox)store).CompleteNativeEditAsync(admitted.Entry.Key, verification, CancellationToken.None)
            .ConfigureAwait(false);
        if (completed is not Outcome<NativeEditOutboxEntry>.Success { Value: var accepted })
            return Forward<NativeEditOutboxEntry, NativeConfiguredItemWriteReceipt>(completed);
        return accepted.Readback is { } readback ? new Outcome<NativeConfiguredItemWriteReceipt>.Success(new(admitted.Review, readback))
            : new Outcome<NativeConfiguredItemWriteReceipt>.DependencyFailure("native-configured-item-receipt-unavailable", true);
    }

    private static Outcome<ConfiguredOwner> SelectionChanged() => new Outcome<ConfiguredOwner>.Conflict("native-configured-item-owner-changed", null);

    private static Outcome<TOut> Forward<TIn, TOut>(Outcome<TIn> result) =>
        LiteDbDesktopPlaylistStore.DirectCatalogFailure<TIn, TOut>(result);

    private sealed record ConfiguredOwner(NativeLibraryBinding Binding, Guid AgreementId, bool IsRegistered);
}
