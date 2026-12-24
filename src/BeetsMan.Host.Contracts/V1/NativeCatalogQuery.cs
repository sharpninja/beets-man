namespace BeetsMan.Host.Contracts.V1;

/// <summary>Requests an ordered stock beets Item or Album query against the selected catalog.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query and TR-NATIVELIBRARY-ARCH-001#ac-contract preserve exact terms and sort tokens for native evaluation.</remarks>
/// <param name="Kind">The native entity kind to query.</param>
/// <param name="Terms">The ordered beets tokens, including any sort expressions and spaces within a token.</param>
public sealed record NativeCatalogQuery(NativeEntityKind Kind, string[] Terms);

/// <summary>Identifies a member of a native query match in the same catalog snapshot.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query and FR-NATIVELIBRARY-001#ac-bulk-review retain complete Album membership with stable scope checks.</remarks>
/// <param name="NativeKey">The native primary key within the entity kind.</param>
/// <param name="IdentityDigest">The current native identity fingerprint used by the owning catalog mapping.</param>
public sealed record NativeQueryIdentity(long NativeKey, string IdentityDigest);

/// <summary>Returns one native entity and the ordered members of a matched Album.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query keeps the result and membership in the same native observation.</remarks>
/// <param name="Entity">The exact projected native record.</param>
/// <param name="AlbumItems">The Album's native Item identities in native order, or an empty array for an Item.</param>
public sealed record NativeCatalogQueryMatch(NativeEntityRecord Entity, NativeQueryIdentity[] AlbumItems);

/// <summary>Returns the ordered native result and identifies the kind it represents.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query and TR-NATIVELIBRARY-ARCH-001#ac-contract carry an ordered result into the shared continuous grid.</remarks>
/// <param name="Kind">The entity kind selected by the request.</param>
/// <param name="Matches">The complete match set in beets order.</param>
public sealed record NativeCatalogQueryReadback(NativeEntityKind Kind, NativeCatalogQueryMatch[] Matches);
