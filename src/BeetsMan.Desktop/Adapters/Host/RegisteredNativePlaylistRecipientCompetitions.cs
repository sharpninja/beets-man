using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.Host;

/// <summary>Routes a complete recipient-only playlist review through the selected Registered workspace.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation keeps an exact approved decision replayable after a lost response.</remarks>
internal sealed class RegisteredNativePlaylistRecipientCompetitions(Guid library, Guid origin, LiteDbDesktopPlaylistStore store,
    HttpRegisteredNativeEditsHost host, Func<RegisteredNativePlaylistScope, bool> selected) :
    IQueryHandler<GetRegisteredNativePlaylistRecipientConflict, RegisteredNativePlaylistRecipientConflictReview?>,
    ICommandHandler<ResolveRegisteredNativePlaylistRecipientCompetition, RegisteredNativePlaylistRecipientReceipt>
{
    public void Register(RequestDispatcher.Builder routes) =>
        routes.RegisterQuery<GetRegisteredNativePlaylistRecipientConflict, RegisteredNativePlaylistRecipientConflictReview?>(this)
            .RegisterCommand<ResolveRegisteredNativePlaylistRecipientCompetition, RegisteredNativePlaylistRecipientReceipt>(this);

    public async Task<Outcome<RegisteredNativePlaylistRecipientConflictReview?>> HandleAsync(GetRegisteredNativePlaylistRecipientConflict query,
        RequestContext context, CancellationToken token)
    {
        var authority = await ReadActiveAsync(context, token).ConfigureAwait(false);
        if (authority is not Outcome<RegisteredNativeEditAuthority>.Success { Value: var owner })
            return Failure<RegisteredNativeEditAuthority, RegisteredNativePlaylistRecipientConflictReview?>(authority);
        var incoming = await store.ReadRegisteredPlaylistRecipientConflictAsync(owner, token).ConfigureAwait(false);
        if (incoming is not Outcome<(RegisteredNativePlaylistRecipientSource Original, RegisteredPlaylistIncumbent[] Local)?>.Success { Value: var held })
            return Failure<(RegisteredNativePlaylistRecipientSource, RegisteredPlaylistIncumbent[])?, RegisteredNativePlaylistRecipientConflictReview?>(incoming);
        if (held is not { } awaiting)
            return new Outcome<RegisteredNativePlaylistRecipientConflictReview?>.Success(null);
        var remote = await host.ReadPlaylistRecipientCompetitionAsync(new(owner.Access, awaiting.Original), token).ConfigureAwait(false);
        return remote is Outcome<RegisteredNativePlaylistRecipientReview>.Success { Value: var review } &&
            review.Host.Select(edition => edition.PlaylistId).SequenceEqual(awaiting.Local.Select(edition => edition.PlaylistId))
            ? new Outcome<RegisteredNativePlaylistRecipientConflictReview?>.Success(new(review, awaiting.Local))
            : remote is Outcome<RegisteredNativePlaylistRecipientReview>.Success
                ? new Outcome<RegisteredNativePlaylistRecipientConflictReview?>.Conflict("registered-native-playlist-recipient-review-changed", owner.Position)
                : Failure<RegisteredNativePlaylistRecipientReview, RegisteredNativePlaylistRecipientConflictReview?>(remote);
    }

    public async Task<Outcome<RegisteredNativePlaylistRecipientReceipt>> HandleAsync(ResolveRegisteredNativePlaylistRecipientCompetition command,
        CommandContext context, CancellationToken token)
    {
        var authority = await ReadActiveAsync(context.Request, token).ConfigureAwait(false);
        if (authority is not Outcome<RegisteredNativeEditAuthority>.Success { Value: var owner })
            return Failure<RegisteredNativeEditAuthority, RegisteredNativePlaylistRecipientReceipt>(authority);
        var request = new ResolveRegisteredNativePlaylistRecipientConflict(owner.Access, owner.Recipient, command.Review.Review,
            command.Review.Local, context.OperationId, command.Choice);
        var prepared = await store.PreparePlaylistRecipientDecisionAsync(owner, request, token).ConfigureAwait(false);
        return prepared is Outcome<ResolveRegisteredNativePlaylistRecipientConflict>.Success { Value: var decision }
            ? await SendPreparedAsync(store, host, owner, decision, token).ConfigureAwait(false)
            : Failure<ResolveRegisteredNativePlaylistRecipientConflict, RegisteredNativePlaylistRecipientReceipt>(prepared);
    }

    internal static async Task<Outcome<RegisteredNativePlaylistRecipientReceipt>> SendPreparedAsync(LiteDbDesktopPlaylistStore store,
        HttpRegisteredNativeEditsHost host, RegisteredNativeEditAuthority owner, ResolveRegisteredNativePlaylistRecipientConflict request, CancellationToken token)
    {
        var accepted = await host.ResolvePlaylistRecipientCompetitionAsync(request, token).ConfigureAwait(false);
        if (accepted is Outcome<RegisteredNativePlaylistRecipientReceipt>.Success { Value: var receipt })
            return await store.CompletePlaylistRecipientDecisionAsync(owner, request, receipt, CancellationToken.None).ConfigureAwait(false);
        if (accepted is Outcome<RegisteredNativePlaylistRecipientReceipt>.Conflict or Outcome<RegisteredNativePlaylistRecipientReceipt>.Invalid)
            await store.RejectPlaylistRecipientDecisionAsync(owner, request, CancellationToken.None).ConfigureAwait(false);
        return accepted;
    }

    private async Task<Outcome<RegisteredNativeEditAuthority>> ReadActiveAsync(RequestContext context, CancellationToken token)
    {
        if (context.DirectCatalog is not null || context.OriginInstanceId != origin)
            return new Outcome<RegisteredNativeEditAuthority>.Invalid([new("registered-native-playlist-recipient-scope-mismatch")]);
        var authority = await store.ReadRegisteredNativeEditAuthorityAsync(library, origin, token).ConfigureAwait(false);
        if (authority is not Outcome<RegisteredNativeEditAuthority?>.Success { Value: var owner })
            return Failure<RegisteredNativeEditAuthority?, RegisteredNativeEditAuthority>(authority);
        if (owner is not null)
        {
            var terms = owner.Access.Enrollment;
            if (selected(new(library, terms.AgreementId, owner.Access.SnapshotId, owner.Binding.LocalCatalogId, owner.Recipient,
                    terms.AgreementRevision, terms.ScopeDigest)))
                return new Outcome<RegisteredNativeEditAuthority>.Success(owner);
        }
        return new Outcome<RegisteredNativeEditAuthority>.Conflict("registered-native-playlist-recipient-scope-mismatch", null);
    }

    private static Outcome<TResult> Failure<T, TResult>(Outcome<T> outcome) =>
        LiteDbDesktopPlaylistStore.DirectCatalogFailure<T, TResult>(outcome);
}
