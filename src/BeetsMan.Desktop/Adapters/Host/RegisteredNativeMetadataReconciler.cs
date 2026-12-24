using System.Collections.Immutable;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace BeetsMan.Desktop.Adapters.Host;

/// <summary>Reconciles the selected Registered Host native replica through the existing catalog refresh commands.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation flushes one bounded authored operation and uses exact owning recovery for every inbound position.</remarks>
internal sealed class RegisteredNativeMetadataReconciler(Guid library, Guid recipient, LiteDbDesktopPlaylistStore store,
    HttpRegisteredNativeEditsHost host, INativeLibraryWorker worker, Func<RegisteredNativeEditAuthority, bool>? selected = null,
    ILogger? mediaLog = null) :
        IRegisteredNativeCatalogReconciler, IRegisteredNativeMetadataConflictReader, IRegisteredNativeFavoriteConflictOwner,
        IRegisteredNativeRatingConflictOwner, IRegisteredNativeMetadataSettlementOwner
{
    private readonly RegisteredNativeEditMediaReconciler media = new(store, host, selected, mediaLog ?? NullLogger.Instance);

    private RegisteredNativeMetadataSettlements Settlements => new(library, recipient, store, host, worker, selected ?? (_ => true));

    /// <inheritdoc />
    public Task<Outcome<RegisteredNativeMetadataSettlementReview>> ReviewMetadataSettlementAsync(ReviewRegisteredNativeMetadataSettlement request,
        CancellationToken token) => Settlements.ReviewMetadataSettlementAsync(request, token);

    /// <inheritdoc />
    public Task<Outcome<RegisteredNativeMetadataSettlementResult>> SettleMetadataAsync(SettleRegisteredNativeMetadataConflict request, Guid operation,
        CancellationToken token) => Settlements.SettleMetadataAsync(request, operation, token);

    /// <inheritdoc />
    public async Task<Outcome<RegisteredNativeRatingConflictReview?>> ReadRatingConflictAsync(CancellationToken token)
    {
        var loaded = await store.ReadRegisteredNativeEditAuthorityAsync(library, recipient, token).ConfigureAwait(false);
        if (loaded is not Outcome<RegisteredNativeEditAuthority?>.Success { Value: var authority })
            return Failure<RegisteredNativeEditAuthority?, RegisteredNativeRatingConflictReview?>(loaded);
        if (authority is null)
            return new Outcome<RegisteredNativeRatingConflictReview?>.DependencyFailure("registered-native-rating-conflict-unavailable", true);
        var saved = await store.ReadRegisteredRatingReviewAsync(authority, token).ConfigureAwait(false);
        if (saved is not Outcome<RegisteredNativeRatingConflictReview?>.Success { Value: { IsAwaitingHost: false } local })
            return saved;
        var observed = await host.ReadRatingConflictAsync(new(authority.Access, local.Original), token).ConfigureAwait(false);
        if (observed is Outcome<RegisteredNativeRatingCompetition>.Cancelled)
            return new Outcome<RegisteredNativeRatingConflictReview?>.Cancelled();
        if (observed is not Outcome<RegisteredNativeRatingCompetition>.Success { Value: var review })
            return saved;
        var persisted = await store.RetainRegisteredRatingReviewAsync(authority, review, token).ConfigureAwait(false);
        return persisted is Outcome<RegisteredNativeRatingConflictReview>.Success { Value: var current }
            ? new Outcome<RegisteredNativeRatingConflictReview?>.Success(current) : Failure<RegisteredNativeRatingConflictReview, RegisteredNativeRatingConflictReview?>(persisted);
    }

    /// <inheritdoc />
    public async Task<Outcome<RegisteredNativeRatingSettlement>> ResolveRatingAsync(ResolveRegisteredNativeRatingConflict command,
        Guid operation, CancellationToken token)
    {
        var loaded = await store.ReadRegisteredNativeEditAuthorityAsync(library, recipient, token).ConfigureAwait(false);
        if (loaded is not Outcome<RegisteredNativeEditAuthority?>.Success { Value: var authority })
            return Failure<RegisteredNativeEditAuthority?, RegisteredNativeRatingSettlement>(loaded);
        if (authority is null)
            return new Outcome<RegisteredNativeRatingSettlement>.DependencyFailure("registered-native-rating-conflict-unavailable", true);
        var prepared = await store.PrepareRegisteredRatingResolutionAsync(authority, command, operation, token).ConfigureAwait(false);
        return prepared is Outcome<PreparedRegisteredRatingResolution>.Success { Value: var pending }
            ? await SubmitRatingResolutionAsync(authority, pending, token).ConfigureAwait(false)
            : Failure<PreparedRegisteredRatingResolution, RegisteredNativeRatingSettlement>(prepared);
    }

    private async Task<Outcome<RegisteredNativeRatingSettlement>> SubmitRatingResolutionAsync(RegisteredNativeEditAuthority authority,
        PreparedRegisteredRatingResolution pending, CancellationToken token)
    {
        if (pending.Receipt is { } prior)
            return new Outcome<RegisteredNativeRatingSettlement>.Success(prior);
        var completed = await host.ResolveRatingConflictAsync(pending.Request, token).ConfigureAwait(false);
        if (completed is Outcome<RegisteredNativeRatingSettlement>.Success { Value: var receipt })
            return await store.CompleteRegisteredRatingResolutionAsync(authority, pending.Request, receipt, CancellationToken.None).ConfigureAwait(false);
        if (completed is Outcome<RegisteredNativeRatingSettlement>.Conflict or Outcome<RegisteredNativeRatingSettlement>.Invalid)
            await store.RejectRegisteredRatingResolutionAsync(authority, pending.Request, CancellationToken.None).ConfigureAwait(false);
        return completed;
    }

    /// <inheritdoc />
    public async Task<Outcome<RegisteredNativeFavoriteConflict?>> ReadFavoriteConflictAsync(CancellationToken token)
    {
        var loaded = await store.ReadRegisteredNativeEditAuthorityAsync(library, recipient, token).ConfigureAwait(false);
        return loaded switch
        {
            Outcome<RegisteredNativeEditAuthority?>.Success { Value: { } authority } =>
                await store.ReadRegisteredFavoriteConflictAsync(authority, token).ConfigureAwait(false),
            Outcome<RegisteredNativeEditAuthority?>.Success => new Outcome<RegisteredNativeFavoriteConflict?>.DependencyFailure(
                "registered-native-favorite-review-unavailable", true),
            _ => Failure<RegisteredNativeEditAuthority?, RegisteredNativeFavoriteConflict?>(loaded)
        };
    }

    /// <inheritdoc />
    public async Task<Outcome<RegisteredNativeFavoriteResolutionReceipt>> ResolveFavoriteAsync(ResolveRegisteredNativeFavoriteConflict request,
        Guid operation, CancellationToken token)
    {
        var loaded = await store.ReadRegisteredNativeEditAuthorityAsync(library, recipient, token).ConfigureAwait(false);
        if (loaded is not Outcome<RegisteredNativeEditAuthority?>.Success { Value: var authority })
            return Failure<RegisteredNativeEditAuthority?, RegisteredNativeFavoriteResolutionReceipt>(loaded);
        if (authority is null)
            return new Outcome<RegisteredNativeFavoriteResolutionReceipt>.DependencyFailure("registered-native-favorite-review-unavailable", true);
        var prepared = await store.PrepareRegisteredFavoriteResolutionAsync(authority, request, operation, token).ConfigureAwait(false);
        return prepared is Outcome<PreparedRegisteredFavoriteResolution>.Success { Value: var approved }
            ? await SubmitFavoriteResolutionAsync(authority, approved, token).ConfigureAwait(false)
            : Failure<PreparedRegisteredFavoriteResolution, RegisteredNativeFavoriteResolutionReceipt>(prepared);
    }

    /// <inheritdoc />
    public async Task<Outcome<RegisteredNativeMetadataConflicts>> ReadConflictsAsync(CancellationToken token)
    {
        var loaded = await store.ReadRegisteredNativeEditAuthorityAsync(library, recipient, token).ConfigureAwait(false);
        if (loaded is not Outcome<RegisteredNativeEditAuthority?>.Success { Value: var authority })
            return Failure<RegisteredNativeEditAuthority?, RegisteredNativeMetadataConflicts>(loaded);
        if (authority is null)
            return new Outcome<RegisteredNativeMetadataConflicts>.DependencyFailure("registered-native-edit-review-unavailable", true);
        var local = await store.ReadRegisteredNativeEditConflictsAsync(authority, token).ConfigureAwait(false);
        if (local is not Outcome<ImmutableArray<RegisteredNativeEditConflict>>.Success { Value: var conflicts })
            return Failure<ImmutableArray<RegisteredNativeEditConflict>, RegisteredNativeMetadataConflicts>(local);
        var review = new RegisteredNativeMetadataConflicts(library, recipient, authority.Binding.LocalCatalogId, authority.Access.SnapshotId,
            conflicts, Host: null, HostReadFailure: null);
        var outbound = await store.ReadRegisteredNativeEditOutboundAsync(authority, token).ConfigureAwait(false);
        if (outbound is not Outcome<RegisteredNativeAuthorEdit?>.Success { Value: var exact })
            return Failure<RegisteredNativeAuthorEdit?, RegisteredNativeMetadataConflicts>(outbound);
        if (exact is null)
            return new Outcome<RegisteredNativeMetadataConflicts>.Success(review);
        var read = await host.ReadConflictAsync(new(authority.Access, exact.Approval.Intent.Key.OperationId,
            exact.Position, exact.Approval.ApprovedIntentDigest), token).ConfigureAwait(false);
        return read switch
        {
            Outcome<RegisteredNativeEditConflictReadback>.Success completed => new Outcome<RegisteredNativeMetadataConflicts>.Success(
                review with { Host = completed.Value.Conflict }),
            Outcome<RegisteredNativeEditConflictReadback>.Cancelled => new Outcome<RegisteredNativeMetadataConflicts>.Cancelled(),
            Outcome<RegisteredNativeEditConflictReadback>.DependencyFailure failed => new Outcome<RegisteredNativeMetadataConflicts>.Success(
                review with { HostReadFailure = failed.Code }),
            Outcome<RegisteredNativeEditConflictReadback>.Conflict conflict => new Outcome<RegisteredNativeMetadataConflicts>.Success(
                review with { HostReadFailure = conflict.Code }),
            _ => new Outcome<RegisteredNativeMetadataConflicts>.Success(review with { HostReadFailure = "registered-native-edit-conflict-access-denied" })
        };
    }

    /// <inheritdoc />
    public async Task<Outcome<bool>> HasBaselineAsync(CancellationToken token)
    {
        var scope = await store.ReadRegisteredNativeEditAuthorityAsync(library, recipient, token).ConfigureAwait(false);
        return scope is Outcome<RegisteredNativeEditAuthority?>.Success { Value: var current } ? new Outcome<bool>.Success(current is not null) :
            Failure<RegisteredNativeEditAuthority?, bool>(scope);
    }

    /// <inheritdoc />
    public async Task<Outcome<RegisteredNativeCatalogRefresh?>> RefreshAsync(ReplicationState current, CancellationToken token)
    {
        if (current.LibraryId != library || current.InstanceId != recipient)
            return new Outcome<RegisteredNativeCatalogRefresh?>.Invalid([new("registered-native-edit-authority-mismatch")]);
        var scope = await store.ReadRegisteredNativeEditAuthorityAsync(library, recipient, token).ConfigureAwait(false);
        if (scope is not Outcome<RegisteredNativeEditAuthority?>.Success { Value: var authority })
            return Failure<RegisteredNativeEditAuthority?, RegisteredNativeCatalogRefresh?>(scope);
        if (authority is null)
            return new Outcome<RegisteredNativeCatalogRefresh?>.Success(null);
        if (authority.Position != current.Cursor)
            return new Outcome<RegisteredNativeCatalogRefresh?>.Conflict("registered-native-edit-feed-position-changed", authority.Position);

        var inbound = await store.ReadPreparedRegisteredNativeInboundPageAsync(authority, token).ConfigureAwait(false);
        if (inbound is not Outcome<RegisteredNativeEditPage?>.Success { Value: var prepared })
            return Failure<RegisteredNativeEditPage?, RegisteredNativeCatalogRefresh?>(inbound);
        if (prepared is not null)
        {
            if (selected is not null && !selected(authority))
                return new Outcome<RegisteredNativeCatalogRefresh?>.Conflict("registered-native-edit-authority-mismatch", authority.Position);
            var recovered = await ApplyLocalAsync(authority, prepared, token).ConfigureAwait(false);
            if (recovered is not Outcome<ReplicationState>.Success { Value: var advanced })
                return Failure<ReplicationState, RegisteredNativeCatalogRefresh?>(recovered);
            if (advanced.Cursor != prepared.ThroughPosition)
                return new Outcome<RegisteredNativeCatalogRefresh?>.Conflict("registered-native-edit-feed-position-changed", advanced.Cursor);
            current = advanced;
            authority = authority with { Position = advanced.Cursor };
        }

        var resumedMetadata = await Settlements.ResumeAsync(authority, token).ConfigureAwait(false);
        if (resumedMetadata is not Outcome<bool>.Success { Value: var recoveredMetadata })
            return Failure<bool, RegisteredNativeCatalogRefresh?>(resumedMetadata);
        if (recoveredMetadata)
        {
            var reloaded = await store.ReadReplicaAsync(library, recipient, token).ConfigureAwait(false);
            if (reloaded is not Outcome<ReplicationState>.Success { Value: var latest })
                return Failure<ReplicationState, RegisteredNativeCatalogRefresh?>(reloaded);
            current = latest;
            authority = authority with { Position = latest.Cursor };
        }

        var pendingResolution = await store.ReadPreparedRegisteredFavoriteResolutionAsync(authority, token).ConfigureAwait(false);
        if (pendingResolution is not Outcome<PreparedRegisteredFavoriteResolution?>.Success { Value: var pending })
            return Failure<PreparedRegisteredFavoriteResolution?, RegisteredNativeCatalogRefresh?>(pendingResolution);
        if (pending is not null)
        {
            var completed = await SubmitFavoriteResolutionAsync(authority, pending, token).ConfigureAwait(false);
            if (completed is not Outcome<RegisteredNativeFavoriteResolutionReceipt>.Success)
                return Failure<RegisteredNativeFavoriteResolutionReceipt, RegisteredNativeCatalogRefresh?>(completed);
        }

        var pendingRating = await store.ReadPreparedRegisteredRatingResolutionAsync(authority, token).ConfigureAwait(false);
        if (pendingRating is not Outcome<PreparedRegisteredRatingResolution?>.Success { Value: var ratingDecision })
            return Failure<PreparedRegisteredRatingResolution?, RegisteredNativeCatalogRefresh?>(pendingRating);
        if (ratingDecision is not null && await SubmitRatingResolutionAsync(authority, ratingDecision, token).ConfigureAwait(false) is
            not Outcome<RegisteredNativeRatingSettlement>.Success)
            return new Outcome<RegisteredNativeCatalogRefresh?>.Conflict("registered-native-rating-resolution-pending", current.Cursor);

        var recipientPlaylist = await store.ReadPreparedPlaylistRecipientDecisionAsync(authority, token).ConfigureAwait(false);
        if (recipientPlaylist is not Outcome<ResolveRegisteredNativePlaylistRecipientConflict?>.Success { Value: var playlistDecision })
            return Failure<ResolveRegisteredNativePlaylistRecipientConflict?, RegisteredNativeCatalogRefresh?>(recipientPlaylist);
        if (playlistDecision is not null)
        {
            var resumed = await RegisteredNativePlaylistRecipientCompetitions.SendPreparedAsync(store, host, authority, playlistDecision, token)
                .ConfigureAwait(false);
            if (resumed is not Outcome<RegisteredNativePlaylistRecipientReceipt>.Success)
                return Failure<RegisteredNativePlaylistRecipientReceipt, RegisteredNativeCatalogRefresh?>(resumed);
        }

        var pushed = await SubmitNextAsync(authority, token).ConfigureAwait(false);
        if (pushed is not (Outcome<bool>.Success or Outcome<bool>.Conflict))
            return Failure<bool, RegisteredNativeCatalogRefresh?>(pushed);
        var rating = await SubmitNextRatingAsync(authority, token).ConfigureAwait(false);
        if (rating is not (Outcome<bool>.Success or Outcome<bool>.Conflict))
            return Failure<bool, RegisteredNativeCatalogRefresh?>(rating);
        var listener = await SubmitNextListenerAsync(authority, token).ConfigureAwait(false);
        if (listener is not (Outcome<bool>.Success or Outcome<bool>.Conflict))
            return Failure<bool, RegisteredNativeCatalogRefresh?>(listener);
        var playlist = await SubmitNextPlaylistAsync(authority, token).ConfigureAwait(false);
        if (playlist is not (Outcome<bool>.Success or Outcome<bool>.Conflict))
            return Failure<bool, RegisteredNativeCatalogRefresh?>(playlist);

        long? through = null;
        while (true)
        {
            var fetched = await host.ReadAsync(new(authority.Access, current.Cursor), token).ConfigureAwait(false);
            if (fetched is not Outcome<RegisteredNativeEditPage>.Success { Value: var page })
                return Failure<RegisteredNativeEditPage, RegisteredNativeCatalogRefresh?>(fetched);
            through ??= page.HeadPosition;
            if (page.HeadPosition < through.Value)
                return new Outcome<RegisteredNativeCatalogRefresh?>.Conflict("registered-native-edit-feed-head-changed", current.Cursor);
            var lineage = await Settlements.ApplyReviewedLineageAsync(authority, page, token).ConfigureAwait(false);
            var applied = lineage ?? (page.MetadataSettlement is not null ? await Settlements.ApplySuccessorAsync(authority, page, token).ConfigureAwait(false) :
                page.Native is { } publication && publication.Receipt.OriginInstanceId != recipient
                    ? await ApplyLocalAsync(authority, page, token).ConfigureAwait(false)
                    : await store.AdvanceRegisteredNativePositionAsync(authority, page, token).ConfigureAwait(false));
            if (applied is not Outcome<ReplicationState>.Success { Value: var next })
                return Failure<ReplicationState, RegisteredNativeCatalogRefresh?>(applied);
            if (next.Cursor != page.ThroughPosition)
                return new Outcome<RegisteredNativeCatalogRefresh?>.Conflict("registered-native-edit-feed-position-changed", next.Cursor);
            if (next.Cursor >= through)
            {
                media.Continue(authority with { Position = next.Cursor }, token);
                return pushed is Outcome<bool>.Conflict ? Failure<bool, RegisteredNativeCatalogRefresh?>(pushed) :
                    rating is Outcome<bool>.Conflict ? Failure<bool, RegisteredNativeCatalogRefresh?>(rating) :
                    listener is Outcome<bool>.Conflict ? Failure<bool, RegisteredNativeCatalogRefresh?>(listener) :
                    playlist is Outcome<bool>.Conflict ? Failure<bool, RegisteredNativeCatalogRefresh?>(playlist) :
                        new Outcome<RegisteredNativeCatalogRefresh?>.Success(new(next, page.HeadPosition));
            }
            current = next;
            authority = authority with { Position = next.Cursor };
        }
    }

    /// <summary>Finishes the same approved decision from either the command or normal reconnect recovery.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation accepts only the authenticated original Host receipt.</remarks>
    private async Task<Outcome<RegisteredNativeFavoriteResolutionReceipt>> SubmitFavoriteResolutionAsync(RegisteredNativeEditAuthority authority,
        PreparedRegisteredFavoriteResolution prepared, CancellationToken token)
    {
        if (prepared.Receipt is { } prior)
            return new Outcome<RegisteredNativeFavoriteResolutionReceipt>.Success(prior);
        var sent = await host.ResolveFavoriteAsync(prepared.Request, token).ConfigureAwait(false);
        return sent is Outcome<RegisteredNativeFavoriteResolutionReceipt>.Success { Value: var receipt }
            ? await store.CompleteRegisteredFavoriteResolutionAsync(authority, prepared.Request, receipt, CancellationToken.None).ConfigureAwait(false) : sent;
    }

    /// <summary>Replays one contiguous accepted local outbox operation and binds the exact Host acknowledgment.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation preserves local approval and completed work during connection loss.</remarks>
    private async Task<Outcome<bool>> SubmitNextAsync(RegisteredNativeEditAuthority authority, CancellationToken token)
    {
        var queued = await store.ReadRegisteredNativeEditOutboundAsync(authority, token).ConfigureAwait(false);
        if (queued is not Outcome<RegisteredNativeAuthorEdit?>.Success { Value: var edit })
            return Failure<RegisteredNativeAuthorEdit?, bool>(queued);
        if (edit is null)
            return new Outcome<bool>.Success(true);
        var accepted = await host.SubmitAsync(new(authority.Access, edit), token).ConfigureAwait(false);
        return accepted is Outcome<RegisteredNativeEditReceipt>.Success { Value: var receipt }
            ? await store.AcknowledgeRegisteredNativeEditAsync(authority, edit, receipt, CancellationToken.None).ConfigureAwait(false)
            : Failure<RegisteredNativeEditReceipt, bool>(accepted);
    }

    /// <summary>Replays one completed rating sidecar from the current approved local outbox.</summary>
    /// <remarks>2026-12-05: FR-LIBRARY-003#ac-rating-batch queues only accepted local ratings and preserves the exact original Registered receipt.</remarks>
    private async Task<Outcome<bool>> SubmitNextRatingAsync(RegisteredNativeEditAuthority authority, CancellationToken token)
    {
        var queued = await store.ReadRegisteredNativeRatingOutboundAsync(authority, token).ConfigureAwait(false);
        if (queued is not Outcome<NativeRatingDelivery?>.Success { Value: var rating })
            return Failure<NativeRatingDelivery?, bool>(queued);
        if (rating is null)
            return new Outcome<bool>.Success(true);
        var accepted = await host.SubmitRatingAsync(new(authority.Access, rating), token).ConfigureAwait(false);
        if (accepted is Outcome<RegisteredNativeRatingReceipt>.Success { Value: var receipt })
            return await store.AcknowledgeRegisteredNativeRatingAsync(authority, rating, receipt, CancellationToken.None).ConfigureAwait(false);
        if (accepted is Outcome<RegisteredNativeRatingReceipt>.Conflict)
        {
            var retained = await store.ReadRegisteredRatingReviewAsync(authority, token).ConfigureAwait(false);
            if (retained is not Outcome<RegisteredNativeRatingConflictReview?>.Success { Value.Original.Author: var current } || current != rating)
            {
                var original = new RegisteredNativeRatingConflictReference(rating.StableTrackId, rating, null);
                var observed = await host.ReadRatingConflictAsync(new(authority.Access, original), token).ConfigureAwait(false);
                if (observed is Outcome<RegisteredNativeRatingCompetition>.Success { Value: var competition })
                    await store.RetainRegisteredRatingReviewAsync(authority, competition, CancellationToken.None).ConfigureAwait(false);
            }
        }
        return Failure<RegisteredNativeRatingReceipt, bool>(accepted);
    }

    /// <summary>Publishes one previously committed listener effect from the exact selected snapshot.</summary>
    private async Task<Outcome<bool>> SubmitNextListenerAsync(RegisteredNativeEditAuthority authority, CancellationToken token)
    {
        var queued = await store.ReadRegisteredNativeListenerOutboundAsync(authority, token).ConfigureAwait(false);
        if (queued is not Outcome<RegisteredNativeListenerDelivery?>.Success { Value: var listener })
            return Failure<RegisteredNativeListenerDelivery?, bool>(queued);
        if (listener is null)
            return new Outcome<bool>.Success(true);
        var accepted = await host.SubmitListenerAsync(new(authority.Access, listener), token).ConfigureAwait(false);
        return accepted is Outcome<RegisteredNativeListenerReceipt>.Success { Value: var receipt }
            ? await store.AcknowledgeRegisteredNativeListenerAsync(authority, listener, receipt, CancellationToken.None).ConfigureAwait(false)
            : Failure<RegisteredNativeListenerReceipt, bool>(accepted);
    }

    /// <summary>Publishes one complete committed playlist group and records the original receipt before accepting an echo.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation retries the exact group and reads inbound after a competing Host edition.</remarks>
    private async Task<Outcome<bool>> SubmitNextPlaylistAsync(RegisteredNativeEditAuthority authority, CancellationToken token)
    {
        var decision = await store.ReadPreparedRegisteredPlaylistDecisionAsync(authority, token).ConfigureAwait(false);
        if (decision is not Outcome<ResolveRegisteredNativePlaylistCompetition?>.Success { Value: var prepared })
            return Failure<ResolveRegisteredNativePlaylistCompetition?, bool>(decision);
        if (prepared is not null)
        {
            var resumed = await RegisteredNativePlaylistCompetitions.SendPreparedAsync(store, host, authority, prepared, token).ConfigureAwait(false);
            return resumed is Outcome<RegisteredNativePlaylistSettlement>.Success ? new Outcome<bool>.Success(true) :
                Failure<RegisteredNativePlaylistSettlement, bool>(resumed);
        }
        var queued = await store.ReadRegisteredNativePlaylistOutboundAsync(authority, token).ConfigureAwait(false);
        if (queued is not Outcome<RegisteredNativePlaylistDelivery?>.Success { Value: var delivery })
            return Failure<RegisteredNativePlaylistDelivery?, bool>(queued);
        if (delivery is null)
            return new Outcome<bool>.Success(true);
        var accepted = await host.SubmitPlaylistAsync(new(authority.Access, delivery), token).ConfigureAwait(false);
        return accepted is Outcome<RegisteredNativePlaylistReceipt>.Success { Value: var receipt }
            ? await store.AcknowledgeRegisteredNativePlaylistAsync(authority, delivery, receipt, CancellationToken.None).ConfigureAwait(false)
            : Failure<RegisteredNativePlaylistReceipt, bool>(accepted);
    }

    /// <summary>Reopens the stable owning result and prepares, applies or holds one foreign Host publication on the real local catalog.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation distinguishes its own authored effects and recovers only the exact local marker.</remarks>
    private async Task<Outcome<ReplicationState>> ApplyLocalAsync(RegisteredNativeEditAuthority authority, RegisteredNativeEditPage page,
        CancellationToken token)
    {
        var checkedScope = await store.ReadRegisteredNativeInboundAsync(authority, page, token).ConfigureAwait(false);
        if (checkedScope is not Outcome<RegisteredNativeEditAdmission>.Success { Value: var admission })
            return Failure<RegisteredNativeEditAdmission, ReplicationState>(checkedScope);
        if (admission.Journal is { State: NativeApplyState.Applied, Verification: { } prior })
            return await store.CommitRegisteredNativeInboundAsync(authority, page, prior, token).ConfigureAwait(false);
        if (admission.Journal is { State: NativeApplyState.Conflict })
            return Held(authority.Position);

        var binding = admission.Authority.Binding;
        var locations = new NativeLibraryLocations(binding.ConfigPath, binding.CatalogPath, binding.MusicRoot);
        var approval = admission.Journal?.Approval;
        if (approval is null)
        {
            var pinned = await PrepareLocalAsync(authority, page, admission, locations, token).ConfigureAwait(false);
            if (pinned is not Outcome<NativeApplyRecord>.Success { Value: { State: NativeApplyState.Prepared } journal })
                return pinned is Outcome<NativeApplyRecord>.Success ? Held(authority.Position) : Failure<NativeApplyRecord, ReplicationState>(pinned);
            approval = journal.Approval;
        }

        var observed = await worker.ExecuteAsync(new(NativeWorkerOperation.ReadOutcome, locations, approval), token).ConfigureAwait(false);
        if (observed.Status == NativeWorkerStatus.Pending)
        {
            var check = await store.ReadRegisteredNativeInboundAsync(authority, page, token).ConfigureAwait(false);
            if (check is not Outcome<RegisteredNativeEditAdmission>.Success { Value: var current })
                return Failure<RegisteredNativeEditAdmission, ReplicationState>(check);
            if (current.Journal is not { State: NativeApplyState.Prepared } owned || owned.Approval.ApprovedIntentDigest != approval.ApprovedIntentDigest)
                return Held(authority.Position);
            if (!MatchesCurrentNativeMapping(approval.Intent, current))
                return await HoldLocalAsync(authority, page, approval, current, locations, token).ConfigureAwait(false);
            admission = current;
            observed = await worker.ExecuteAsync(new(NativeWorkerOperation.Apply, locations, approval), token).ConfigureAwait(false);
        }
        if (observed.Status is NativeWorkerStatus.Stale or NativeWorkerStatus.Conflict)
            return await HoldLocalAsync(authority, page, approval, admission, locations, token).ConfigureAwait(false);
        if (observed is not { Status: NativeWorkerStatus.Success, Mutation: { } readback })
            return new Outcome<ReplicationState>.DependencyFailure(
                observed.Code == RegisteredNativePathTransfer.MediaUnavailable ? RegisteredNativePathTransfer.MediaUnavailable :
                "registered-native-edit-owner-readback-unavailable", true);

        var verified = new NativeApplyVerification(approval.Intent.Key, approval.ApprovedIntentDigest, readback);
        var result = await store.CommitRegisteredNativeInboundAsync(authority, page, verified, CancellationToken.None).ConfigureAwait(false);
        return result is Outcome<ReplicationState>.Conflict { Code: "native-apply-owner-revision-changed" or "native-apply-owner-key-conflict" }
            ? await HoldLocalAsync(authority, page, approval, admission, locations, CancellationToken.None).ConfigureAwait(false) : result;
    }

    /// <summary>Prepares the recipient-specific scope with the full unchanged editable predicates.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract independently resolves the actual recipient Album and Item identities.</remarks>
    private async Task<Outcome<NativeApplyRecord>> PrepareLocalAsync(RegisteredNativeEditAuthority authority, RegisteredNativeEditPage page,
        RegisteredNativeEditAdmission admission, NativeLibraryLocations locations, CancellationToken token)
    {
        var inspected = await worker.ExecuteAsync(new(NativeWorkerOperation.Inspect, locations), token).ConfigureAwait(false);
        if (inspected is not { Status: NativeWorkerStatus.Success, Inspection: { } catalog })
            return new Outcome<NativeApplyRecord>.DependencyFailure("registered-native-edit-owner-inspection-unavailable", true);
        if (!MatchesPhysicalAlbum(catalog, admission.BeforeAlbum) || !MatchesPhysicalAlbum(catalog, admission.AcceptedAlbum))
            return new Outcome<NativeApplyRecord>.Conflict("registered-native-edit-owner-album-changed", authority.Position);
        var published = page.Native!;
        var original = published.HostApproval.Intent;
        var target = admission.Target;
        var local = target is null ? null : FindRegisteredLocalNativeRecord(catalog, original.TargetKind, target.NativeKey);
        var before = original.Before is { } old ? NativeMetadataReplicaValues.Translate(old, target?.NativeKey, target?.NativeIdentityDigest,
            admission.BeforeAlbum?.NativeKey, local) : null;
        var accepted = published.HostReadback.Record is { } verified ? NativeMetadataReplicaValues.Translate(verified,
            target?.NativeKey, target?.NativeIdentityDigest, admission.AcceptedAlbum?.NativeKey, local) : null;
        var key = original.Key with { AgreementId = authority.Access.Enrollment.AgreementId };
        var intent = new NativeApplyIntent(original.Version, key, authority.Binding.LocalCatalogId, original.TargetKind, original.StableEntityId,
            before, accepted, FileEffect: null, ExpectedNativeRevision: target?.LastObservedRevision,
            RegisteredSourceApprovalDigest: RegisteredNativePathTransfer.DigestForReceiver(published.Author.Approval));
        return await store.PrepareRegisteredNativeInboundAsync(authority, page, new(intent, NativeApprovalDigest.Compute(intent)), token).ConfigureAwait(false);
    }

    /// <summary>Records independent competing native state for explicit conflict review.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation retains the original intent and readback without publishing a competing echo.</remarks>
    private async Task<Outcome<ReplicationState>> HoldLocalAsync(RegisteredNativeEditAuthority authority, RegisteredNativeEditPage page,
        NativeApprovedOperation approval, RegisteredNativeEditAdmission admission, NativeLibraryLocations locations, CancellationToken token)
    {
        var inspected = await worker.ExecuteAsync(new(NativeWorkerOperation.Inspect, locations), token).ConfigureAwait(false);
        if (inspected is not { Status: NativeWorkerStatus.Success, Inspection: { } catalog })
            return new Outcome<ReplicationState>.DependencyFailure("registered-native-edit-conflict-readback-unavailable", true);
        var intent = approval.Intent;
        var observed = intent.Before is { } old ? FindRegisteredLocalNativeRecord(catalog, intent.TargetKind, old.NativeKey) :
            FindRegisteredLocalCompetingRecord(catalog, intent.Accepted!);
        if (observed is null && intent.Before is null)
            return new Outcome<ReplicationState>.Conflict("registered-native-edit-conflict-readback-unavailable", authority.Position);
        var readback = new NativeMutationReadback(observed?.NativeKey ?? intent.Before!.NativeKey, intent.TargetKind, observed, observed is null);
        var held = await store.HoldRegisteredNativeInboundAsync(authority, page, new NativeApplyConflict(intent.Key, Guid.NewGuid(),
            approval.ApprovedIntentDigest, null, readback, null, intent.ExpectedNativeRevision, admission.Target?.LastObservedRevision), token).ConfigureAwait(false);
        return held is Outcome<NativeApplyRecord>.Success ? Held(authority.Position) : Failure<NativeApplyRecord, ReplicationState>(held);
    }

    private static bool MatchesCurrentNativeMapping(NativeApplyIntent intent, RegisteredNativeEditAdmission admission) =>
        intent.Before?.NativeKey == admission.Target?.NativeKey && intent.ExpectedNativeRevision == admission.Target?.LastObservedRevision &&
        string.Equals(intent.Before?.IdentityDigest, admission.Target?.NativeIdentityDigest, StringComparison.OrdinalIgnoreCase) &&
        intent.Before?.AlbumNativeKey == admission.BeforeAlbum?.NativeKey && intent.Accepted?.AlbumNativeKey == admission.AcceptedAlbum?.NativeKey;

    private static bool MatchesPhysicalAlbum(NativeCatalogInspection catalog, NativeEntityKey? mapping) => mapping is null ||
        string.Equals(FindRegisteredLocalNativeRecord(catalog, NativeEntityKind.Album, mapping.NativeKey)?.IdentityDigest, mapping.NativeIdentityDigest, StringComparison.OrdinalIgnoreCase);

    private static NativeEntityRecord? FindRegisteredLocalNativeRecord(NativeCatalogInspection catalog, NativeEntityKind kind, long key) =>
        (kind == NativeEntityKind.Album ? catalog.Albums : catalog.Items).SingleOrDefault(record => record.NativeKey == key);

    private static NativeEntityRecord? FindRegisteredLocalCompetingRecord(NativeCatalogInspection catalog, NativeEntityRecord desired)
    {
        var records = desired.Kind == NativeEntityKind.Album ? catalog.Albums : catalog.Items;
        var matches = records.Where(record => desired.Kind == NativeEntityKind.Album
            ? record.Album == desired.Album && record.AlbumArtist == desired.AlbumArtist
            : desired.RelativeAudioPath is not null && string.Equals(record.RelativeAudioPath, desired.RelativeAudioPath,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private static Outcome<ReplicationState> Held(long position) => new Outcome<ReplicationState>.Conflict("registered-native-edit-conflict-held", position);

    private static Outcome<TTo> Failure<TFrom, TTo>(Outcome<TFrom> failure) => failure switch
    {
        Outcome<TFrom>.Invalid invalid => new Outcome<TTo>.Invalid(invalid.Issues),
        Outcome<TFrom>.Conflict conflict => new Outcome<TTo>.Conflict(conflict.Code, conflict.ActualRevision),
        Outcome<TFrom>.DependencyFailure dependency => new Outcome<TTo>.DependencyFailure(dependency.Code, dependency.Retryable),
        Outcome<TFrom>.Cancelled => new Outcome<TTo>.Cancelled(),
        _ => throw new InvalidOperationException("A failed registered native replica outcome was expected.")
    };
}
