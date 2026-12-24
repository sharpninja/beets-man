using System.Security.Cryptography;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Executes the previously prepared, separately approved file effect through a contained native owner.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-local-review and ac-durable-reconciliation keep exact catalog proof and physical audio deletion local.</remarks>
internal sealed class NativeLocalAudioFileOwner : INativeLocalAudioFileOwner
{
    /// <inheritdoc />
    public async Task<Outcome<NativeLocalAudioFingerprint>> InspectAsync(string musicRoot, string relativePath, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(musicRoot) || !Path.IsPathFullyQualified(musicRoot) || !NativeReplicaMedia.IsSafeRelativePath(relativePath))
            return new Outcome<NativeLocalAudioFingerprint>.Invalid([new("native-audio-delete-path-invalid")]);
        try
        {
            using var source = DirectPeerAudioDestination.Open(musicRoot, relativePath, createDirectories: false);
            var observed = await ObserveAudioAsync(source, relativePath, token).ConfigureAwait(false);
            return observed is null ? new Outcome<NativeLocalAudioFingerprint>.Invalid([new("native-audio-delete-file-missing")]) :
                new Outcome<NativeLocalAudioFingerprint>.Success(observed.Fingerprint);
        }
        catch (InvalidDataException)
        {
            return new Outcome<NativeLocalAudioFingerprint>.Invalid([new("native-audio-delete-file-not-owned")]);
        }
        catch (Exception failure) when (failure is PlatformNotSupportedException or EntryPointNotFoundException)
        {
            return new Outcome<NativeLocalAudioFingerprint>.DependencyFailure("native-audio-delete-filesystem-unsupported", false);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            return new Outcome<NativeLocalAudioFingerprint>.DependencyFailure("native-audio-delete-readback-unavailable", true);
        }
    }

    /// <inheritdoc />
    public async Task<NativeLocalAudioDeletionResult> DeleteAsync(NativeLocalAudioFileIntent intent,
        Func<CancellationToken, Task<NativeLocalAudioClaimState>> verifyUnclaimed, CancellationToken token)
    {
        if (!ValidIntent(intent) || verifyUnclaimed is null)
            return Changed("native-audio-delete-intent-invalid");
        try
        {
            return await DeleteOwnedAudioAsync(intent, verifyUnclaimed, token).ConfigureAwait(false);
        }
        catch (InvalidDataException)
        {
            return Changed("native-audio-delete-file-not-owned");
        }
        catch (DirectoryNotFoundException)
        {
            return new(NativeLocalAudioDeletionStatus.UnattributedAbsence, "native-audio-delete-directory-missing");
        }
        catch (Exception failure) when (failure is PlatformNotSupportedException or EntryPointNotFoundException)
        {
            return new(NativeLocalAudioDeletionStatus.Unavailable, "native-audio-delete-filesystem-unsupported");
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            return new(NativeLocalAudioDeletionStatus.Unavailable, "native-audio-delete-readback-unavailable");
        }
    }

    /// <summary>Distinguishes a verified original, operation-owned quarantine and unattributed absence under the same pinned root.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation will resume a verified quarantined original and will never claim two missing paths after a crash.</remarks>
    private static async Task<NativeLocalAudioDeletionResult> DeleteOwnedAudioAsync(NativeLocalAudioFileIntent intent,
        Func<CancellationToken, Task<NativeLocalAudioClaimState>> verifyUnclaimed, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var pinned = intent.Fingerprint;
        using var source = DirectPeerAudioDestination.Open(intent.MusicRoot, pinned.RelativePath, createDirectories: false);
        using var previousQuarantine = OpenDeletionQuarantine(intent, create: false);
        var original = await ObserveAudioAsync(source, pinned.RelativePath, token).ConfigureAwait(false);
        var captured = previousQuarantine is null ? null : await ObserveAudioAsync(previousQuarantine, pinned.RelativePath, token).ConfigureAwait(false);
        if (captured is not null)
            return original is null && captured.Fingerprint == pinned
                ? await PurgeAsync(source, previousQuarantine!, intent, verifyUnclaimed, token).ConfigureAwait(false)
                : Changed("native-audio-delete-quarantine-competing-file");
        if (original is null)
            return new(NativeLocalAudioDeletionStatus.UnattributedAbsence, "native-audio-delete-absence-unattributed");
        if (original.Fingerprint != pinned)
            return Changed("native-audio-delete-reviewed-file-changed");

        var permit = await ConfirmClaimsAsync(verifyUnclaimed, token).ConfigureAwait(false);
        if (permit is not null)
            return permit;
        if (!SourceParentStillMatches(source, intent) ||
            (await ObserveAudioAsync(source, pinned.RelativePath, token).ConfigureAwait(false))?.Fingerprint != pinned)
            return Changed("native-audio-delete-reviewed-file-changed");
        using var quarantine = OpenDeletionQuarantine(intent, create: true)!;
        token.ThrowIfCancellationRequested();
        if (!source.TryMoveAudioEntryTo(quarantine))
            return Changed("native-audio-delete-quarantine-changed");

        // When a competing entry wins the source move, retain it at its original name if still vacant.
        try
        {
            if ((await ObserveAudioAsync(quarantine, pinned.RelativePath, token).ConfigureAwait(false))?.Fingerprint == pinned)
                return await PurgeAsync(source, quarantine, intent, verifyUnclaimed, token).ConfigureAwait(false);
        }
        catch (InvalidDataException)
        {
            return PreserveCompetingAudio(source, quarantine);
        }
        return PreserveCompetingAudio(source, quarantine);
    }

    /// <summary>Restores a wrongly captured competing directory entry without replacing a newly installed file.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-local-review never purges unapproved quarantine bytes.</remarks>
    private static NativeLocalAudioDeletionResult PreserveCompetingAudio(DirectPeerAudioDestination source, DirectPeerAudioDestination quarantine) =>
        quarantine.TryMoveAudioEntryTo(source) ? Changed("native-audio-delete-competing-file-restored") :
            Changed("native-audio-delete-competing-file-retained-in-quarantine");

    /// <summary>Rechecks the exact current catalog claim, verifies the actual capture again, and independently reads back both paths.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation reports a deletion only after the owning quarantine effect completes.</remarks>
    private static async Task<NativeLocalAudioDeletionResult> PurgeAsync(DirectPeerAudioDestination source, DirectPeerAudioDestination quarantine,
        NativeLocalAudioFileIntent intent, Func<CancellationToken, Task<NativeLocalAudioClaimState>> verifyUnclaimed, CancellationToken token)
    {
        var pinned = intent.Fingerprint;
        var permit = await ConfirmClaimsAsync(verifyUnclaimed, token).ConfigureAwait(false);
        if (!SourceParentStillMatches(source, intent))
            return Changed("native-audio-delete-source-directory-changed");
        if (permit is not null)
        {
            if ((await ObserveAudioAsync(quarantine, pinned.RelativePath, token).ConfigureAwait(false))?.Fingerprint == pinned)
                quarantine.TryMoveAudioEntryTo(source);
            return permit;
        }
        using (var competing = source.OpenExisting())
            if (competing is not null)
                return Changed("native-audio-delete-source-reoccupied");
        using (var owned = quarantine.OpenQuarantinedAudioForDeletion())
        {
            if (owned is null)
                return new(NativeLocalAudioDeletionStatus.UnattributedAbsence, "native-audio-delete-quarantine-disappeared");
            var observed = await ObserveStreamAsync(owned, pinned.RelativePath, token).ConfigureAwait(false);
            if (observed.Fingerprint != pinned)
                return Changed("native-audio-delete-quarantine-competing-file");
            token.ThrowIfCancellationRequested();
            if (!quarantine.PurgeVerifiedQuarantinedAudio(owned, observed.Identity))
                return Changed("native-audio-delete-quarantine-changed");
        }
        using var replacement = source.OpenExisting();
        using var retained = quarantine.OpenExisting();
        return replacement is null && retained is null ? new(NativeLocalAudioDeletionStatus.Deleted) :
            Changed("native-audio-delete-destination-reoccupied");
    }

    /// <summary>Confirms that the original address still leads to the verified containing directory.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-local-review prevents moving or deleting through a stale directory descriptor.</remarks>
    private static bool SourceParentStillMatches(DirectPeerAudioDestination source, NativeLocalAudioFileIntent intent)
    {
        using var current = DirectPeerAudioDestination.Open(intent.MusicRoot, intent.Fingerprint.RelativePath, createDirectories: false);
        return source.SameAudioParent(current);
    }

    /// <summary>Separates a live claimant from unavailable or unauthenticated catalog readback.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-local-review treats authorization as necessary at each physical boundary.</remarks>
    private static async Task<NativeLocalAudioDeletionResult?> ConfirmClaimsAsync(Func<CancellationToken, Task<NativeLocalAudioClaimState>> verifyUnclaimed,
        CancellationToken token) =>
        await verifyUnclaimed(token).ConfigureAwait(false) switch
        {
            NativeLocalAudioClaimState.Unclaimed => null,
            NativeLocalAudioClaimState.Claimed => new(NativeLocalAudioDeletionStatus.PathClaimed, "native-audio-delete-path-still-claimed"),
            _ => new(NativeLocalAudioDeletionStatus.Unavailable, "native-audio-delete-catalog-proof-unavailable")
        };

    /// <summary>Reopens private staging only underneath the pinned approved root.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation only a missing staging directory denotes an unstarted quarantine.</remarks>
    private static DirectPeerAudioDestination? OpenDeletionQuarantine(NativeLocalAudioFileIntent intent, bool create)
    {
        try { return DirectPeerAudioDestination.OpenDeletionQuarantine(intent.MusicRoot, intent.LibraryId, intent.LocalCatalogId, intent.OperationId, create); }
        catch (DirectoryNotFoundException) when (!create) { return null; }
    }

    /// <summary>Reads a no-follow regular file without mutating its name.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-local-review denies substitutes independently of source or quarantine placement.</remarks>
    private static async Task<ObservedAudio?> ObserveAudioAsync(DirectPeerAudioDestination path, string relative, CancellationToken token)
    {
        using var stream = path.OpenExisting();
        return stream is null ? null : await ObserveStreamAsync(stream, relative, token).ConfigureAwait(false);
    }

    /// <summary>Hashes the exact handle only while its birth identity, length, and modification evidence stay stable.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-local-review refuses partial input and in-place content races during verification.</remarks>
    private static async Task<ObservedAudio> ObserveStreamAsync(FileStream stream, string relative, CancellationToken token)
    {
        var identity = DirectPeerAudioDestination.ReadOwnedAudioFileIdentity(stream);
        var length = stream.Length;
        if (length <= 0)
            throw new InvalidDataException("The reviewed audio file is empty.");
        var digest = Convert.ToHexString(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));
        if (stream.Length != length || stream.Position != length || DirectPeerAudioDestination.ReadOwnedAudioFileIdentity(stream) != identity)
            throw new InvalidDataException("The reviewed audio bytes changed during verification.");
        return new(new(relative, length, digest, identity.Identity), identity);
    }

    /// <summary>Validates operation, local scope and canonical exact byte proof before opening any paths.</summary>
    /// <remarks>2026-12-05: TR-LIBRARYREPLICA-ARCH-001#ac-contract has no network deletion path or independent path-only authorization.</remarks>
    private static bool ValidIntent(NativeLocalAudioFileIntent? intent) => intent is { Fingerprint: { Length: > 0 } file } &&
        intent.LibraryId != Guid.Empty && intent.LocalCatalogId != Guid.Empty && intent.OperationId != Guid.Empty &&
        !string.IsNullOrWhiteSpace(intent.MusicRoot) && Path.IsPathFullyQualified(intent.MusicRoot) && NativeReplicaMedia.IsSafeRelativePath(file.RelativePath) &&
        NativeReplicaMedia.IsDigest(file.Sha256) && !string.IsNullOrWhiteSpace(file.FileIdentity);

    private static NativeLocalAudioDeletionResult Changed(string code) => new(NativeLocalAudioDeletionStatus.Changed, code);

    private sealed record ObservedAudio(NativeLocalAudioFingerprint Fingerprint, (string Identity, long ModifiedSeconds, uint ModifiedFraction) Identity);
}
