using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.NativeManagement;
using BeetsMan.Host.Contracts.V1;
using Microsoft.Extensions.Logging;

namespace BeetsMan.Desktop.Adapters.Persistence;

/// <summary>Binds typed native tag commands to the shared independently verified scoped media owner.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-update-write uses the same selective file swap and readback as reviewed bulk maintenance.</remarks>
internal sealed class DesktopNativeTagEffectFiles(ILogger logger) : INativeTagEffectFileOwner
{
    private readonly NativeSelectiveTagFileOwner owner = new(logger);

    /// <inheritdoc />
    public async Task<NativeMaintenanceMedia?> InspectAsync(string musicRoot, string relativePath, CancellationToken token)
    {
        try { return await NativeSelectiveTagFileOwner.InspectAsync(musicRoot, relativePath, token).ConfigureAwait(false); }
        catch (Exception error) when (IsFileError(error))
        {
            logger.LogWarning(error, "Could not observe the scoped native tag file.");
            return null;
        }
    }

    /// <inheritdoc />
    public Task<Outcome<ImmutableArray<NativeField>>> ReadFieldsAsync(string musicRoot, NativeMaintenanceMedia expected,
        ImmutableArray<string> fields, CancellationToken token) =>
        NativeSelectiveTagFileOwner.ReadFieldsAsync(musicRoot, expected, fields, token);

    /// <inheritdoc />
    public async Task<Outcome<NativeMaintenanceMedia>> ReplaceAsync(NativeLibraryBinding binding, Guid effect, NativeMaintenanceMedia expected,
        NativeMaintenanceMedia? priorExpectedReplacement, ImmutableArray<NativeField> approved,
        Func<NativeMaintenanceMedia, CancellationToken, Task<Outcome<bool>>> persistExpected, CancellationToken token)
    {
        try
        {
            return await NativeSelectiveTagFileOwner.ReplaceAsync(binding, effect, expected, priorExpectedReplacement, approved,
                persistExpected, token).ConfigureAwait(false);
        }
        catch (Exception error) when (IsFileError(error))
        {
            logger.LogWarning(error, "Could not settle the scoped native tag file effect {EffectId}.", effect);
            return new Outcome<NativeMaintenanceMedia>.DependencyFailure("native-tag-effect-file-requires-readback", true);
        }
    }

    /// <inheritdoc />
    public Task CleanupAsync(NativeLibraryBinding binding, Guid effect, NativeMaintenanceMedia expected, CancellationToken token) =>
        owner.CleanupAsync(binding, effect, expected, token);

    private static bool IsFileError(Exception error) =>
        error is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException or ArgumentException;
}
