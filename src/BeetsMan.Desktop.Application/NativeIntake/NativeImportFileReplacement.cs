using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Application.NativeIntake;

/// <summary>Pins the desktop-owned destination, incoming member and private staging entry for one approved replacement.</summary>
public sealed record NativeImportFileReplacement(Guid LibraryId, Guid LocalCatalogId, Guid OperationId, Guid MemberId, string MusicRoot,
    NativeImportAudioStamp Existing, string IncomingRelativePath, long IncomingSize, string IncomingSha256);

/// <summary>Owns generation-aware inspection, protected replacement and preservation of the same exact audio entry.</summary>
public interface INativeImportReplacementFileOwner
{
    Task<Outcome<NativeImportAudioStamp>> InspectAsync(string musicRoot, string relativePath, CancellationToken token);
    Task<Outcome<bool>> VerifyAsync(NativeImportFileReplacement intent, bool recovering, CancellationToken token);
    Task<Outcome<bool>> VerifyPublishedAsync(NativeImportFileReplacement intent, CancellationToken token);
    Task<Outcome<bool>> PublishAsync(NativeImportFileReplacement intent, CancellationToken token);
    Task<Outcome<bool>> RestoreAsync(NativeImportFileReplacement intent, CancellationToken token);
    Task<Outcome<bool>> CompleteAsync(NativeImportFileReplacement intent, CancellationToken token);

    /// <summary>Captures the exact created scratch handle without reopening its possibly replaced name.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag retains only attributable scratch generations for cleanup.</remarks>
    Task<NativeImportAudioStamp?> ObserveCreatedScratchAsync(string relativePath, FileStream created, CancellationToken token) =>
        Task.FromResult<NativeImportAudioStamp?>(null);

    /// <summary>Removes only the recorded private scratch generation through the native file owner.</summary>
    Task<Outcome<bool>> CompleteScratchAsync(NativeLocalAudioFileIntent intent, CancellationToken token) =>
        Task.FromResult<Outcome<bool>>(new Outcome<bool>.DependencyFailure("native-import-cleanup-owner-unavailable", false));
}
