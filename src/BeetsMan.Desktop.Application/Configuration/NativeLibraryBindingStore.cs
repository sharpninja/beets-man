using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.Configuration;

/// <summary>Identifies the verified native catalog selected by one desktop profile.</summary>
/// <remarks>2026-12-05: TR-NATIVELIBRARY-ARCH-001#ac-contract and TR-RECORDS-ARCH-001#ac-litedb-c4-entities retain verified local paths, capability identity and migration review without duplicating native records.</remarks>
/// <param name="ProfileId">The owning desktop profile.</param>
/// <param name="LibraryId">The stable shared library identity.</param>
/// <param name="LocalCatalogId">The verified local copy of the native catalog.</param>
/// <param name="ConfigPath">The absolute beets configuration path.</param>
/// <param name="CatalogPath">The absolute beets catalog path.</param>
/// <param name="MusicRoot">The absolute media root selected for this catalog.</param>
/// <param name="CapabilityDigest">The SHA-256 digest of the verified adapter capabilities.</param>
/// <param name="MigrationReviewId">The associated legacy review, when present.</param>
/// <param name="Revision">The persisted binding revision.</param>
public sealed record NativeLibraryBinding(Guid ProfileId, Guid LibraryId, Guid LocalCatalogId, string ConfigPath,
    string CatalogPath, string MusicRoot, string CapabilityDigest, Guid? MigrationReviewId, long Revision);

/// <summary>Maps the stable entity identity to the exact native Item or Album in its bound local catalog.</summary>
/// <remarks>2026-12-05: TR-NATIVELIBRARY-ARCH-001#ac-contract and TR-RECORDS-ARCH-001#ac-litedb-c4-entities retain only the key, identity digest and observed revision.</remarks>
/// <param name="LibraryId">The owning library.</param>
/// <param name="EntityKind">Whether this is an Item or an Album.</param>
/// <param name="StableEntityId">The stable entity identity in this library and kind.</param>
/// <param name="LocalCatalogId">The exact local catalog containing the native key.</param>
/// <param name="NativeKey">The key assigned by beets.</param>
/// <param name="LastObservedRevision">The last verified native revision of the entity.</param>
/// <param name="NativeIdentityDigest">The SHA-256 identity used to detect native key replacement.</param>
public sealed record NativeEntityKey(Guid LibraryId, NativeEntityKind EntityKind, Guid StableEntityId, Guid LocalCatalogId,
    long NativeKey, long LastObservedRevision, string NativeIdentityDigest);

/// <summary>Pairs a proposed key observation with the exact prior revision it was based on.</summary>
/// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract rejects stale observations and replacements before accepting a new mapping.</remarks>
/// <param name="Mapping">The verified native key and observed revision.</param>
/// <param name="ExpectedLastObservedRevision">The revision to compare, or null when creating a new mapping.</param>
public sealed record NativeEntityKeyUpdate(NativeEntityKey Mapping, long? ExpectedLastObservedRevision);

/// <summary>Owns scoped binding and native identity observations in desktop storage.</summary>
/// <remarks>2026-12-05: TR-NATIVELIBRARY-ARCH-001#ac-contract, TR-LIBRARYREPLICA-ARCH-001#ac-contract and TR-RECORDS-ARCH-001#ac-litedb-repositories use explicit ownership and transactional revision comparisons.</remarks>
public interface INativeLibraryBindingStore
{
    /// <summary>Reads the verified native binding for the selected profile.</summary>
    /// <remarks>2026-12-05: TR-NATIVELIBRARY-ARCH-001#ac-contract resolves existing bindings without opening the native catalog for writing.</remarks>
    /// <param name="profileId">The exact desktop profile to read.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The persisted binding, an absent result for a new profile, or a typed failure.</returns>
    Task<Outcome<NativeLibraryBinding?>> ReadNativeLibraryBindingAsync(Guid profileId, CancellationToken cancellationToken);

    /// <summary>Persists the verified binding if its previous revision and immutable identities still match.</summary>
    /// <remarks>2026-12-05: TR-NATIVELIBRARY-ARCH-001#ac-contract prevents a stale profile write from switching the approved catalog.</remarks>
    /// <param name="proposed">The verified binding fields. The store assigns its revision.</param>
    /// <param name="expectedRevision">Zero for a new profile or the exact current binding revision.</param>
    /// <param name="cancellationToken">Cancels the write before commit.</param>
    /// <returns>The accepted binding at its assigned revision or a typed failure.</returns>
    Task<Outcome<NativeLibraryBinding>> SaveNativeLibraryBindingAsync(NativeLibraryBinding proposed, long expectedRevision,
        CancellationToken cancellationToken);

    /// <summary>Reads one native key in the exact library, local catalog and entity kind.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract prevents an Item or Album lookup from resolving an unrelated local owner.</remarks>
    /// <param name="libraryId">The exact owning library.</param>
    /// <param name="localCatalogId">The selected local copy.</param>
    /// <param name="entityKind">The native Item or Album category.</param>
    /// <param name="stableEntityId">The stable entity identity within the library and kind.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The scoped mapping, an absent result, or a typed failure.</returns>
    Task<Outcome<NativeEntityKey?>> ReadNativeEntityKeyAsync(Guid libraryId, Guid localCatalogId, NativeEntityKind entityKind,
        Guid stableEntityId, CancellationToken cancellationToken);

    /// <summary>Reads the stored key reservations for the exact bound catalog, including absent native rows.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract retains externally assigned stable identities and prevents a removed row from freeing its native key for reassignment.</remarks>
    /// <param name="libraryId">The stable library identity to resolve.</param>
    /// <param name="localCatalogId">The verified local catalog owning the reservations.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The exact stored reservations or a typed failure if the selected binding cannot be verified.</returns>
    Task<Outcome<ImmutableArray<NativeEntityKey>>> ReadNativeEntityKeysAsync(Guid libraryId, Guid localCatalogId,
        CancellationToken cancellationToken);

    /// <summary>Commits all native key observations together while the approved binding remains current.</summary>
    /// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories rolls back the batch if any observed entity is stale or conflicts with an existing identity.</remarks>
    /// <param name="profileId">The owning desktop profile.</param>
    /// <param name="expectedBindingRevision">The binding revision used to verify the observations.</param>
    /// <param name="updates">The verified observations and their prior mapping revisions.</param>
    /// <param name="cancellationToken">Cancels the batch before commit.</param>
    /// <returns>The accepted mappings in input order or a typed failure.</returns>
    Task<Outcome<ImmutableArray<NativeEntityKey>>> SaveNativeEntityKeysAsync(Guid profileId, long expectedBindingRevision,
        ImmutableArray<NativeEntityKeyUpdate> updates, CancellationToken cancellationToken);
}
