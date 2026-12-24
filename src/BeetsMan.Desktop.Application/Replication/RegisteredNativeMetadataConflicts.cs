using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.Replication;

/// <summary>Requests exact held metadata and available author-side Host evidence for the active Registered native replica.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation exposes retained opposing values while leaving both replicas unchanged.</remarks>
public sealed record GetRegisteredNativeMetadataConflicts(Guid LibraryId, Guid InstanceId) : IQuery<RegisteredNativeMetadataConflicts>;

/// <summary>Shows locally held conflicts and the result of inspecting the current submitted Host outbox operation.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation keeps local review available during retryable remote failure.</remarks>
public sealed record RegisteredNativeMetadataConflicts(Guid LibraryId, Guid InstanceId, Guid LocalCatalogId, Guid SnapshotId,
    ImmutableArray<RegisteredNativeEditConflict> Local, RegisteredNativeEditConflict? Host, string? HostReadFailure);

/// <summary>Reads actual retained conflicts for the current locally approved Registered native replica.</summary>
/// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract preserves ownership of conflict evidence in the actual native repository.</remarks>
public interface IRegisteredNativeMetadataConflictReader
{
    Task<Outcome<RegisteredNativeMetadataConflicts>> ReadConflictsAsync(CancellationToken token);
}

/// <summary>Routes authenticated Registered native conflict review to the scoped local owner.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment rejects attempts to read from a different configured desktop or library.</remarks>
public sealed class RegisteredNativeMetadataConflictHandlers(Guid library, Guid origin, IRegisteredNativeMetadataConflictReader? reader)
    : IQueryHandler<GetRegisteredNativeMetadataConflicts, RegisteredNativeMetadataConflicts>
{
    /// <summary>Registers the exact native review CQRS query for both configured and unconfigured catalogs.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation exposes a typed unavailable result before a baseline exists.</remarks>
    public RequestDispatcher.Builder Register(RequestDispatcher.Builder builder) =>
        builder.RegisterQuery<GetRegisteredNativeMetadataConflicts, RegisteredNativeMetadataConflicts>(this);

    /// <inheritdoc />
    public Task<Outcome<RegisteredNativeMetadataConflicts>> HandleAsync(GetRegisteredNativeMetadataConflicts query, RequestContext context, CancellationToken token) =>
        library != Guid.Empty && origin != Guid.Empty && query.LibraryId == library && query.InstanceId == origin && context.OriginInstanceId == origin
            ? reader?.ReadConflictsAsync(token) ?? Task.FromResult<Outcome<RegisteredNativeMetadataConflicts>>(
                new Outcome<RegisteredNativeMetadataConflicts>.DependencyFailure("registered-native-edit-review-unavailable", true))
            : Task.FromResult<Outcome<RegisteredNativeMetadataConflicts>>(
                new Outcome<RegisteredNativeMetadataConflicts>.Invalid([new("registered-native-edit-review-scope-mismatch")]));
}
