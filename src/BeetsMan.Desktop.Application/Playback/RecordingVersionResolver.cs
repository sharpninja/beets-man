using System.Collections.Immutable;

namespace BeetsMan.Desktop.Application.Playback;

/// <summary>Names the explicitly selected recording policy for one occurrence.</summary>
/// <remarks>2026-12-27: Limit modes to verified classifications for FR-TRACKVERSION-001#ac-verified-modes.</remarks>
public enum RecordingSelectionMode { Automatic, Concert, Studio, Karaoke }

/// <summary>Classifies the exact recording independently of its title or file name.</summary>
/// <remarks>2026-12-27: Preserve distinct confirmed alternatives for FR-TRACKVERSION-001#ac-confirmed-versions.</remarks>
public enum RecordingClassification { Unknown, Studio, LivePerformance, Karaoke }

/// <summary>Captures the native catalog owner against which the source occurrence must be resolved.</summary>
/// <remarks>2026-12-27: Fence catalog and library lookups for TR-TRACKVERSION-ARCH-001#ac-contract.</remarks>
public readonly record struct RecordingCatalogScope(Guid LibraryId, Guid LocalCatalogId);

/// <summary>Contains a resolved native audio candidate and verified classification within one catalog.</summary>
/// <remarks>2026-12-27: Preserve the exact file and classification for FR-TRACKVERSION-001#ac-confirmed-versions and ac-verified-modes.</remarks>
public sealed record RecordingVersionCandidate(RecordingCatalogScope Scope, Guid TrackId, Guid? AlbumId, string? LocalPath,
    RecordingClassification Classification, bool ClassificationVerified)
{
    /// <summary>Returns whether the owner verified a local audio path for this file.</summary>
    public bool IsAvailable => !string.IsNullOrWhiteSpace(LocalPath);
}

/// <summary>Contains the original queue occurrence plus only the verified source owner's recording choices.</summary>
/// <remarks>2026-12-27: Preserve explicit or absent album context and never replace the queue entry for FR-TRACKVERSION-001#ac-album-precedence.</remarks>
public sealed record RecordingVersionRequest(RecordingCatalogScope Scope, QueueEntry Occurrence, RecordingSelectionMode Mode,
    bool AlbumContextResolved, RecordingVersionCandidate? Original, ImmutableArray<RecordingVersionCandidate> ConfirmedVersions,
    Guid? PreferredTrackId, Guid? ExplicitTrackId);

/// <summary>Distinguishes an available file from a held fallback or unavailable recording.</summary>
/// <remarks>2026-12-27: Require explicit recovery when the selected recording is unavailable for FR-TRACKVERSION-001#ac-album-precedence.</remarks>
public enum RecordingVersionDisposition { Play, Offer, Unavailable }

/// <summary>Retains the original occurrence identity and the separate native file selected for playback.</summary>
/// <remarks>2026-12-27: Expose traceable selection and disclosure for FR-TRACKVERSION-001#ac-album-precedence.</remarks>
public sealed record RecordingVersionDecision(QueueEntry Occurrence, RecordingSelectionMode Mode,
    RecordingVersionDisposition Disposition, string Reason, RecordingVersionCandidate? File);

/// <summary>Chooses an eligible exact recording after the native owner resolves item, album and confirmed links.</summary>
/// <remarks>2026-12-27: Preserve fixture ordering, eligibility and disclosed recovery for TEST-TRACKVERSION-001#ac-mock-then-bind.</remarks>
public static class RecordingVersionResolver
{
    /// <summary>Resolves one occurrence while keeping the saved preference and source queue intact.</summary>
    public static RecordingVersionDecision Resolve(RecordingVersionRequest request)
    {
        var original = request.Original;
        if (original is null || original.Scope != request.Scope || original.TrackId != request.Occurrence.TrackId)
            return Decision(request, RecordingVersionDisposition.Unavailable, "recording-unavailable");
        if (request.Occurrence.AlbumContextId.HasValue && !request.AlbumContextResolved)
            return Decision(request, RecordingVersionDisposition.Unavailable, "album-context-unavailable");

        var confirmed = request.ConfirmedVersions.IsDefault ? [] : request.ConfirmedVersions;
        var candidates = confirmed.Where(candidate => candidate.Scope == request.Scope && candidate.TrackId != Guid.Empty &&
                candidate.TrackId != original.TrackId).DistinctBy(candidate => candidate.TrackId).Append(original).ToArray();
        if (request.ExplicitTrackId is { } explicitId &&
            candidates.FirstOrDefault(candidate => candidate.TrackId == explicitId && candidate.IsAvailable) is { } exact)
            return Decision(request, RecordingVersionDisposition.Play, "explicit", exact);

        return ResolveAutomatic(request, original, candidates);
    }

    /// <summary>Applies the reviewed mode, album, preference and deterministic fallback order.</summary>
    private static RecordingVersionDecision ResolveAutomatic(RecordingVersionRequest request, RecordingVersionCandidate original,
        RecordingVersionCandidate[] confirmed)
    {
        const string explicitFailure = "explicit-version-unavailable";
        var explicitUnavailable = request.ExplicitTrackId.HasValue;
        var matching = confirmed.Where(candidate => Matches(request.Mode, candidate)).ToArray();
        var playable = matching.Where(candidate => candidate.IsAvailable).OrderBy(candidate => candidate.TrackId).ToArray();
        if (playable.Length == 0)
        {
            return request.Mode == RecordingSelectionMode.Automatic || !original.IsAvailable
                ? Decision(request, RecordingVersionDisposition.Unavailable, explicitUnavailable ? explicitFailure : "recording-unavailable")
                : Decision(request, RecordingVersionDisposition.Offer, explicitUnavailable ? explicitFailure : "mode-unavailable", original);
        }

        var preferred = playable.FirstOrDefault(candidate => candidate.TrackId == request.PreferredTrackId);
        if (request.Occurrence.AlbumContextId is { } album)
        {
            if (playable.FirstOrDefault(candidate => candidate.AlbumId == album) is { } inAlbum)
                return Select(request, explicitUnavailable, "album-context", inAlbum);
            if (matching.Any(candidate => candidate.AlbumId == album))
                return Decision(request, RecordingVersionDisposition.Offer, explicitUnavailable ? explicitFailure : "album-file-unavailable",
                    preferred ?? playable[0]);
        }

        if (preferred is not null)
            return Select(request, explicitUnavailable, "saved-preference", preferred);
        if (matching.Any(candidate => candidate.TrackId == request.PreferredTrackId))
            return Select(request, explicitUnavailable, "preferred-file-unavailable",
                playable.FirstOrDefault(candidate => candidate.TrackId == original.TrackId) ?? playable[0]);
        return Select(request, explicitUnavailable, "deterministic-available", playable[0]);
    }

    /// <summary>Uses only verified classifications for nonautomatic modes.</summary>
    private static bool Matches(RecordingSelectionMode mode, RecordingVersionCandidate candidate) => mode switch
    {
        RecordingSelectionMode.Automatic => true,
        RecordingSelectionMode.Concert => candidate is { ClassificationVerified: true, Classification: RecordingClassification.LivePerformance },
        RecordingSelectionMode.Studio => candidate is { ClassificationVerified: true, Classification: RecordingClassification.Studio },
        RecordingSelectionMode.Karaoke => candidate is { ClassificationVerified: true, Classification: RecordingClassification.Karaoke },
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    };

    /// <summary>Offers a fallback if an explicit choice could not be played.</summary>
    private static RecordingVersionDecision Select(RecordingVersionRequest request, bool explicitUnavailable, string reason,
        RecordingVersionCandidate file) => explicitUnavailable
        ? Decision(request, RecordingVersionDisposition.Offer, "explicit-version-unavailable", file)
        : Decision(request, RecordingVersionDisposition.Play, reason, file);

    /// <summary>Associates each selected file or disclosure with the unchanged queue occurrence.</summary>
    private static RecordingVersionDecision Decision(RecordingVersionRequest request, RecordingVersionDisposition disposition,
        string reason, RecordingVersionCandidate? file = null) => new(request.Occurrence, request.Mode, disposition, reason, file);
}
