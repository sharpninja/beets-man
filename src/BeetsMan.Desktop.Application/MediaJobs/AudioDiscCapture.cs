using System.Buffers.Binary;
using BeetsMan.Desktop.Application.Dispatch;

namespace BeetsMan.Desktop.Application.MediaJobs;

/// <summary>Stages the exact selected track from an observed optical layout as PCM WAV.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc keeps capture scoped to the reviewed optical track.</remarks>
internal static class AudioDiscCapture
{
    private const int SectorBytes = 2352;
    private const int SectorsPerRead = 75;
    private const int SampleRate = 44_100;
    private const ushort Channels = 2;
    private const ushort SampleBits = 16;
    private const ushort BlockAlign = Channels * (SampleBits / 8);
    private const int HeaderBytes = 44;
    private const int RiffPrefixBytes = 8;

    /// <summary>Writes one checked audio track to a new staging file and returns the capture outcome.</summary>
    /// <remarks>The caller owns the optical session and the staging file lifecycle.</remarks>
    internal static async Task<Outcome<bool>> CaptureAsync(IAudioDiscSession session, int trackNumber, string destination,
        CancellationToken cancellationToken)
    {
        var layout = session.Layout;
        var tracks = layout.Tracks;
        var index = 0;
        while (index < tracks.Length && tracks[index].Number != trackNumber)
            index++;
        if (index == tracks.Length || !tracks[index].IsAudio)
            return new Outcome<bool>.Invalid([new ValidationIssue("disc-track-unavailable", nameof(trackNumber))]);

        var first = tracks[index].StartSector;
        var end = index + 1 < tracks.Length ? tracks[index + 1].StartSector : layout.LeadOutSector;
        var sectorCount = end - first;
        var payloadBytes = (long)sectorCount * SectorBytes;
        if (!layout.ContainsAudioRange(first, sectorCount) || payloadBytes > uint.MaxValue - (HeaderBytes - RiffPrefixBytes))
            return new Outcome<bool>.Invalid([new ValidationIssue("disc-audio-range-invalid", nameof(trackNumber))]);

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using var file = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 16_384, options: FileOptions.Asynchronous | FileOptions.SequentialScan);
            await file.WriteAsync(WaveHeader((uint)payloadBytes), cancellationToken).ConfigureAwait(false);

            for (var sector = first; sector < end;)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var requested = Math.Min(SectorsPerRead, end - sector);
                var result = await session.ReadAudioAsync(sector, requested, cancellationToken).ConfigureAwait(false);
                if (result is not Outcome<ReadOnlyMemory<byte>>.Success success)
                    return CaptureFailure(result);
                if (success.Value.Length != requested * SectorBytes)
                    return new Outcome<bool>.DependencyFailure("disc-audio-length-mismatch", true);

                await file.WriteAsync(success.Value, cancellationToken).ConfigureAwait(false);
                sector += requested;
            }

            await file.FlushAsync(cancellationToken).ConfigureAwait(false);
            if (file.Length != HeaderBytes + payloadBytes)
                return new Outcome<bool>.DependencyFailure("disc-audio-length-mismatch", true);

            cancellationToken.ThrowIfCancellationRequested();
            return new Outcome<bool>.Success(true);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new Outcome<bool>.Cancelled();
        }
    }

    private static byte[] WaveHeader(uint payloadBytes)
    {
        var header = new byte[HeaderBytes];
        "RIFF"u8.CopyTo(header);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4), payloadBytes + (HeaderBytes - RiffPrefixBytes));
        "WAVEfmt "u8.CopyTo(header.AsSpan(8));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(16), 16); // PCM format descriptor size
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(20), 1); // Linear PCM
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(22), Channels);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(24), SampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(28), SampleRate * BlockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(32), BlockAlign);
        BinaryPrimitives.WriteUInt16LittleEndian(header.AsSpan(34), SampleBits);
        "data"u8.CopyTo(header.AsSpan(36));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(40), payloadBytes);
        return header;
    }

    private static Outcome<bool> CaptureFailure(Outcome<ReadOnlyMemory<byte>> result) => result switch
    {
        Outcome<ReadOnlyMemory<byte>>.Invalid invalid => new Outcome<bool>.Invalid(invalid.Issues),
        Outcome<ReadOnlyMemory<byte>>.Conflict conflict => new Outcome<bool>.Conflict(conflict.Code, conflict.ActualRevision),
        Outcome<ReadOnlyMemory<byte>>.DependencyFailure failure => new Outcome<bool>.DependencyFailure(failure.Code, failure.Retryable),
        Outcome<ReadOnlyMemory<byte>>.Cancelled => new Outcome<bool>.Cancelled(),
        _ => throw new InvalidOperationException("The optical read did not return a failure outcome.")
    };
}
