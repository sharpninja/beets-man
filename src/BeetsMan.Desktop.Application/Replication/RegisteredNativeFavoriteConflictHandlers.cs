using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.Replication;

/// <summary>Reads the exact reviewed favorite at the next held Registered feed position.</summary>
public sealed record GetRegisteredNativeFavoriteConflict(Guid LibraryId, Guid InstanceId) : IQuery<RegisteredNativeFavoriteConflict?>;

/// <summary>Approves one retained favorite edition under its current authenticated scope.</summary>
public sealed record ResolveRegisteredNativeFavoriteConflict(RegisteredNativeFavoriteConflict Expected, RegisteredNativeAppConflictChoice Choice)
    : ICommand<RegisteredNativeFavoriteResolutionReceipt>;

/// <summary>Owns review, prepared approval and verified Registered Favorite receipt.</summary>
public interface IRegisteredNativeFavoriteConflictOwner
{
    Task<Outcome<RegisteredNativeFavoriteConflict?>> ReadFavoriteConflictAsync(CancellationToken token);
    Task<Outcome<RegisteredNativeFavoriteResolutionReceipt>> ResolveFavoriteAsync(ResolveRegisteredNativeFavoriteConflict request, Guid operation,
        CancellationToken token);
}

/// <summary>Routes review and approval to the selected local owner without falling back to legacy authoring.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation retains the competing revisions until explicit local consent.</remarks>
public sealed class RegisteredNativeFavoriteConflictHandlers(Guid library, Guid origin, IRegisteredNativeFavoriteConflictOwner? owner)
    : IQueryHandler<GetRegisteredNativeFavoriteConflict, RegisteredNativeFavoriteConflict?>,
      ICommandHandler<ResolveRegisteredNativeFavoriteConflict, RegisteredNativeFavoriteResolutionReceipt>
{
    public RequestDispatcher.Builder Register(RequestDispatcher.Builder builder) => builder
        .RegisterQuery<GetRegisteredNativeFavoriteConflict, RegisteredNativeFavoriteConflict?>(this)
        .RegisterCommand<ResolveRegisteredNativeFavoriteConflict, RegisteredNativeFavoriteResolutionReceipt>(this);

    /// <inheritdoc />
    public Task<Outcome<RegisteredNativeFavoriteConflict?>> HandleAsync(GetRegisteredNativeFavoriteConflict query, RequestContext context, CancellationToken token) =>
        query.LibraryId == library && query.InstanceId == origin && context.OriginInstanceId == origin
            ? owner?.ReadFavoriteConflictAsync(token) ?? Unavailable<RegisteredNativeFavoriteConflict?>()
            : Denied<RegisteredNativeFavoriteConflict?>();

    /// <inheritdoc />
    public Task<Outcome<RegisteredNativeFavoriteResolutionReceipt>> HandleAsync(ResolveRegisteredNativeFavoriteConflict command,
        CommandContext context, CancellationToken token) =>
        command.Expected is { LocalOperation: { } scope } && scope.LibraryId == library &&
        scope.OriginInstanceId == origin && context.Request.OriginInstanceId == origin && context.OperationId != Guid.Empty
            ? owner?.ResolveFavoriteAsync(command, context.OperationId, token) ?? Unavailable<RegisteredNativeFavoriteResolutionReceipt>()
            : Denied<RegisteredNativeFavoriteResolutionReceipt>();

    private static Task<Outcome<T>> Denied<T>() => Task.FromResult<Outcome<T>>(
        new Outcome<T>.Invalid([new("registered-native-favorite-review-scope-mismatch")]));

    private static Task<Outcome<T>> Unavailable<T>() => Task.FromResult<Outcome<T>>(
        new Outcome<T>.DependencyFailure("registered-native-favorite-review-unavailable", true));
}
