using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.Replication;

/// <summary>Opens one held Registered metadata review from the selected Desktop and current authenticated Host.</summary>
public sealed record ReviewRegisteredNativeMetadataSettlement(Guid LibraryId, Guid InstanceId, RegisteredNativeMetadataConflictLocation Location, Guid ConflictId)
    : IQuery<RegisteredNativeMetadataSettlementReview>;

/// <summary>Retains both owning editions and the exact original transport proof presented for approval.</summary>
public sealed record RegisteredNativeMetadataSettlementReview(RegisteredNativeMetadataReview Token, string HostSourceProof,
    RegisteredNativeAuthorEdit? Author = null, RegisteredNativeEditPage? Inbound = null);

/// <summary>Records explicit Keep Host or Keep Local approval of the exact held native metadata effect.</summary>
public sealed record SettleRegisteredNativeMetadataConflict(RegisteredNativeMetadataSettlementReview Review, RegisteredNativeAppConflictChoice Choice)
    : ICommand<RegisteredNativeMetadataSettlementResult>;

/// <summary>Reports the independently observed Desktop result and optional durable Host settlement receipt.</summary>
public sealed record RegisteredNativeMetadataSettlementResult(Guid ResolutionOperationId, NativeReplicaOperationKey Original, Guid ConflictId,
    RegisteredNativeAppConflictChoice Choice, RegisteredNativeMetadataLocalProof Desktop, RegisteredNativeMetadataSettlementReceipt? Host,
    long? DesktopThrough);

/// <summary>Preserves the selected owning Desktop, authorized review and recoverable decision before native work.</summary>
public interface IRegisteredNativeMetadataSettlementOwner
{
    Task<Outcome<RegisteredNativeMetadataSettlementReview>> ReviewMetadataSettlementAsync(ReviewRegisteredNativeMetadataSettlement request,
        CancellationToken token);
    Task<Outcome<RegisteredNativeMetadataSettlementResult>> SettleMetadataAsync(SettleRegisteredNativeMetadataConflict request, Guid operation,
        CancellationToken token);
}

/// <summary>Registers the exact native metadata resolution CQRS without a fallback to the generic cached conflict handler.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment and ac-durable-reconciliation require selected owner authorization.</remarks>
public sealed class RegisteredNativeMetadataSettlementHandlers(Guid library, Guid actor, IRegisteredNativeMetadataSettlementOwner? owner)
    : IQueryHandler<ReviewRegisteredNativeMetadataSettlement, RegisteredNativeMetadataSettlementReview>,
      ICommandHandler<SettleRegisteredNativeMetadataConflict, RegisteredNativeMetadataSettlementResult>
{
    public RequestDispatcher.Builder Register(RequestDispatcher.Builder builder) => builder
        .RegisterQuery<ReviewRegisteredNativeMetadataSettlement, RegisteredNativeMetadataSettlementReview>(this)
        .RegisterCommand<SettleRegisteredNativeMetadataConflict, RegisteredNativeMetadataSettlementResult>(this);

    /// <inheritdoc />
    public Task<Outcome<RegisteredNativeMetadataSettlementReview>> HandleAsync(ReviewRegisteredNativeMetadataSettlement query,
        RequestContext context, CancellationToken token) =>
        query.LibraryId == library && query.InstanceId == actor && context.OriginInstanceId == actor && query.ConflictId != Guid.Empty
            ? owner?.ReviewMetadataSettlementAsync(query, token) ?? Unavailable<RegisteredNativeMetadataSettlementReview>()
            : Invalid<RegisteredNativeMetadataSettlementReview>();

    /// <inheritdoc />
    public Task<Outcome<RegisteredNativeMetadataSettlementResult>> HandleAsync(SettleRegisteredNativeMetadataConflict command,
        CommandContext context, CancellationToken token) =>
        command.Review is { Token: { } review } && review.Original.LibraryId == library && review.RecipientInstanceId == actor &&
        context.Request.OriginInstanceId == actor && context.OperationId != Guid.Empty && RegisteredNativeMetadataSettlementProtocol.IsReview(review) &&
        command.Choice is RegisteredNativeAppConflictChoice.KeepHost or RegisteredNativeAppConflictChoice.KeepLocal
            ? owner?.SettleMetadataAsync(command, context.OperationId, token) ?? Unavailable<RegisteredNativeMetadataSettlementResult>()
            : Invalid<RegisteredNativeMetadataSettlementResult>();

    private static Task<Outcome<T>> Invalid<T>() => Task.FromResult<Outcome<T>>(new Outcome<T>.Invalid([new("registered-native-metadata-settlement-scope-invalid")]));
    private static Task<Outcome<T>> Unavailable<T>() => Task.FromResult<Outcome<T>>(new Outcome<T>.DependencyFailure("registered-native-metadata-settlement-unavailable", true));
}
