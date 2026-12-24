using System.Security.Cryptography;
using System.Text;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.NativeIntake;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Preserves the reviewed audio generation until the independent native catalog replacement completes.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag uses the existing protected same-volume file owner for each approved duplicate target.</remarks>
internal sealed class NativeImportReplacementFileOwner : INativeImportReplacementFileOwner
{
    private readonly INativeLocalAudioFileOwner audio = new NativeLocalAudioFileOwner();

    /// <inheritdoc />
    public async Task<Outcome<NativeImportAudioStamp>> InspectAsync(string root, string relativePath, CancellationToken token)
    {
        var incurred = await audio.InspectAsync(root, relativePath, token).ConfigureAwait(false);
        return incurred switch
        {
            Outcome<NativeLocalAudioFingerprint>.Success { Value: var file } =>
                new Outcome<NativeImportAudioStamp>.Success(new(file.RelativePath, file.Length, file.Sha256, file.FileIdentity)),
            Outcome<NativeLocalAudioFingerprint>.Invalid invalid => new Outcome<NativeImportAudioStamp>.Invalid(invalid.Issues),
            Outcome<NativeLocalAudioFingerprint>.Cancelled => new Outcome<NativeImportAudioStamp>.Cancelled(),
            Outcome<NativeLocalAudioFingerprint>.Conflict conflict => new Outcome<NativeImportAudioStamp>.Conflict(conflict.Code, conflict.ActualRevision),
            Outcome<NativeLocalAudioFingerprint>.DependencyFailure failure =>
                new Outcome<NativeImportAudioStamp>.DependencyFailure(failure.Code, failure.Retryable),
            _ => throw new InvalidOperationException("The reviewed file did not return an owning observation.")
        };
    }

    /// <inheritdoc />
    public async Task<Outcome<bool>> VerifyAsync(NativeImportFileReplacement intent, bool recovering, CancellationToken token)
    {
        using var target = Open(intent, intent.Existing.RelativePath);
        if (await MatchesAsync(target, intent.Existing, token).ConfigureAwait(false)) return Good();
        if (!recovering) return Changed();
        using var backup = OpenBackup(intent, create: false);
        if (backup is null || !await MatchesAsync(backup, intent.Existing, token).ConfigureAwait(false)) return Changed();
        var id = await ReadProofAsync(intent, token).ConfigureAwait(false);
        using var current = target.OpenExisting();
        return current is null || await MatchesIncomingAsync(current, intent, id, token).ConfigureAwait(false) ? Good() : Changed();
    }

    /// <inheritdoc />
    public async Task<Outcome<bool>> VerifyPublishedAsync(NativeImportFileReplacement intent, CancellationToken token)
    {
        using var target = Open(intent, intent.Existing.RelativePath);
        using var backup = OpenBackup(intent, create: false);
        if (backup is null || !await MatchesAsync(backup, intent.Existing, token).ConfigureAwait(false)) return Changed();
        var proof = await ReadProofAsync(intent, token).ConfigureAwait(false);
        return await MatchesIncomingAsync(target, intent, proof, token).ConfigureAwait(false) ? Good() : Changed();
    }

    /// <inheritdoc />
    public async Task<Outcome<bool>> PublishAsync(NativeImportFileReplacement intent, CancellationToken token)
    {
        using var destination = Open(intent, intent.Existing.RelativePath);
        using var candidate = Open(intent, intent.IncomingRelativePath);
        using var backup = OpenBackup(intent, create: true)!;
        var id = await ReadProofAsync(intent, token).ConfigureAwait(false);
        if (id is null)
        {
            using var file = candidate.OpenExisting();
            if (file is null || !await MatchesIncomingAsync(file, intent, expectedId: null, token).ConfigureAwait(false))
                return Changed();
            id = DirectPeerAudioDestination.ReadOwnedAudioFileIdentity(file).Identity;
            using var proof = OpenBackup(intent, create: true, proof: true)!;
            WriteProof(proof, id);
        }
        if (!await ReserveAsync(destination, backup, intent, token).ConfigureAwait(false))
            return Changed();
        if (await MatchesIncomingAsync(destination, intent, id, token).ConfigureAwait(false))
            return Good();

        try
        {
            if (await MatchesIncomingAsync(candidate, intent, id, token).ConfigureAwait(false) &&
                candidate.TryMoveAudioEntryTo(destination) &&
                await MatchesIncomingAsync(destination, intent, id, token).ConfigureAwait(false))
                return Good();
            RestoreVacant(destination, backup);
            return Changed();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            RestoreVacant(destination, backup);
            throw;
        }
    }

    /// <inheritdoc />
    public async Task<Outcome<bool>> RestoreAsync(NativeImportFileReplacement intent, CancellationToken token)
    {
        using var target = Open(intent, intent.Existing.RelativePath);
        if (await MatchesAsync(target, intent.Existing, token).ConfigureAwait(false)) return Good();
        using var backup = OpenBackup(intent, create: false);
        if (backup is null || !await MatchesAsync(backup, intent.Existing, token).ConfigureAwait(false)) return Changed();
        var id = await ReadProofAsync(intent, token).ConfigureAwait(false);
        if (!Vacant(target))
        {
            using var candidate = Open(intent, intent.IncomingRelativePath);
            if (!await MatchesIncomingAsync(target, intent, id, token).ConfigureAwait(false) ||
                !target.TryMoveAudioEntryTo(candidate))
                return Changed();
        }
        return backup.TryMoveAudioEntryTo(target) && await MatchesAsync(target, intent.Existing, token).ConfigureAwait(false)
            ? Good() : Changed();
    }

    /// <inheritdoc />
    public async Task<NativeImportAudioStamp?> ObserveCreatedScratchAsync(string relativePath, FileStream created, CancellationToken token)
    {
        try
        {
            var identity = DirectPeerAudioDestination.ReadOwnedAudioFileIdentity(created);
            var length = created.Length;
            created.Position = 0;
            var sha = Convert.ToHexString(await SHA256.HashDataAsync(created, token).ConfigureAwait(false));
            return length > 0 && length == created.Length && created.Position == length &&
                identity == DirectPeerAudioDestination.ReadOwnedAudioFileIdentity(created)
                ? new(relativePath, length, sha, identity.Identity) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or
            PlatformNotSupportedException or EntryPointNotFoundException)
        {
            return null;
        }
    }

    /// <inheritdoc />
    public async Task<Outcome<bool>> CompleteScratchAsync(NativeLocalAudioFileIntent intent, CancellationToken token)
    {
        var result = await audio.DeleteAsync(intent, _ => Task.FromResult(NativeLocalAudioClaimState.Unclaimed), token).ConfigureAwait(false);
        return result.Status is NativeLocalAudioDeletionStatus.Deleted or NativeLocalAudioDeletionStatus.UnattributedAbsence
            ? Good() : new Outcome<bool>.Conflict(result.Code ?? "native-import-cleanup-generation-changed", null);
    }

    /// <inheritdoc />
    public async Task<Outcome<bool>> CompleteAsync(NativeImportFileReplacement intent, CancellationToken token)
    {
        using var backup = OpenBackup(intent, create: false);
        using var proof = OpenBackup(intent, create: false, proof: true);
        using var old = backup?.OpenQuarantinedAudioForDeletion();
        using var proofFile = proof?.OpenQuarantinedAudioForDeletion();
        if (old is null && proofFile is null) return Good();
        if (proofFile is null) return Changed();
        var proofIdentity = DirectPeerAudioDestination.ReadOwnedAudioFileIdentity(proofFile);
        var id = await ReadProofFileAsync(proofFile, token).ConfigureAwait(false);
        using var destination = Open(intent, intent.Existing.RelativePath);
        if (!await MatchesIncomingAsync(destination, intent, id, token).ConfigureAwait(false) ||
            proofIdentity != DirectPeerAudioDestination.ReadOwnedAudioFileIdentity(proofFile)) return Changed();
        if (old is not null)
        {
            var oldIdentity = DirectPeerAudioDestination.ReadOwnedAudioFileIdentity(old);
            if (!await MatchesAsync(old, intent.Existing, token).ConfigureAwait(false) ||
                !backup!.PurgeVerifiedQuarantinedAudio(old, oldIdentity))
                return Changed();
        }
        return proof!.PurgeVerifiedQuarantinedAudio(proofFile, proofIdentity) ? Good() : Changed();
    }

    private static async Task<bool> ReserveAsync(DirectPeerAudioDestination destination, DirectPeerAudioDestination backup,
        NativeImportFileReplacement intent, CancellationToken token)
    {
        if (!Vacant(backup)) return await MatchesAsync(backup, intent.Existing, token).ConfigureAwait(false);
        if (!await MatchesAsync(destination, intent.Existing, token).ConfigureAwait(false) ||
            !destination.TryMoveAudioEntryTo(backup)) return false;
        if (await MatchesAsync(backup, intent.Existing, token).ConfigureAwait(false)) return true;
        RestoreVacant(destination, backup);
        return false;
    }

    private static DirectPeerAudioDestination Open(NativeImportFileReplacement intent, string path) =>
        DirectPeerAudioDestination.Open(intent.MusicRoot, path, createDirectories: false);

    private static DirectPeerAudioDestination? OpenBackup(NativeImportFileReplacement intent, bool create, bool proof = false)
    {
        var member = NativeGroupEffectIdentity.Operation(intent.OperationId, proof ? NativeEntityKind.Album : NativeEntityKind.Item, intent.MemberId);
        try { return DirectPeerAudioDestination.OpenDeletionQuarantine(intent.MusicRoot, intent.LibraryId, intent.LocalCatalogId, member, create); }
        catch (DirectoryNotFoundException) when (!create) { return null; }
    }

    private static bool Vacant(DirectPeerAudioDestination slot)
    {
        using var current = slot.OpenExisting();
        return current is null;
    }

    private static void RestoreVacant(DirectPeerAudioDestination target, DirectPeerAudioDestination backup)
    {
        if (Vacant(target)) backup.TryMoveAudioEntryTo(target);
    }

    private static async Task<string?> ReadProofAsync(NativeImportFileReplacement intent, CancellationToken token)
    {
        using var proof = OpenBackup(intent, create: false, proof: true);
        using var file = proof?.OpenExisting();
        return file is null ? null : await ReadProofFileAsync(file, token).ConfigureAwait(false);
    }

    private static async Task<string> ReadProofFileAsync(FileStream file, CancellationToken token)
    {
        if (file.Length is <= 0 or > 256) return string.Empty;
        var bytes = new byte[file.Length];
        await file.ReadExactlyAsync(bytes, token).ConfigureAwait(false);
        return Encoding.UTF8.GetString(bytes);
    }

    private static void WriteProof(DirectPeerAudioDestination proofEntry, string id)
    {
        using var proof = new FileStream(proofEntry.LocalPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        proof.Write(Encoding.UTF8.GetBytes(id));
        proof.Flush(flushToDisk: true);
    }

    private static async Task<bool> MatchesIncomingAsync(DirectPeerAudioDestination slot, NativeImportFileReplacement intent,
        string? id, CancellationToken token)
    {
        if (string.IsNullOrEmpty(id)) return false;
        using var current = slot.OpenExisting();
        return current is not null && await MatchesIncomingAsync(current, intent, id, token).ConfigureAwait(false);
    }

    private static Task<bool> MatchesIncomingAsync(FileStream current, NativeImportFileReplacement intent, string? expectedId,
        CancellationToken token) => MatchesBytesAsync(current, intent.IncomingSize, intent.IncomingSha256, expectedId, token);

    private static async Task<bool> MatchesAsync(DirectPeerAudioDestination slot, NativeImportAudioStamp expected, CancellationToken token)
    {
        using var current = slot.OpenExisting();
        return current is not null && await MatchesAsync(current, expected, token).ConfigureAwait(false);
    }

    private static Task<bool> MatchesAsync(FileStream current, NativeImportAudioStamp expected, CancellationToken token) =>
        MatchesBytesAsync(current, expected.Size, expected.Sha256, expected.FileIdentity, token);

    private static async Task<bool> MatchesBytesAsync(FileStream current, long size, string digest, string? expectedId,
        CancellationToken token)
    {
        var identity = DirectPeerAudioDestination.ReadOwnedAudioFileIdentity(current);
        return (expectedId is null || string.Equals(expectedId, identity.Identity, StringComparison.Ordinal)) &&
            current.Length == size && string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(current, token).ConfigureAwait(false)),
                digest, StringComparison.Ordinal) &&
            current.Length == size && identity == DirectPeerAudioDestination.ReadOwnedAudioFileIdentity(current);
    }

    private static Outcome<bool> Good() => new Outcome<bool>.Success(true);
    private static Outcome<bool> Changed() => new Outcome<bool>.Conflict("native-import-replace-target-changed", null);
}
