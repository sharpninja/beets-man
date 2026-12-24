using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PeerSync;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.PeerSync;

/// <summary>Coordinates the confirmed recipient's local choice and the original author's owning supersession.</summary>
internal sealed class DirectNativeMetadataKeepLocal(LiteDbDesktopPlaylistStore store, INativeLibraryWorker worker)
    : ICommandHandler<KeepDirectNativeLocalMetadata, DirectNativeLocalResolutionAdmission>
{
    /// <inheritdoc />
    public async Task<Outcome<DirectNativeLocalResolutionAdmission>> HandleAsync(KeepDirectNativeLocalMetadata command,
        CommandContext context, CancellationToken token)
    {
        if (context.OperationId == Guid.Empty || context.Request.OriginInstanceId is not { } local || local == Guid.Empty ||
            context.Request.DirectCatalog is { } selected && selected != command.Target || command.Target.AgreementId == Guid.Empty ||
            command.Target.LocalCatalogId == Guid.Empty || command.Expected is not { Scope: { } scope } exact || !scope.IsValid() ||
            scope.AgreementId != command.Target.AgreementId || scope.RecipientInstanceId != local || exact.LocalCatalogId != command.Target.LocalCatalogId)
            return new Outcome<DirectNativeLocalResolutionAdmission>.Invalid([new("direct-native-conflict-scope-invalid")]);
        var preparation = await store.ReadDirectNativeLocalChoiceAsync(command, local, token).ConfigureAwait(false);
        if (preparation is not Outcome<DirectNativeLocalResolutionWork>.Success { Value: var prepared })
            return LiteDbDesktopPlaylistStore.DirectCatalogFailure<DirectNativeLocalResolutionWork, DirectNativeLocalResolutionAdmission>(preparation);
        var actual = await InspectAsync(prepared.Binding, prepared.Offer.LocalValue, token).ConfigureAwait(false);
        if (actual is not Outcome<NativeEntityRecord?>.Success { Value: { } observed })
            return actual is Outcome<NativeEntityRecord?>.Success ? Changed<DirectNativeLocalResolutionAdmission>() :
                LiteDbDesktopPlaylistStore.DirectCatalogFailure<NativeEntityRecord?, DirectNativeLocalResolutionAdmission>(actual);
        return await store.AdmitDirectNativeLocalChoiceAsync(command, local, observed, token).ConfigureAwait(false);
    }

    internal async Task<Outcome<DirectNativeLocalResolutionWork?>> ReadPendingAsync(DirectNativeEditScope scope, DirectPeerPublicIdentity local,
        DirectPeerPublicIdentity author, CancellationToken token)
    {
        var pending = await store.ReadPendingDirectNativeLocalResolutionAsync(scope, local, author, token).ConfigureAwait(false);
        if (pending is not Outcome<DirectNativeLocalResolutionWork?>.Success { Value: { } work })
            return pending;
        var observed = await InspectAsync(work.Binding, work.Offer.LocalValue, token).ConfigureAwait(false);
        if (observed is not Outcome<NativeEntityRecord?>.Success success)
            return LiteDbDesktopPlaylistStore.DirectCatalogFailure<NativeEntityRecord?, DirectNativeLocalResolutionWork?>(observed);
        return success.Value is { } value && DirectNativeKeepLocalEvidence.ExactValue(value, work.Offer.LocalValue)
            ? pending : Changed<DirectNativeLocalResolutionWork?>();
    }

    internal async Task<Outcome<DirectNativeLocalResolutionResult>> ConfirmAsAuthorAsync(DirectNativeLocalResolutionOffer offer,
        DirectPeerPublicIdentity author, DirectPeerPublicIdentity recipient, CancellationToken token)
    {
        var ready = await store.PrepareDirectAuthorSupersessionAsync(offer, author, recipient, token).ConfigureAwait(false);
        if (ready is not Outcome<DirectNativeAuthorChoice>.Success { Value: var choice })
            return LiteDbDesktopPlaylistStore.DirectCatalogFailure<DirectNativeAuthorChoice, DirectNativeLocalResolutionResult>(ready);
        if (choice.Receipt is { } receipt)
            return new Outcome<DirectNativeLocalResolutionResult>.Success(receipt);
        if (choice.Approval is not { } approval)
            return await HoldAuthorStateAsync(offer, author, recipient, choice, token).ConfigureAwait(false);

        var locations = Locations(choice.Binding);
        var read = await worker.ExecuteAsync(new(NativeWorkerOperation.ReadOutcome, locations, approval), token).ConfigureAwait(false);
        if (read.Status == NativeWorkerStatus.Pending)
        {
            var guarded = await store.PrepareDirectAuthorSupersessionAsync(offer, author, recipient, token).ConfigureAwait(false);
            if (guarded is not Outcome<DirectNativeAuthorChoice>.Success { Value: var current })
                return LiteDbDesktopPlaylistStore.DirectCatalogFailure<DirectNativeAuthorChoice, DirectNativeLocalResolutionResult>(guarded);
            if (current.Receipt is { } replay)
                return new Outcome<DirectNativeLocalResolutionResult>.Success(replay);
            if (current.Approval is null)
                return await HoldAuthorStateAsync(offer, author, recipient, current, token).ConfigureAwait(false);
            if (current.Binding != choice.Binding || !string.Equals(current.Approval.ApprovedIntentDigest, approval.ApprovedIntentDigest, StringComparison.Ordinal))
                return Changed<DirectNativeLocalResolutionResult>();
            read = await worker.ExecuteAsync(new(NativeWorkerOperation.Apply, locations, approval), token).ConfigureAwait(false);
            if (read.Status == NativeWorkerStatus.Success)
                read = await worker.ExecuteAsync(new(NativeWorkerOperation.ReadOutcome, locations, approval), token).ConfigureAwait(false);
        }
        if (read.Status is NativeWorkerStatus.Stale or NativeWorkerStatus.Conflict)
            return await HoldAuthorStateAsync(offer, author, recipient, choice, token).ConfigureAwait(false);
        if (read is not { Status: NativeWorkerStatus.Success, Mutation: { } verified })
            return new Outcome<DirectNativeLocalResolutionResult>.DependencyFailure(read.Code ?? "direct-native-author-readback-unavailable", true);
        return await store.CompleteDirectAuthorSupersessionAsync(offer, author, recipient,
            new(approval.Intent.Key, approval.ApprovedIntentDigest, verified), null, CancellationToken.None).ConfigureAwait(false);
    }

    internal async Task<Outcome<bool>> RecordAuthorResultAsync(DirectNativeLocalResolutionWork work, DirectNativeLocalResolutionResult result,
        DirectPeerPublicIdentity local, DirectPeerPublicIdentity author, CancellationToken token)
    {
        NativeEntityRecord? verified = null;
        if (result.Status == DirectNativeLocalResolutionStatus.Superseded)
        {
            var current = await InspectAsync(work.Binding, work.Offer.LocalValue, token).ConfigureAwait(false);
            if (current is not Outcome<NativeEntityRecord?>.Success success)
                return LiteDbDesktopPlaylistStore.DirectCatalogFailure<NativeEntityRecord?, bool>(current);
            verified = success.Value;
        }
        return await store.CompleteDirectNativeLocalResolutionAsync(work.Offer, result, local, author, verified, token).ConfigureAwait(false);
    }

    private async Task<Outcome<DirectNativeLocalResolutionResult>> HoldAuthorStateAsync(DirectNativeLocalResolutionOffer offer,
        DirectPeerPublicIdentity author, DirectPeerPublicIdentity recipient, DirectNativeAuthorChoice choice, CancellationToken token)
    {
        var current = await InspectAsync(choice.Binding, choice.OriginalValue, token,
            resolveCompetingPlacement: choice.RestoringRemovedItem).ConfigureAwait(false);
        return current is Outcome<NativeEntityRecord?>.Success observed
            ? await store.CompleteDirectAuthorSupersessionAsync(offer, author, recipient, null, observed.Value, token).ConfigureAwait(false)
            : LiteDbDesktopPlaylistStore.DirectCatalogFailure<NativeEntityRecord?, DirectNativeLocalResolutionResult>(current);
    }

    private async Task<Outcome<NativeEntityRecord?>> InspectAsync(NativeLibraryBinding owner, NativeEntityRecord expected, CancellationToken token,
        bool resolveCompetingPlacement = false)
    {
        var inspected = await worker.ExecuteAsync(new(NativeWorkerOperation.Inspect, Locations(owner)), token).ConfigureAwait(false);
        if (inspected is not { Status: NativeWorkerStatus.Success, Inspection: { } catalog } ||
            !string.Equals(catalog.Capabilities.CapabilityDigest, owner.CapabilityDigest, StringComparison.Ordinal) ||
            !string.Equals(Path.TrimEndingDirectorySeparator(catalog.Options.MusicRoot), owner.MusicRoot,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            return new Outcome<NativeEntityRecord?>.DependencyFailure(inspected.Code ?? "direct-native-resolution-inspection-unavailable", true);
        var rows = expected.Kind == NativeEntityKind.Item ? catalog.Items : catalog.Albums;
        var matches = rows.Where(record => resolveCompetingPlacement
            ? record.NativeKey == expected.NativeKey || expected.RelativeAudioPath is not null && string.Equals(record.RelativeAudioPath,
                expected.RelativeAudioPath, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)
            : record.NativeKey == expected.NativeKey && string.Equals(record.IdentityDigest, expected.IdentityDigest, StringComparison.OrdinalIgnoreCase))
            .Take(2).ToArray();
        return matches.Length < 2 ? new Outcome<NativeEntityRecord?>.Success(matches.SingleOrDefault()) : Changed<NativeEntityRecord?>();
    }

    private static NativeLibraryLocations Locations(NativeLibraryBinding owner) => new(owner.ConfigPath, owner.CatalogPath, owner.MusicRoot);

    private static Outcome<T> Changed<T>() => new Outcome<T>.Conflict("direct-native-conflict-native-state-changed", null);
}
