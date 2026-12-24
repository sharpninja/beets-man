namespace BeetsMan.Host.Contracts.V1;

/// <summary>Recognizes only a verified configured Item repoint when translating a Registered native publication.</summary>
/// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-effective-config and FR-LIBRARYREPLICA-001#ac-durable-reconciliation retain author policy as provenance and require independent path checks at each receiving owner.</remarks>
public static class RegisteredNativePathTransfer
{
    /// <summary>Identifies a receiving catalog whose reviewed relative paths cannot currently be used without affecting local media.</summary>
    public const string MediaUnavailable = "registered-native-path-media-unavailable";

    /// <summary>Checks the transferable author intent without substituting for independent approval and native readback verification.</summary>
    public static bool IsAuthorIntent(NativeApplyIntent intent) =>
        intent.RegisteredSourceApprovalDigest is null && (NativeMetadataReplicaValues.IsCatalogOnlyIntent(intent) || IsConfiguredRepoint(intent));

    /// <summary>Copies the original approval identity for a configured repoint and leaves ordinary metadata intents unchanged.</summary>
    public static string? DigestForReceiver(NativeApprovedOperation author) =>
        IsConfiguredRepoint(author.Intent) ? author.ApprovedIntentDigest : null;

    /// <summary>Checks a destination translation under the exact original author approval without adopting its configuration.</summary>
    public static bool MatchesDestination(NativeApprovedOperation author, NativeApplyIntent destination) =>
        IsAuthorIntent(author.Intent) && destination.Configuration is null &&
        (IsConfiguredRepoint(author.Intent)
            ? IsDestinationRepoint(destination) &&
                string.Equals(destination.RegisteredSourceApprovalDigest, author.ApprovedIntentDigest, StringComparison.Ordinal)
            : destination.RegisteredSourceApprovalDigest is null && NativeMetadataReplicaValues.IsCatalogOnlyIntent(destination));

    /// <summary>Validates the scope-local destination intent before the owning worker checks its local media.</summary>
    public static bool IsDestinationRepoint(NativeApplyIntent intent) =>
        intent.Configuration is null && NativeReplicaEnrollmentProtocol.IsScopeDigest(intent.RegisteredSourceApprovalDigest) && IsItemRepoint(intent);

    private static bool IsConfiguredRepoint(NativeApplyIntent intent) =>
        intent.Configuration is not null && intent.RegisteredSourceApprovalDigest is null && IsItemRepoint(intent);

    private static bool IsItemRepoint(NativeApplyIntent intent) =>
        intent is { TargetKind: NativeEntityKind.Item, Restoration: null, FileEffect: null, ExpectedNativeRevision: > 0 and < long.MaxValue,
            Before: { Kind: NativeEntityKind.Item, NativeKey: > 0 } before, Accepted: { Kind: NativeEntityKind.Item } accepted } &&
        before.NativeKey == accepted.NativeKey && before.AlbumNativeKey == accepted.AlbumNativeKey &&
        string.Equals(before.IdentityDigest, accepted.IdentityDigest, StringComparison.Ordinal) &&
        NativeReplicaMedia.IsSafeRelativePath(before.RelativeAudioPath) && NativeReplicaMedia.IsSafeRelativePath(accepted.RelativeAudioPath) &&
        !string.Equals(before.RelativeAudioPath, accepted.RelativeAudioPath, StringComparison.Ordinal);
}
