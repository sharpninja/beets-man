using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace BeetsMan.Desktop.Application.MediaJobs;

/// <summary>Calculates MusicBrainz's lookup identifier for a verified all-audio table of contents.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-explicit-provider uses the protocol described at https://musicbrainz.org/doc/Disc_ID_Calculation.</remarks>
internal static class MusicBrainzDiscIdentity
{
    /// <summary>Returns the provider's disc ID when the complete audio-session lead-out is available.</summary>
    internal static string? TryCalculate(AudioDiscLayout layout)
    {
        if (layout.Tracks.Any(track => !track.IsAudio) || layout.LeadOutSector > int.MaxValue - 150)
            return null;

        var offsets = new int[100];
        offsets[0] = layout.LeadOutSector + 150;
        foreach (var track in layout.Tracks)
            offsets[track.Number] = track.StartSector + 150;
        var data = new StringBuilder(804)
            .Append(layout.Tracks[0].Number.ToString("X2", CultureInfo.InvariantCulture))
            .Append(layout.Tracks[^1].Number.ToString("X2", CultureInfo.InvariantCulture));
        foreach (var offset in offsets)
            data.Append(offset.ToString("X8", CultureInfo.InvariantCulture));

#pragma warning disable CA5350 // MusicBrainz specifies SHA-1 for this non-security lookup identifier.
        var hash = SHA1.HashData(Encoding.ASCII.GetBytes(data.ToString()));
#pragma warning restore CA5350
        return Convert.ToBase64String(hash).Replace('+', '.').Replace('/', '_').Replace('=', '-');
    }
}
