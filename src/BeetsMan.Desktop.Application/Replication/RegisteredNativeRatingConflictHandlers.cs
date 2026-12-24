using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.Replication;

/// <summary>Reads the current exact Registered rating hold under its selected local library.</summary>
public sealed record GetRegisteredNativeRatingConflict(Guid LibraryId, Guid InstanceId) : IQuery<RegisteredNativeRatingConflictReview?>;

/// <summary>Shows the retained local and last independently verified Host editions of the same rating.</summary>
public sealed record RegisteredNativeRatingConflictReview(RegisteredNativeRatingConflictReference Original, RegisteredNativeRatingOwner ObservedWhenHeld,
    RegisteredNativeRatingOwner Local, RegisteredNativeRatingCompetition? Host, RegisteredNativeEditAccess Scope, bool IsAwaitingHost = false,
    PreparedRegisteredRatingChoice? PreparedDecision = null);

/// <summary>Identifies the original submitted choice available for an exact retry.</summary>
public sealed record PreparedRegisteredRatingChoice(Guid OperationId, RegisteredNativeAppConflictChoice Choice);

/// <summary>Approves the exact current local and observed Host editions for the held rating.</summary>
public sealed record ResolveRegisteredNativeRatingConflict(RegisteredNativeRatingConflictReview Expected, RegisteredNativeAppConflictChoice Choice)
    : ICommand<RegisteredNativeRatingSettlement>;

/// <summary>Connects a selected Registered replica's conflict commands and durable recovery.</summary>
public interface IRegisteredNativeRatingConflictOwner
{
    Task<Outcome<RegisteredNativeRatingConflictReview?>> ReadRatingConflictAsync(CancellationToken token);
    Task<Outcome<RegisteredNativeRatingSettlement>> ResolveRatingAsync(ResolveRegisteredNativeRatingConflict command, Guid operation, CancellationToken token);
}

/// <summary>Fences conflict choices to the configured Registered caller and the normal CQRS dispatcher.</summary>
public sealed class RegisteredNativeRatingConflictHandlers(Guid library, Guid origin, IRegisteredNativeRatingConflictOwner? owner) :
    IQueryHandler<GetRegisteredNativeRatingConflict, RegisteredNativeRatingConflictReview?>,
    ICommandHandler<ResolveRegisteredNativeRatingConflict, RegisteredNativeRatingSettlement>
{
    /// <summary>Registers the selected Native rating review and resolution without requiring a screen.</summary>
    public RequestDispatcher.Builder Register(RequestDispatcher.Builder routes) => routes
        .RegisterQuery<GetRegisteredNativeRatingConflict, RegisteredNativeRatingConflictReview?>(this)
        .RegisterCommand<ResolveRegisteredNativeRatingConflict, RegisteredNativeRatingSettlement>(this);

    /// <inheritdoc />
    public Task<Outcome<RegisteredNativeRatingConflictReview?>> HandleAsync(GetRegisteredNativeRatingConflict query,
        RequestContext context, CancellationToken token) =>
        owner is not null && Valid(context) && query.LibraryId == library && query.InstanceId == origin
            ? owner.ReadRatingConflictAsync(token) : Task.FromResult(Unavailable<RegisteredNativeRatingConflictReview?>());

    /// <inheritdoc />
    public Task<Outcome<RegisteredNativeRatingSettlement>> HandleAsync(ResolveRegisteredNativeRatingConflict command,
        CommandContext context, CancellationToken token) => owner is not null && Valid(context.Request) && context.OperationId != Guid.Empty && command.Expected is not null
            ? owner.ResolveRatingAsync(command, context.OperationId, token) : Task.FromResult(Unavailable<RegisteredNativeRatingSettlement>());

    private bool Valid(RequestContext context) => library != Guid.Empty && origin != Guid.Empty && context.DirectCatalog is null &&
        context.OriginInstanceId == origin && context.CorrelationId != Guid.Empty;

    private static Outcome<T> Unavailable<T>() => new Outcome<T>.Invalid([new("registered-native-rating-conflict-scope-unavailable")]);
}
