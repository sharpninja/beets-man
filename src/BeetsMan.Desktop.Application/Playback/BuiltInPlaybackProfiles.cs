using System.Collections.Immutable;

namespace BeetsMan.Desktop.Application.Playback;

/// <summary>Supplies the nine pinned playback profiles from approved Observation 12.</summary>
/// <remarks>2026-12-27: Preserve the exact neutral-preamp genre curves for FR-PLAYBACKPROFILE-001#ac-genre-eq.</remarks>
public static class BuiltInPlaybackProfiles
{
    /// <summary>Lists the ten mixer frequencies in playback order.</summary>
    public static ImmutableArray<double> BandCenters { get; } = [31.25, 62.5, 125, 250, 500, 1000, 2000, 4000, 8000, 16000];

    /// <summary>Lists the approved curves with stable IDs across desktop reinstalls.</summary>
    public static ImmutableArray<NativePlaybackProfile> All { get; } =
    [
        Create(1, "Flat", [0, 0, 0, 0, 0, 0, 0, 0, 0, 0]),
        Create(2, "Classical", [0, 0, 0, 0, 0, 0, 0, -1.5, -3.5, -5]),
        Create(3, "Dance", [5, 5, 4, 2, 0.5, 0, -2, -3, -3.5, 0]),
        Create(4, "Pop", [-1, -0.5, 1.5, 3, 4, 3, 1, -0.5, -1, -1]),
        Create(5, "Reggae", [0, 0, 0, 0, -2, 0, 2, 3, 2, 0]),
        Create(6, "Rock", [4, 4, 3, -1, -3.5, -1.5, 0.5, 3, 5, 5.5]),
        Create(7, "Ska", [-1, -1, -2, -2, -0.5, 2, 2.5, 3.5, 4.5, 5]),
        Create(8, "Soft Rock", [2, 2, 2, 1.5, 0.5, -2, -2.5, -2.5, -1, 4.5]),
        Create(9, "Techno", [4, 4, 3, 1, -2, -2.5, -1, 1.5, 4.5, 4.5])
    ];

    /// <summary>Pairs each approved gain with its fixed center frequency and local identifier.</summary>
    private static NativePlaybackProfile Create(byte number, string name, double[] gains) =>
        new(new Guid(0x49d1329b, 0x372c, 0x4704, 0x9a, 0x91, 0x49, 0xf7, 0x43, 0x8a, 0xc1, number), 1, name,
            [.. BandCenters.Zip(gains, (frequency, gain) => new PlaybackProfileBand(frequency, gain))], 0, PlaybackProfileKind.BuiltIn);
}
