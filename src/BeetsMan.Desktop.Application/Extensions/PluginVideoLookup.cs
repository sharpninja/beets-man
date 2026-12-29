using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;

namespace BeetsMan.Desktop.Application.Extensions;

/// <summary>Identifies the exact native recording and its stable catalog ownership.</summary>
/// <remarks>2026-12-29: Keep preferences independent of display metadata for FR-MUSICVIDEO-001#ac-video-choice.</remarks>
public readonly record struct VideoRecordingKey(Guid LibraryId, Guid CatalogId, Guid RecordingId);

/// <summary>Captures the playback occurrence and bounded metadata used for candidate choice.</summary>
/// <remarks>2026-12-29: Associate a video lookup with one current recording for TR-MUSICVIDEO-ARCH-001#ac-contract.</remarks>
public sealed record VideoLookupSubject(Guid SessionId, Guid? EntryId, VideoRecordingKey Recording, string Title, string? Artist);

/// <summary>Identifies a video contribution from one negotiated worker activation.</summary>
/// <remarks>2026-12-29: Refuse retired descriptors for FR-PLUGINS-001#ac-recovery.</remarks>
public sealed record VideoContributionReference(string PluginId, string Version, string ContributionId, Guid ActivationId);

/// <summary>Describes the bounded outcome of a provider lookup.</summary>
/// <remarks>2026-12-29: Surface unavailable results without changing playback for FR-MUSICVIDEO-001#ac-single-source-fallback.</remarks>
public enum VideoLookupStatus { Matches, NoMatches, Offline, Unconfigured }

/// <summary>Identifies a candidate for the supported YouTube player.</summary>
/// <remarks>2026-12-29: Use a provider ID rather than arbitrary embedded content for FR-MUSICVIDEO-001#ac-video-choice.</remarks>
public sealed record VideoCandidate(string VideoId, string Title)
{
    /// <summary>Checks the character set and length accepted by the YouTube player.</summary>
    public static bool IsValidId(string? value) => value is { Length: 11 } &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');
}

/// <summary>Contains the exact admitted provider results for one lookup.</summary>
/// <remarks>2026-12-29: Carry the worker activation and occurrence to the chooser for TR-MUSICVIDEO-ARCH-001#ac-contract.</remarks>
public sealed record PluginVideoMatches(VideoContributionReference Source, VideoLookupSubject Subject, VideoLookupStatus Status,
    ImmutableArray<VideoCandidate> Candidates);

/// <summary>Invokes a negotiated worker contribution without granting it playback or embed authority.</summary>
/// <remarks>2026-12-29: Recheck the exact activation after the response for FR-MUSICVIDEO-001#ac-single-source-fallback.</remarks>
public sealed partial class PluginWorkerSupervisor
{
    /// <summary>Verifies an exact contribution before the desktop uses its descriptor.</summary>
    public bool IsCurrentVideoContribution(VideoContributionReference source)
    {
        lock (gate)
        {
            Reconcile(registry);
            return FindVideoWorker(source) is not null;
        }
    }

    /// <summary>Gets video candidates only from the currently selected ready activation.</summary>
    public async Task<Outcome<PluginVideoMatches>> LookupVideoAsync(VideoContributionReference source, VideoLookupSubject subject,
        CancellationToken token)
    {
        if (subject.SessionId == Guid.Empty || subject.EntryId == Guid.Empty || subject.Recording.LibraryId == Guid.Empty ||
            subject.Recording.CatalogId == Guid.Empty || subject.Recording.RecordingId == Guid.Empty ||
            !IsValidVideoText(subject.Title) || subject.Artist is { } artist && !IsValidVideoText(artist))
            return new Outcome<PluginVideoMatches>.Invalid([new("invalid-video-lookup")]);
        IPluginWorker? worker;
        lock (gate)
        {
            Reconcile(registry);
            worker = FindVideoWorker(source);
        }
        if (worker is null)
            return new Outcome<PluginVideoMatches>.Conflict("video-contribution-unavailable", null);
        var matches = await worker.LookupVideoAsync(source, subject, token).ConfigureAwait(false);
        lock (gate)
        {
            Reconcile(registry);
            if (token.IsCancellationRequested)
                return new Outcome<PluginVideoMatches>.Cancelled();
            if (!ReferenceEquals(worker, FindVideoWorker(source)))
                return new Outcome<PluginVideoMatches>.Conflict("video-contribution-retired", null);
        }
        return matches;
    }

    /// <summary>Resolves a worker only when the exact enabled contribution belongs to the current activation.</summary>
    private IPluginWorker? FindVideoWorker(VideoContributionReference source)
    {
        var entry = entries.GetValueOrDefault((source.PluginId, source.Version));
        return shutdown is null && entry is { Worker: { } worker } && entry.ActivationId == source.ActivationId &&
            worker.Contributions.Any(item => item.Kind == PluginContributionKind.Video &&
                string.Equals(item.ContributionId, source.ContributionId, StringComparison.Ordinal)) ? worker : null;
    }

    /// <summary>Accepts only bounded display/search text in protocol requests.</summary>
    private static bool IsValidVideoText(string text) => text is { Length: > 0 and <= 256 } && !text.Any(char.IsControl);
}
