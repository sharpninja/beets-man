using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Native.Persistence;
using LiteDB;

namespace BeetsMan.Desktop.Adapters.Persistence;

public sealed partial class LiteDbDesktopPlaylistStore : INativeCatalogRepairStore
{
    /// <inheritdoc />
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-native-readonly-open validates the candidate against one owning repository snapshot.</remarks>
    Task<Outcome<ImmutableArray<NativeCatalogRepairWitness>>> INativeCatalogRepairStore.ReadNativeCatalogRepairEvidenceAsync(
        NativeLibraryBinding current, ImmutableArray<NativeCatalogRepairIdentity> observed, CancellationToken cancellationToken,
        bool sameCatalogPath) =>
        OnLaneAsync(() => ReadNativeCatalogRepairEvidence(current, observed, cancellationToken, sameCatalogPath), cancellationToken);

    /// <inheritdoc />
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories commits the reviewed path only after all owning comparisons agree.</remarks>
    Task<Outcome<NativeLibraryBinding>> INativeCatalogRepairStore.ReattachNativeCatalogAsync(NativeLibraryBinding current,
        string candidatePath, ImmutableArray<NativeCatalogRepairIdentity> observed, ImmutableArray<NativeCatalogRepairWitness> reviewed,
        CancellationToken cancellationToken) => OnLaneAsync(() => Transact(() =>
            ReattachNativeCatalog(current, candidatePath, observed, reviewed, cancellationToken), cancellationToken), cancellationToken);

    /// <summary>Matches each active reservation by native kind, key and creation digest and validates every expected absence.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-native-readonly-open and TR-LIBRARYREPLICA-ARCH-001#ac-contract reject substitutions, unknown rows, and historical backups that resurrect a retired row.</remarks>
    private Outcome<ImmutableArray<NativeCatalogRepairWitness>> ReadNativeCatalogRepairEvidence(NativeLibraryBinding current,
        ImmutableArray<NativeCatalogRepairIdentity> observed, CancellationToken token, bool sameCatalogPath = false)
    {
        var persisted = database.GetCollection<BsonDocument>(NativeLibraryBindings).FindById(current.ProfileId);
        if (persisted is null || ReadNativeBinding(persisted) != current)
            return new Outcome<ImmutableArray<NativeCatalogRepairWitness>>.Conflict("native-catalog-repair-stale", null);

        var stock = new Dictionary<(NativeEntityKind Kind, long Key), string>();
        if (observed.IsDefault || !sameCatalogPath && observed.IsEmpty)
            return UnverifiedRepair(current.Revision);
        foreach (var row in observed)
        {
            if (!IsNativeKind(row.Kind) || row.NativeKey <= 0 || !IsNativeDigest(row.IdentityDigest) ||
                !stock.TryAdd((row.Kind, row.NativeKey), row.IdentityDigest))
                return UnverifiedRepair(current.Revision);
        }

        var read = ReadNativeEntityKeys(current.LibraryId, current.LocalCatalogId, token);
        if (read is not Outcome<ImmutableArray<NativeEntityKey>>.Success { Value: var keys })
            return read switch
            {
                Outcome<ImmutableArray<NativeEntityKey>>.Conflict conflict =>
                    new Outcome<ImmutableArray<NativeCatalogRepairWitness>>.Conflict(conflict.Code, conflict.ActualRevision),
                Outcome<ImmutableArray<NativeEntityKey>>.DependencyFailure failure =>
                    new Outcome<ImmutableArray<NativeCatalogRepairWitness>>.DependencyFailure(failure.Code, failure.Retryable),
                _ => UnverifiedRepair(current.Revision)
            };

        var retired = ReadNativeCatalogRepairRetirements(current, token);
        var checkedKeys = ImmutableArray.CreateBuilder<NativeCatalogRepairWitness>(keys.Length);
        foreach (var key in keys)
        {
            token.ThrowIfCancellationRequested();
            var identity = (key.EntityKind, key.NativeKey);
            var isRetired = key.EntityKind == NativeEntityKind.Item && retired.Contains(key.StableEntityId);
            if (isRetired ? stock.ContainsKey(identity) :
                !stock.Remove(identity, out var digest) || !string.Equals(digest, key.NativeIdentityDigest, StringComparison.Ordinal))
                return UnverifiedRepair(current.Revision);
            checkedKeys.Add(new(key, isRetired));
        }

        return stock.Count == 0
            ? new Outcome<ImmutableArray<NativeCatalogRepairWitness>>.Success(checkedKeys.MoveToImmutable())
            : UnverifiedRepair(current.Revision);
    }

    /// <summary>Persists only the catalog path and next revision under the original owner.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-startup-experience preserves existing migration, catalog selection, and application references atomically.</remarks>
    private Outcome<NativeLibraryBinding> ReattachNativeCatalog(NativeLibraryBinding current, string candidatePath,
        ImmutableArray<NativeCatalogRepairIdentity> observed, ImmutableArray<NativeCatalogRepairWitness> reviewed, CancellationToken token)
    {
        if (NormalizeNativeLocalPath(candidatePath) is not { } candidate || string.Equals(candidate, current.CatalogPath, NativePathComparison) ||
            string.Equals(candidate, current.ConfigPath, NativePathComparison))
            return new Outcome<NativeLibraryBinding>.Invalid([new("invalid-native-catalog-repair-path")]);
        if (File.Exists(current.CatalogPath))
            return new Outcome<NativeLibraryBinding>.Conflict("native-catalog-repair-original-available", current.Revision);
        if (!File.Exists(candidate))
            return new Outcome<NativeLibraryBinding>.DependencyFailure("native-catalog-unavailable", true);

        return CommitNativeRepair(current, candidate, NativeCatalogRepairTarget.Catalog, observed, reviewed, token);
    }

    /// <inheritdoc />
    Task<Outcome<NativeLibraryBinding>> INativeCatalogRepairStore.ReplaceNativeConfigurationAsync(NativeLibraryBinding current,
        string candidatePath, ImmutableArray<NativeCatalogRepairIdentity> observed, ImmutableArray<NativeCatalogRepairWitness> reviewed,
        CancellationToken cancellationToken) => OnLaneAsync(() => Transact(() =>
    {
        if (NormalizeNativeLocalPath(candidatePath) is not { } candidate || string.Equals(candidate, current.ConfigPath, NativePathComparison) ||
            string.Equals(candidate, current.CatalogPath, NativePathComparison))
            return new Outcome<NativeLibraryBinding>.Invalid([new("invalid-native-configuration-repair-path")]);
        if (!File.Exists(candidate))
            return new Outcome<NativeLibraryBinding>.DependencyFailure("native-config-unavailable", true);
        if (!File.Exists(current.CatalogPath))
            return new Outcome<NativeLibraryBinding>.DependencyFailure("native-catalog-unavailable", true);
        return CommitNativeRepair(current, candidate, NativeCatalogRepairTarget.Configuration, observed, reviewed, cancellationToken);
    }, cancellationToken), cancellationToken);

    private Outcome<NativeLibraryBinding> CommitNativeRepair(NativeLibraryBinding current, string candidate, NativeCatalogRepairTarget target,
        ImmutableArray<NativeCatalogRepairIdentity> observed, ImmutableArray<NativeCatalogRepairWitness> reviewed, CancellationToken token)
    {
        var configuration = target == NativeCatalogRepairTarget.Configuration;
        var checkedEvidence = ReadNativeCatalogRepairEvidence(current, observed, token, sameCatalogPath: configuration);
        if (checkedEvidence is not Outcome<ImmutableArray<NativeCatalogRepairWitness>>.Success { Value: var witnesses })
            return checkedEvidence switch
            {
                Outcome<ImmutableArray<NativeCatalogRepairWitness>>.DependencyFailure failure =>
                    new Outcome<NativeLibraryBinding>.DependencyFailure(failure.Code, failure.Retryable),
                _ => new Outcome<NativeLibraryBinding>.Conflict("native-catalog-repair-stale", current.Revision)
            };
        if (reviewed.IsDefault || !witnesses.SequenceEqual(reviewed))
            return new Outcome<NativeLibraryBinding>.Conflict("native-catalog-repair-stale", current.Revision);

        var bindings = database.GetCollection<BsonDocument>(NativeLibraryBindings);
        if (!configuration && bindings.FindAll().Any(other => other["_id"] != new BsonValue(current.ProfileId) && other["CatalogPath"].IsString &&
            string.Equals(other["CatalogPath"].AsString, candidate, NativePathComparison)))
            return new Outcome<NativeLibraryBinding>.Conflict("native-catalog-repair-candidate-already-bound", current.Revision);
        if (current.Revision == long.MaxValue)
            return new Outcome<NativeLibraryBinding>.Conflict("native-library-binding-revision-exhausted", current.Revision);

        var row = bindings.FindById(current.ProfileId);
        var next = configuration ? current with { ConfigPath = candidate, Revision = current.Revision + 1 } :
            current with { CatalogPath = candidate, Revision = current.Revision + 1 };
        if (configuration)
            row["ConfigPath"] = next.ConfigPath;
        else
            row["CatalogPath"] = next.CatalogPath;
        row["Revision"] = next.Revision;
        token.ThrowIfCancellationRequested();
        return bindings.Update(row)
            ? new Outcome<NativeLibraryBinding>.Success(next)
            : new Outcome<NativeLibraryBinding>.Conflict("native-catalog-repair-stale", current.Revision);
    }

    /// <summary>Reads only positively attributed, current catalog-only removals from the exact owning journal and released outbox.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation does not substitute physical absence, inherited baseline hints, or an uncommitted native review for an owning removal receipt.</remarks>
    private HashSet<Guid> ReadNativeCatalogRepairRetirements(NativeLibraryBinding binding, CancellationToken token)
    {
        var retired = new HashSet<Guid>();
        var journal = new NativeApplyJournalStorage(database);
        var library = binding.LibraryId;
        foreach (var row in database.GetCollection<BsonDocument>("native_apply_journal").Find(Query.EQ("LibraryId", library)))
        {
            token.ThrowIfCancellationRequested();
            if (!RegisteredRevocationText(row, "State", nameof(NativeApplyState.Applied)) || !row["AgreementId"].IsGuid ||
                !row["OriginInstanceId"].IsGuid || !row["OperationId"].IsGuid)
                continue;
            var key = new NativeReplicaOperationKey(library, row["AgreementId"].AsGuid, row["OriginInstanceId"].AsGuid, row["OperationId"].AsGuid);
            if (journal.Read(key) is { Failure: NativeJournalFailure.None, Value: { State: NativeApplyState.Applied,
                    Approval: { } approval, Verification: { Mutation: { } proof } } } && IsCurrentlyRetiredForBaseline(binding, approval, proof))
                retired.Add(approval.Intent.StableEntityId);
        }

        foreach (var row in database.GetCollection<BsonDocument>(NativeEditOutboxCollection).Find(Query.EQ(OutboxLibrary, library)))
        {
            token.ThrowIfCancellationRequested();
            if (!row["DeliveryState"].IsDocument || !RegisteredRevocationText(row["DeliveryState"].AsDocument, "State", "Deliverable"))
                continue;
            var edit = ReadNativeOutboxEntry(row);
            if (edit.Readback is { } proof && IsCurrentlyRetiredForBaseline(binding, edit.Approval, proof))
                retired.Add(edit.Approval.Intent.StableEntityId);
        }
        return retired;
    }

    /// <summary>Reports an unresolved identity without disclosing individual catalog rows.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-inspection lets the listener select another candidate without exposing private native metadata.</remarks>
    private static Outcome<ImmutableArray<NativeCatalogRepairWitness>> UnverifiedRepair(long revision) =>
        new Outcome<ImmutableArray<NativeCatalogRepairWitness>>.Conflict("native-catalog-repair-identity-unverified", revision);
}
