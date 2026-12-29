using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Security.Cryptography;
using BeetsMan.Desktop.Application.Dispatch;

namespace BeetsMan.Desktop.Application.MediaJobs;

/// <summary>Identifies an available optical drive on this desktop.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc and TR-MEDIAWORKFLOW-ARCH-001#ac-contract bind the reviewed physical disc source.</remarks>
public sealed record AudioDiscDevice(string DeviceId, string DisplayName);

/// <summary>Identifies an ordered track boundary and its native audio flag.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc preserves the physical disc layout before selecting sectors.</remarks>
public readonly record struct AudioDiscTrack(int Number, int StartSector, bool IsAudio);

/// <summary>Identifies a validated, read-only table of contents independently of the drive or library.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc and FR-PLAYQUEUE-001#ac-cd-album-mode use track order and lead-out to identify a disc.</remarks>
public sealed class AudioDiscLayout
{
    /// <summary>Initializes the table of contents using the native track order and lead-out.</summary>
    /// <exception cref="ArgumentException">The tracks or lead-out do not form a valid table of contents.</exception>
    public AudioDiscLayout(ImmutableArray<AudioDiscTrack> tracks, int leadOutSector)
    {
        if (tracks.IsDefaultOrEmpty || tracks.Length > 99)
            throw new ArgumentException("A disc layout requires between one and 99 tracks.", nameof(tracks));

        var previousNumber = 0;
        var previousStart = -1;
        foreach (var track in tracks)
        {
            if (track.Number <= previousNumber || track.Number > 99 || track.StartSector <= previousStart)
                throw new ArgumentException("Track numbers and sector starts must increase in disc order.", nameof(tracks));
            previousNumber = track.Number;
            previousStart = track.StartSector;
        }

        if (leadOutSector <= previousStart)
            throw new ArgumentException("The lead-out must follow the last track start.", nameof(leadOutSector));

        Tracks = tracks;
        LeadOutSector = leadOutSector;
        var identity = new byte[(tracks.Length * 2 + 1) * sizeof(int)];
        for (var index = 0; index < tracks.Length; index++)
        {
            var offset = index * 2 * sizeof(int);
            BinaryPrimitives.WriteInt32BigEndian(identity.AsSpan(offset), tracks[index].Number);
            BinaryPrimitives.WriteInt32BigEndian(identity.AsSpan(offset + sizeof(int)), tracks[index].StartSector);
        }
        BinaryPrimitives.WriteInt32BigEndian(identity.AsSpan(identity.Length - sizeof(int)), leadOutSector);
        LayoutDigest = Convert.ToHexString(SHA256.HashData(identity));
    }

    /// <summary>Gets the native track boundaries in disc order.</summary>
    public ImmutableArray<AudioDiscTrack> Tracks { get; }

    /// <summary>Gets the exclusive final sector boundary.</summary>
    public int LeadOutSector { get; }

    /// <summary>Gets the SHA-256 of the big-endian track numbers, sector starts and final lead-out.</summary>
    public string LayoutDigest { get; }

    /// <summary>Gets the exact inclusive start and exclusive end of one audio track.</summary>
    /// <remarks>2026-12-29: Share native track boundaries between capture and direct playback for FR-PLAYQUEUE-001#ac-cd-album-mode.</remarks>
    public (int Start, int End)? FindAudioTrack(int trackNumber)
    {
        for (var index = 0; index < Tracks.Length; index++)
        {
            var track = Tracks[index];
            if (track.Number == trackNumber && track.IsAudio)
                return (track.StartSector, index + 1 < Tracks.Length ? Tracks[index + 1].StartSector : LeadOutSector);
        }
        return null;
    }

    /// <summary>Checks that the requested sectors lie within one audio track of this layout.</summary>
    public bool ContainsAudioRange(int firstSector, int sectorCount)
    {
        if (firstSector < 0 || sectorCount <= 0)
            return false;

        for (var index = 0; index < Tracks.Length; index++)
        {
            var track = Tracks[index];
            var end = index + 1 < Tracks.Length ? Tracks[index + 1].StartSector : LeadOutSector;
            if (firstSector >= track.StartSector && firstSector < end)
                return track.IsAudio && sectorCount <= end - firstSector;
        }
        return false;
    }
}

/// <summary>Lists local optical drives and opens an independently identified audio CD.</summary>
/// <remarks>2026-12-13: TR-MEDIAWORKFLOW-ARCH-001#ac-contract keeps platform access behind a typed, disposable disc port.</remarks>
public interface IAudioDiscReader
{
    /// <summary>Lists the drives offered by the operating system.</summary>
    ValueTask<ImmutableArray<AudioDiscDevice>> ListAsync(CancellationToken cancellationToken);

    /// <summary>Opens the exact selected drive and reads its current table of contents.</summary>
    ValueTask<Outcome<IAudioDiscSession>> OpenAsync(string deviceId, CancellationToken cancellationToken);
}

/// <summary>Owns one open drive and normalizes its raw CD-DA audio for encoding.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc makes sector reads and worker lifetime independently observable.</remarks>
public interface IAudioDiscSession : IAsyncDisposable
{
    /// <summary>Gets the table of contents observed when the drive was opened.</summary>
    AudioDiscLayout Layout { get; }

    /// <summary>Reads exactly the requested 2,352-byte sectors as 44.1 kHz stereo signed-16 little-endian PCM.</summary>
    /// <remarks>The reader refuses a range outside one audio track and a disc change detected after opening.</remarks>
    ValueTask<Outcome<ReadOnlyMemory<byte>>> ReadAudioAsync(int firstSector, int sectorCount, CancellationToken cancellationToken);
}
