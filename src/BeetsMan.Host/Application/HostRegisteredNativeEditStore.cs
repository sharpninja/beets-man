using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Host.Application;

/// <summary>Describes the actual Host native mapping used to translate a submitted metadata effect.</summary>
/// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract keeps stable identity and owning revision independent of the author's local native key.</remarks>
internal sealed record HostNativeEditMapping(long NativeKey, string IdentityDigest, long Revision);

/// <summary>Reports the retained authority and any previously durable effect of a submitted operation.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation restores the exact prepared owner result or original publication receipt.</remarks>
internal sealed record HostNativeEditAdmission(HostNativeEditMapping? Target, HostNativeEditMapping? BeforeAlbum, HostNativeEditMapping? AcceptedAlbum,
    NativeApplyRecord? Journal, RegisteredNativeEditReceipt? Receipt, NativeLibraryLocations? PhysicalOwner = null)
{
    /// <summary>Checks the original physical Host selection before admitting a prepared native operation.</summary>
    /// <remarks>2026-12-06: FR-LIBRARYREPLICA-001#ac-durable-reconciliation cannot recover an edit at another catalog with copied record identity.</remarks>
    internal bool MatchesPhysicalOwner(NativeLibraryLocations current)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return PhysicalOwner is { } pinned && string.Equals(pinned.ConfigurationPath, current.ConfigurationPath, comparison) &&
            string.Equals(pinned.CatalogPath, current.CatalogPath, comparison) && string.Equals(pinned.MusicRoot, current.MusicRoot, comparison);
    }
}

/// <summary>Summarizes a local pass over retained Registered native preparations.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation distinguishes held authority from temporary native failures.</remarks>
internal sealed record RegisteredNativeRecoveryPass(int Completed, int Held, int Retry);

/// <summary>Owns the Registered Host side of native metadata application and publication.</summary>
/// <remarks>2026-12-05: TR-RECORDS-ARCH-001#ac-litedb-repositories commits the verified native mapping, journal, original receipt and global feed on the Host owner transaction.</remarks>
internal interface IHostRegisteredNativeEditStore
{
    /// <summary>Serializes the final native effect admission and commit against changing the Host's consent.</summary>
    /// <param name="token">Cancels a caller still waiting to enter the authority boundary.</param>
    /// <returns>A lease to hold until the native effect and its owning result have settled.</returns>
    ValueTask<IDisposable> EnterNativeEffectAsync(CancellationToken token);
    Task<HostOutcome<IReadOnlyList<SubmitRegisteredNativeEdit>>> ReadPreparedNativeEditSourcesAsync(Guid library, CancellationToken token);
    Task<HostOutcome<HostNativeEditAdmission>> ReadNativeEditAdmissionAsync(SubmitRegisteredNativeEdit submission, AuthenticatedHostInstance caller,
        CancellationToken token, bool requirePreparedAuthority = false);
    Task<HostOutcome<NativeApplyRecord>> PrepareNativeEditAsync(SubmitRegisteredNativeEdit submission, NativeApprovedOperation approval,
        NativeLibraryLocations physicalOwner, AuthenticatedHostInstance caller, CancellationToken token);
    Task<HostOutcome<RegisteredNativeEditReceipt>> CommitNativeEditAsync(SubmitRegisteredNativeEdit submission, NativeApplyVerification verified,
        AuthenticatedHostInstance caller, CancellationToken token, bool requirePreparedAuthority = false);
    Task<HostOutcome<NativeApplyRecord>> HoldNativeEditConflictAsync(SubmitRegisteredNativeEdit submission, NativeApplyConflict conflict,
        AuthenticatedHostInstance caller, CancellationToken token, bool requirePreparedAuthority = false);
    Task<HostOutcome<RegisteredNativeEditPage>> ReadNativeEditAsync(ReadRegisteredNativeEdit query, AuthenticatedHostInstance caller, CancellationToken token);
    Task<HostOutcome<RegisteredNativeEditConflictReadback>> ReadNativeEditConflictAsync(ReadRegisteredNativeEditConflict query,
        AuthenticatedHostInstance caller, CancellationToken token);
    Task<HostOutcome<RegisteredNativeRatingReceipt>> SubmitRegisteredNativeRatingAsync(Guid library, AuthenticatedHostInstance caller,
        SubmitRegisteredNativeRating submission, CancellationToken token);
    Task<HostOutcome<RegisteredNativeListenerReceipt>> SubmitRegisteredNativeListenerAsync(Guid library, AuthenticatedHostInstance caller,
        SubmitRegisteredNativeListener submission, CancellationToken token);
    Task<HostOutcome<RegisteredNativePlaylistReceipt>> SubmitRegisteredNativePlaylistAsync(Guid library, AuthenticatedHostInstance caller,
        SubmitRegisteredNativePlaylist submission, CancellationToken token);
    Task<HostOutcome<RegisteredNativePlaylistCompetition>> ReadRegisteredPlaylistCompetitionAsync(Guid library,
        AuthenticatedHostInstance caller, ReadRegisteredNativePlaylistConflict request, CancellationToken token);
    Task<HostOutcome<RegisteredNativePlaylistSettlement>> SettleRegisteredPlaylistCompetitionAsync(Guid library,
        AuthenticatedHostInstance caller, ResolveRegisteredNativePlaylistCompetition request, CancellationToken token);
}
