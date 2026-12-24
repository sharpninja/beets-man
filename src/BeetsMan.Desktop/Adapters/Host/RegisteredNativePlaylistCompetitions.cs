using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.Host;

/// <summary>Reviews and settles scoped Registered playlist competition through the same authenticated catalog connection.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation advances no cursor until the original owning decision has a durable verified receipt.</remarks>
internal sealed class RegisteredNativePlaylistCompetitions(Guid library, Guid origin, LiteDbDesktopPlaylistStore store,
    HttpRegisteredNativeEditsHost host, Func<RegisteredNativePlaylistScope, bool> selected) :
    IQueryHandler<GetRegisteredNativePlaylistConflict, RegisteredNativePlaylistConflictReview?>,
    ICommandHandler<ResolveRegisteredNativePlaylistConflict, RegisteredNativePlaylistSettlement>
{
    public void Register(RequestDispatcher.Builder routes) =>
        routes.RegisterQuery<GetRegisteredNativePlaylistConflict, RegisteredNativePlaylistConflictReview?>(this)
            .RegisterCommand<ResolveRegisteredNativePlaylistConflict, RegisteredNativePlaylistSettlement>(this);

    public async Task<Outcome<RegisteredNativePlaylistConflictReview?>> HandleAsync(GetRegisteredNativePlaylistConflict query,
        RequestContext context, CancellationToken token)
    {
        var active = await ReadActiveAsync(context, token).ConfigureAwait(false);
        if (active is not Outcome<RegisteredNativeEditAuthority>.Success { Value: var owner })
            return Failure<RegisteredNativeEditAuthority, RegisteredNativePlaylistConflictReview?>(active);
        var pending = await store.ReadRegisteredPlaylistCompetitionAsync(owner, token).ConfigureAwait(false);
        if (pending is not Outcome<RegisteredNativePlaylistLocalCompetition?>.Success { Value: var local })
            return Failure<RegisteredNativePlaylistLocalCompetition?, RegisteredNativePlaylistConflictReview?>(pending);
        if (local is null)
            return new Outcome<RegisteredNativePlaylistConflictReview?>.Success(null);
        var reviewed = await host.ReadPlaylistCompetitionAsync(new(owner.Access, local.Original), token).ConfigureAwait(false);
        return reviewed switch
        {
            Outcome<RegisteredNativePlaylistCompetition>.Success result => new Outcome<RegisteredNativePlaylistConflictReview?>.Success(new(local, result.Value)),
            Outcome<RegisteredNativePlaylistCompetition>.Conflict { Code: "registered-native-playlist-conflict-unavailable" } =>
                new Outcome<RegisteredNativePlaylistConflictReview?>.Success(null),
            _ => Failure<RegisteredNativePlaylistCompetition, RegisteredNativePlaylistConflictReview?>(reviewed)
        };
    }

    public async Task<Outcome<RegisteredNativePlaylistSettlement>> HandleAsync(ResolveRegisteredNativePlaylistConflict command,
        CommandContext context, CancellationToken token)
    {
        var active = await ReadActiveAsync(context.Request, token).ConfigureAwait(false);
        if (active is not Outcome<RegisteredNativeEditAuthority>.Success { Value: var owner })
            return Failure<RegisteredNativeEditAuthority, RegisteredNativePlaylistSettlement>(active);
        var decision = new ResolveRegisteredNativePlaylistCompetition(owner.Access, command.Review.Local.Original,
            command.Review.Host, command.Review.Local.Local, context.OperationId, command.Choice);
        var prepared = await store.PrepareRegisteredPlaylistDecisionAsync(owner, decision, token).ConfigureAwait(false);
        return prepared is Outcome<ResolveRegisteredNativePlaylistCompetition>.Success { Value: var exact }
            ? await SendPreparedAsync(store, host, owner, exact, token).ConfigureAwait(false)
            : Failure<ResolveRegisteredNativePlaylistCompetition, RegisteredNativePlaylistSettlement>(prepared);
    }

    internal static async Task<Outcome<RegisteredNativePlaylistSettlement>> SendPreparedAsync(LiteDbDesktopPlaylistStore store,
        HttpRegisteredNativeEditsHost host, RegisteredNativeEditAuthority authority, ResolveRegisteredNativePlaylistCompetition exact, CancellationToken token)
    {
        var settled = await host.ResolvePlaylistCompetitionAsync(exact, token).ConfigureAwait(false);
        if (settled is Outcome<RegisteredNativePlaylistSettlement>.Success { Value: var observed })
            return await store.CompleteRegisteredPlaylistDecisionAsync(authority, exact, observed, CancellationToken.None).ConfigureAwait(false);
        if (settled is Outcome<RegisteredNativePlaylistSettlement>.Conflict or Outcome<RegisteredNativePlaylistSettlement>.Invalid)
            await store.RejectRegisteredPlaylistDecisionAsync(authority, exact, CancellationToken.None).ConfigureAwait(false);
        return settled;
    }

    private async Task<Outcome<RegisteredNativeEditAuthority>> ReadActiveAsync(RequestContext context, CancellationToken token)
    {
        if (context.DirectCatalog is not null || context.OriginInstanceId != origin)
            return new Outcome<RegisteredNativeEditAuthority>.Invalid([new("registered-native-playlist-conflict-scope-mismatch")]);
        var active = await store.ReadRegisteredNativeEditAuthorityAsync(library, origin, token).ConfigureAwait(false);
        if (active is not Outcome<RegisteredNativeEditAuthority?>.Success { Value: var owner })
            return Failure<RegisteredNativeEditAuthority?, RegisteredNativeEditAuthority>(active);
        if (owner is not null)
        {
            var enrollment = owner.Access.Enrollment;
            if (selected(new(enrollment.LibraryId, enrollment.AgreementId, owner.Access.SnapshotId, owner.Access.LocalCatalogId,
                owner.Recipient, enrollment.AgreementRevision, enrollment.ScopeDigest)))
                return new Outcome<RegisteredNativeEditAuthority>.Success(owner);
        }
        return new Outcome<RegisteredNativeEditAuthority>.Conflict("registered-native-playlist-conflict-scope-mismatch", null);
    }

    private static Outcome<TResult> Failure<T, TResult>(Outcome<T> outcome) =>
        LiteDbDesktopPlaylistStore.DirectCatalogFailure<T, TResult>(outcome);
}
