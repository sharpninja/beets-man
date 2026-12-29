using BeetsMan.Desktop.Application.Dispatch;

namespace BeetsMan.Desktop.Application.MediaJobs;

/// <summary>Exposes a single native audio track as a seekable PCM stream owned by the playback decoder.</summary>
/// <remarks>2026-12-29: Read bounded sectors from the selected disc for FR-PLAYQUEUE-001#ac-cd-album-mode.</remarks>
internal sealed class AudioDiscWaveStream(IAudioDiscSession session, int start, int end, byte[] header) : Stream
{
    private const int SectorBytes = 2352;
    private const int CacheSectors = 16;
    private long position;
    private int cacheStart = -1;
    private ReadOnlyMemory<byte> cache;
    private bool closed;

    /// <summary>Opens the exact selected drive and transfers its session to the validated track stream.</summary>
    /// <remarks>2026-12-29: Reject changed media before preparing a deck for FR-PLAYQUEUE-001#ac-cd-album-mode.</remarks>
    internal static async ValueTask<Outcome<Stream>> OpenAsync(IAudioDiscReader reader, string deviceId, string layoutDigest,
        int trackNumber, CancellationToken token)
    {
        var opened = await reader.OpenAsync(deviceId, token).ConfigureAwait(false);
        if (opened is not Outcome<IAudioDiscSession>.Success selected)
            return opened switch
            {
                Outcome<IAudioDiscSession>.Cancelled => new Outcome<Stream>.Cancelled(),
                Outcome<IAudioDiscSession>.Conflict conflict => new Outcome<Stream>.Conflict(conflict.Code, conflict.ActualRevision),
                Outcome<IAudioDiscSession>.Invalid invalid => new Outcome<Stream>.Invalid(invalid.Issues),
                Outcome<IAudioDiscSession>.DependencyFailure failure => new Outcome<Stream>.DependencyFailure(failure.Code, failure.Retryable),
                _ => throw new InvalidOperationException("Unexpected disc open result.")
            };

        var medium = selected.Value;
        var retained = false;
        try
        {
            if (token.IsCancellationRequested)
                return new Outcome<Stream>.Cancelled();
            if (!string.Equals(medium.Layout.LayoutDigest, layoutDigest, StringComparison.Ordinal))
                return new Outcome<Stream>.Conflict("disc-source-changed", null);
            if (medium.Layout.FindAudioTrack(trackNumber) is not { } range ||
                !medium.Layout.ContainsAudioRange(range.Start, range.End - range.Start))
                return new Outcome<Stream>.Invalid([new("disc-track-unavailable", nameof(trackNumber))]);
            var bytes = (long)(range.End - range.Start) * SectorBytes;
            if (bytes > uint.MaxValue - 36)
                return new Outcome<Stream>.Invalid([new("disc-audio-range-invalid", nameof(trackNumber))]);
            var stream = new AudioDiscWaveStream(medium, range.Start, range.End, AudioDiscCapture.WaveHeader((uint)bytes));
            retained = true;
            return new Outcome<Stream>.Success(stream);
        }
        finally
        {
            if (!retained)
                await medium.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <inheritdoc />
    public override bool CanRead => !closed;
    /// <inheritdoc />
    public override bool CanSeek => !closed;
    /// <inheritdoc />
    public override bool CanWrite => false;
    /// <inheritdoc />
    public override long Length => header.Length + (long)(end - start) * SectorBytes;

    /// <inheritdoc />
    public override long Position
    {
        get => position;
        set
        {
            ObjectDisposedException.ThrowIf(closed, this);
            ArgumentOutOfRangeException.ThrowIfNegative(value);
            position = value;
        }
    }

    /// <inheritdoc />
    public override long Seek(long offset, SeekOrigin origin)
    {
        Position = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => checked(position + offset),
            SeekOrigin.End => checked(Length + offset),
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };
        return position;
    }

    /// <inheritdoc />
    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    /// <inheritdoc />
    public override int Read(Span<byte> buffer)
    {
        ObjectDisposedException.ThrowIf(closed, this);
        if (buffer.IsEmpty || position >= Length)
            return 0;

        if (position < header.Length)
        {
            var count = Math.Min(header.Length - (int)position, buffer.Length);
            header.AsSpan((int)position, count).CopyTo(buffer);
            position += count;
            return count;
        }

        var trackOffset = position - header.Length;
        var sector = checked(start + (int)(trackOffset / SectorBytes));
        if (sector < cacheStart || (long)(sector - cacheStart) * SectorBytes >= cache.Length)
        {
            var sectors = Math.Min(CacheSectors, end - sector);
            var read = session.ReadAudioAsync(sector, sectors, CancellationToken.None).AsTask().GetAwaiter().GetResult();
            if (read is not Outcome<ReadOnlyMemory<byte>>.Success observed || observed.Value.Length != sectors * SectorBytes)
                throw new IOException("The selected optical track could not provide the requested PCM sectors.");
            cacheStart = sector;
            cache = observed.Value;
        }
        var offset = checked((sector - cacheStart) * SectorBytes + (int)(trackOffset % SectorBytes));
        var copied = Math.Min(buffer.Length, cache.Length - offset);
        cache.Span.Slice(offset, copied).CopyTo(buffer);
        position += copied;
        return copied;
    }

    /// <inheritdoc />
    public override void Flush() { }

    /// <inheritdoc />
    public override void SetLength(long value) => throw new NotSupportedException();

    /// <inheritdoc />
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    /// <inheritdoc />
    protected override void Dispose(bool disposing)
    {
        if (disposing && !closed)
        {
            closed = true;
            cache = default;
            session.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
        base.Dispose(disposing);
    }
}
