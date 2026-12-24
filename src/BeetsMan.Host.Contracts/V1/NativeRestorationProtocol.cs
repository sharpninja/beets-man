namespace BeetsMan.Host.Contracts.V1;

/// <summary>Identifies the exact retired local Item reservation that a separately reviewed settlement may restore.</summary>
/// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract fences creation against unrelated reuse of the retired local numeric key.</remarks>
public sealed record NativeRestorationFence(long RetiredNativeKey, string RetiredIdentityDigest, long RetiredNativeRevision)
{
    /// <summary>Validates a metadata-only Item creation against a positive original reserved revision.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation preserves the complete before ownership proof without a fictional live before value.</remarks>
    public bool Matches(NativeApplyIntent intent) =>
        intent is { TargetKind: NativeEntityKind.Item, Before: null, FileEffect: null, Accepted: { Kind: NativeEntityKind.Item, NativeKey: 0 } accepted } &&
        string.IsNullOrEmpty(accepted.IdentityDigest) && RetiredNativeKey > 0 && RetiredNativeRevision is > 0 and < long.MaxValue &&
        intent.ExpectedNativeRevision == RetiredNativeRevision && NativeReplicaEnrollmentProtocol.IsScopeDigest(RetiredIdentityDigest);

    /// <summary>Checks a fresh independently attributed destination identity without requiring a different SQLite numeric key.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract distinguishes the old reservation from a stock allocator's exact restored Item.</remarks>
    public bool HasFreshIdentity(NativeEntityRecord record) => record is { Kind: NativeEntityKind.Item, NativeKey: > 0 } &&
        NativeReplicaEnrollmentProtocol.IsScopeDigest(record.IdentityDigest) &&
        !string.Equals(record.IdentityDigest, RetiredIdentityDigest, StringComparison.OrdinalIgnoreCase);
}
