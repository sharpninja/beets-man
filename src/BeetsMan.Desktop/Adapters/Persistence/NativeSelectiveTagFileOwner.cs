using System.Collections.Immutable;
using System.Security.Cryptography;
using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;
using Microsoft.Extensions.Logging;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Reads exact embedded metadata and commits a separately verified tag file through the protected file owner.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-bulk-review and ac-native-update-write use the same local file owner in both tag directions.</remarks>
internal sealed class NativeSelectiveTagFileOwner(ILogger logger)
{
    /// <summary>Reads independently verified selected fields from the exact expected local audio.</summary>
    internal static async Task<Outcome<ImmutableArray<NativeField>>> ReadFieldsAsync(string musicRoot, NativeMaintenanceMedia expected,
        ImmutableArray<string> fields, CancellationToken token)
    {
        try
        {
            using var pinned = DirectPeerAudioDestination.Open(musicRoot, expected.RelativePath, createDirectories: false);
            using var source = pinned.OpenExisting();
            if (source is null || await MeasureAsync(source, expected.RelativePath, token).ConfigureAwait(false) != expected)
                return new Outcome<ImmutableArray<NativeField>>.Conflict("native-tag-source-changed", null);
            var values = NativeSelectiveTagFiles.ReadFields(source, expected.RelativePath, fields);
            return await MeasureAsync(source, expected.RelativePath, token).ConfigureAwait(false) == expected
                ? new Outcome<ImmutableArray<NativeField>>.Success(values)
                : new Outcome<ImmutableArray<NativeField>>.Conflict("native-tag-source-changed", null);
        }
        catch (Exception error) when (IsFileError(error))
        {
            return new Outcome<ImmutableArray<NativeField>>.DependencyFailure("native-tag-readable-file-required", true);
        }
    }

    /// <summary>Reopens the exact current audio entry and measures identity and bytes through a pinned no-follow handle.</summary>
    internal static async Task<NativeMaintenanceMedia?> InspectAsync(string root, string relativePath, CancellationToken token)
    {
        try
        {
            using var path = DirectPeerAudioDestination.Open(root, relativePath, createDirectories: false);
            using var file = path.OpenExisting();
            return file is null ? null : await MeasureAsync(file, relativePath, token).ConfigureAwait(false);
        }
        catch (DirectoryNotFoundException) { return null; }
    }

    /// <summary>Publishes only the verified new file and returns its independent readback, retaining the exact private original for settlement.</summary>
    /// <remarks>2026-12-26: FR-NATIVELIBRARY-001#ac-native-update-write and TEST-NATIVELIBRARY-001#ac-mock-then-bind set the prior creation time through the private Windows candidate handle before persisting replacement proof. Recovery still requires the exact approved bytes, replacement owner and independently verified quarantined original.</remarks>
    internal static async Task<Outcome<NativeMaintenanceMedia>> ReplaceAsync(NativeLibraryBinding binding, Guid effect,
        NativeMaintenanceMedia expected, NativeMaintenanceMedia? priorExpectedReplacement, ImmutableArray<NativeField> approved,
        Func<NativeMaintenanceMedia, CancellationToken, Task<Outcome<bool>>> persistExpected, CancellationToken token)
    {
        using var original = DirectPeerAudioDestination.Open(binding.MusicRoot, expected.RelativePath, createDirectories: false);
        using var backup = DirectPeerAudioDestination.OpenDeletionQuarantine(binding.MusicRoot, binding.LibraryId, binding.LocalCatalogId,
            effect, create: true);
        var current = await ObserveHeldAsync(original, expected.RelativePath, token).ConfigureAwait(false);
        if (priorExpectedReplacement is not null && current == priorExpectedReplacement)
            return new Outcome<NativeMaintenanceMedia>.Success(current);
        if (current is not null && current != expected)
        {
            if (OperatingSystem.IsWindows() && priorExpectedReplacement is not null &&
                MatchesPublishedWindowsReplacement(expected, priorExpectedReplacement, current) &&
                await ObserveHeldAsync(backup, expected.RelativePath, token).ConfigureAwait(false) == expected)
                return new Outcome<NativeMaintenanceMedia>.Success(current);

            return Pending("native-tag-source-owner-changed");
        }

        var backupObservation = await ObserveHeldAsync(backup, expected.RelativePath, token).ConfigureAwait(false);
        if (backupObservation is not null && (backupObservation != expected || current is not null) ||
            backupObservation is null && current is null)
            return Pending("native-tag-original-unverified");
        if (approved.IsDefaultOrEmpty && current == expected)
            return new Outcome<NativeMaintenanceMedia>.Success(expected);

        NativeMaintenanceMedia accepted;
        using (var candidate = DirectPeerAudioDestination.OpenProtectedMaintenanceCopy(binding.MusicRoot, expected.RelativePath, Guid.NewGuid()))
        {
            using (var input = (backupObservation is null ? original : backup).OpenExisting())
            {
                if (input is null || await MeasureAsync(input, expected.RelativePath, token).ConfigureAwait(false) != expected)
                    return Pending("native-tag-original-unverified");
                input.Position = 0;
                await input.CopyToAsync(candidate.Content, token).ConfigureAwait(false);
                if (await MeasureAsync(input, expected.RelativePath, token).ConfigureAwait(false) != expected)
                    return Pending("native-tag-original-unverified");

                // Windows can inherit the old creation time when the verified copy takes its name.
                // Set it while the protected handle is still private, before persisting its full proof.
                if (OperatingSystem.IsWindows())
                    File.SetCreationTimeUtc(candidate.Content.SafeFileHandle, File.GetCreationTimeUtc(input.SafeFileHandle));
            }

            NativeSelectiveTagFiles.EditAndVerify(candidate.Content, expected.RelativePath, approved, token);
            candidate.Content.Flush(flushToDisk: true);
            candidate.Content.Position = 0;
            accepted = new NativeMaintenanceMedia(expected.RelativePath, candidate.Content.Length,
                Convert.ToHexString(await SHA256.HashDataAsync(candidate.Content, token).ConfigureAwait(false)), candidate.ReadIdentity());
            var prepared = await persistExpected(accepted, token).ConfigureAwait(false);
            if (prepared is not Outcome<bool>.Success { Value: true })
                return prepared switch
                {
                    Outcome<bool>.Conflict conflict => new Outcome<NativeMaintenanceMedia>.Conflict(conflict.Code, conflict.ActualRevision),
                    Outcome<bool>.Cancelled => new Outcome<NativeMaintenanceMedia>.Cancelled(),
                    _ => Pending("native-tag-replacement-proof-unavailable")
                };

            token.ThrowIfCancellationRequested();
            if (backupObservation is null)
            {
                if (await ObserveHeldAsync(original, expected.RelativePath, token).ConfigureAwait(false) != expected ||
                    !original.TryMoveAudioEntryTo(backup))
                    return Pending("native-tag-original-unverified");
                if (await ObserveHeldAsync(backup, expected.RelativePath, token).ConfigureAwait(false) != expected)
                {
                    backup.TryMoveAudioEntryTo(original);
                    return Pending("native-tag-original-unverified");
                }
            }
            if (!candidate.TryCommitNoReplace())
            {
                backup.TryMoveAudioEntryTo(original);
                return Pending("native-tag-destination-conflict");
            }
        }
        return await ObserveHeldAsync(original, expected.RelativePath, token).ConfigureAwait(false) == accepted
            ? new Outcome<NativeMaintenanceMedia>.Success(accepted)
            : Pending("native-tag-destination-unverified");
    }

    /// <summary>Removes only the exact, independently verified private original after durable file-effect settlement.</summary>
    internal async Task CleanupAsync(NativeLibraryBinding binding, Guid effect, NativeMaintenanceMedia expected, CancellationToken token)
    {
        try
        {
            using var backup = DirectPeerAudioDestination.OpenDeletionQuarantine(binding.MusicRoot, binding.LibraryId, binding.LocalCatalogId,
                effect, create: false);
            using var owned = backup.OpenQuarantinedAudioForDeletion();
            if (owned is null || await MeasureAsync(owned, expected.RelativePath, token).ConfigureAwait(false) != expected)
                return;
            var identity = DirectPeerAudioDestination.ReadOwnedAudioFileIdentity(owned);
            if (!backup.PurgeVerifiedQuarantinedAudio(owned, identity))
                logger.LogWarning("Could not remove verified native tag rollback copy for effect {EffectId}", effect);
        }
        catch (DirectoryNotFoundException)
        {
            // The operation has no retained rollback directory.
        }
        catch (Exception error) when (IsFileError(error))
        {
            logger.LogWarning(error, "Verified native tag output retained while rollback copy cleanup remains pending for {EffectId}", effect);
        }
    }

    /// <summary>Measures the bytes and stable identity of precisely the held filesystem object.</summary>
    internal static async Task<NativeMaintenanceMedia> MeasureAsync(FileStream file, string relativePath, CancellationToken token)
    {
        var identity = DirectPeerAudioDestination.ReadOwnedAudioFileIdentity(file);
        var length = file.Length;
        file.Position = 0;
        var digest = Convert.ToHexString(await SHA256.HashDataAsync(file, token).ConfigureAwait(false));
        if (identity != DirectPeerAudioDestination.ReadOwnedAudioFileIdentity(file) || length != file.Length)
            throw new InvalidDataException("The file owner changed during its independent read.");
        return new(relativePath, length, digest, identity.Identity);
    }

    /// <summary>Matches an earlier prepared Windows file whose creation time changed during same-name publication.</summary>
    /// <remarks>2026-12-24: FR-NATIVELIBRARY-001#ac-native-update-write only recovers the journaled file index,
    /// original creation timestamp, exact approved path and verified bytes. The caller also verifies the quarantined original.</remarks>
    private static bool MatchesPublishedWindowsReplacement(NativeMaintenanceMedia original,
        NativeMaintenanceMedia prepared, NativeMaintenanceMedia reopened)
    {
        var previousOwner = original.OwnerIdentity.Split(':');
        var preparedOwner = prepared.OwnerIdentity.Split(':');
        return previousOwner is ["win", var volume, var previousFile, var creationTime] &&
            preparedOwner is ["win", var preparedVolume, var preparedFile, _] &&
            string.Equals(volume, preparedVolume, StringComparison.Ordinal) &&
            !string.Equals(previousFile, preparedFile, StringComparison.Ordinal) &&
            reopened == (prepared with { OwnerIdentity = $"win:{volume}:{preparedFile}:{creationTime}" });
    }
    private static async Task<NativeMaintenanceMedia?> ObserveHeldAsync(DirectPeerAudioDestination path, string relative, CancellationToken token)
    {
        using var file = path.OpenExisting();
        return file is null ? null : await MeasureAsync(file, relative, token).ConfigureAwait(false);
    }

    private static bool IsFileError(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException or
        PlatformNotSupportedException or EntryPointNotFoundException or TagLib.CorruptFileException or TagLib.UnsupportedFormatException;

    private static Outcome<NativeMaintenanceMedia> Pending(string code) => new Outcome<NativeMaintenanceMedia>.DependencyFailure(code, true);
}
