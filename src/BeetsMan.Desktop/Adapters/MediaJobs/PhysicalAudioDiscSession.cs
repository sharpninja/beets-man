using System.Buffers.Binary;
using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MediaJobs;
using Microsoft.Win32.SafeHandles;

namespace BeetsMan.Desktop.Adapters.MediaJobs;

/// <summary>Owns one physical drive handle from the initial TOC through the last native read.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc keeps PCM and disc changes scoped to this session.</remarks>
internal sealed class PhysicalAudioDiscSession(
    OpticalDiscTransport transport, AudioDiscLayout layout, long mediumGeneration) : IAudioDiscSession
{
    private readonly Lock lifetime = new();
    private readonly SemaphoreSlim nativeAccess = new(1, 1);
    private readonly CancellationTokenSource closing = new();
    private Task? disposal;
    private bool mediumChanged;

    public AudioDiscLayout Layout { get; } = layout;

    internal static async ValueTask<Outcome<IAudioDiscSession>> OpenAsync(
        Func<OpticalDiscTransport> open, CancellationToken cancellationToken)
    {
        try
        {
            return await Task.Run<Outcome<IAudioDiscSession>>(() =>
            {
                var device = open();
                try
                {
                    var generation = device.GetMediumGeneration(cancellationToken);
                    var observedLayout = device.ReadLayout(cancellationToken);
                    device.RequireMmcCdRead(cancellationToken);
                    if (device.GetMediumGeneration(cancellationToken) != generation)
                        throw new OpticalDiscException(OpticalDiscFault.Changed);

                    cancellationToken.ThrowIfCancellationRequested();
                    return new Outcome<IAudioDiscSession>.Success(new PhysicalAudioDiscSession(device, observedLayout, generation));
                }
                catch
                {
                    device.Dispose();
                    throw;
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new Outcome<IAudioDiscSession>.Cancelled();
        }
        catch (OpticalDiscException failure)
        {
            return failure.ToOutcome<IAudioDiscSession>();
        }
    }

    public async ValueTask<Outcome<ReadOnlyMemory<byte>>> ReadAudioAsync(
        int firstSector, int sectorCount, CancellationToken cancellationToken)
    {
        if (!Layout.ContainsAudioRange(firstSector, sectorCount) || sectorCount > Array.MaxLength / OpticalDiscTransport.SectorBytes)
            return new Outcome<ReadOnlyMemory<byte>>.Invalid([new ValidationIssue("disc-audio-range-invalid", nameof(firstSector))]);

        CancellationTokenSource readCancellation;
        lock (lifetime)
        {
            if (disposal is not null)
                return new Outcome<ReadOnlyMemory<byte>>.DependencyFailure("disc-reader-closed", false);
            readCancellation = CancellationTokenSource.CreateLinkedTokenSource(closing.Token, cancellationToken);
        }

        using (readCancellation)
        {
            var token = readCancellation.Token;
            try
            {
                await nativeAccess.WaitAsync(token).ConfigureAwait(false);
                try
                {
                    return await Task.Run(() => Read(firstSector, sectorCount, token), token).ConfigureAwait(false);
                }
                finally
                {
                    nativeAccess.Release();
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                return new Outcome<ReadOnlyMemory<byte>>.Cancelled();
            }
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (lifetime)
            return new ValueTask(disposal ??= CloseAsync());
    }

    private async Task CloseAsync()
    {
        await closing.CancelAsync().ConfigureAwait(false);
        await nativeAccess.WaitAsync().ConfigureAwait(false);
        try
        {
            transport.Dispose();
        }
        finally
        {
            nativeAccess.Release();
            closing.Dispose();
        }
    }

    private Outcome<ReadOnlyMemory<byte>> Read(int firstSector, int sectorCount, CancellationToken token)
    {
        try
        {
            RequireSameMedium(token);
            var pcm = new byte[sectorCount * OpticalDiscTransport.SectorBytes];
            for (var offset = 0; offset < sectorCount;)
            {
                token.ThrowIfCancellationRequested();
                var count = Math.Min(OpticalDiscTransport.MaxTransferSectors, sectorCount - offset);
                transport.ReadSectors(firstSector + offset, count, pcm, offset * OpticalDiscTransport.SectorBytes, token);
                offset += count;
            }

            RequireSameMedium(token);
            token.ThrowIfCancellationRequested();
            return new Outcome<ReadOnlyMemory<byte>>.Success(pcm);
        }
        catch (OpticalDiscException failure)
        {
            token.ThrowIfCancellationRequested();
            if (failure.Fault == OpticalDiscFault.ReadFailed)
            {
                try
                {
                    RequireSameMedium(token);
                }
                catch (OpticalDiscException verificationFailure)
                {
                    return VerifyFailure(verificationFailure);
                }
            }
            return VerifyFailure(failure);
        }
    }

    private void RequireSameMedium(CancellationToken token)
    {
        if (mediumChanged || transport.GetMediumGeneration(token) != mediumGeneration)
            throw new OpticalDiscException(OpticalDiscFault.Changed);
    }

    private Outcome<ReadOnlyMemory<byte>> VerifyFailure(OpticalDiscException failure)
    {
        if (failure.Fault is OpticalDiscFault.Changed or OpticalDiscFault.Unavailable)
        {
            mediumChanged = true;
            return new Outcome<ReadOnlyMemory<byte>>.Conflict("disc-source-changed", null);
        }
        return failure.ToOutcome<ReadOnlyMemory<byte>>();
    }
}

internal abstract class OpticalDiscTransport(SafeFileHandle handle) : IDisposable
{
    internal const int SectorBytes = 2352;
    internal const int MaxTransferSectors = 16;
    protected const int LeadOutTrack = 0xaa;
    protected const int DataTrack = 0x04;
    protected const int MmcCdReadFeature = 0x001e;
    protected const int MmcCdReadReplyBytes = 16;

    protected SafeFileHandle Handle { get; } = handle;

    internal abstract long GetMediumGeneration(CancellationToken token);
    internal abstract AudioDiscLayout ReadLayout(CancellationToken token);
    internal abstract void RequireMmcCdRead(CancellationToken token);
    internal abstract void ReadSectors(int firstSector, int count, byte[] pcm, int offset, CancellationToken token);

    public void Dispose() => Handle.Dispose();

    protected static void VerifyMmcCdRead(ReadOnlySpan<byte> reply)
    {
        // MMC/ATAPI drives deliver interleaved little-endian samples on both raw paths.
        // Legacy drives with an unspecified sample byte order cannot satisfy this PCM contract.
        if (reply.Length < MmcCdReadReplyBytes || BinaryPrimitives.ReadUInt32BigEndian(reply) < MmcCdReadReplyBytes - 4 ||
            BinaryPrimitives.ReadUInt16BigEndian(reply[8..]) != MmcCdReadFeature || reply[11] < 4)
            throw new OpticalDiscException(OpticalDiscFault.Unsupported);
    }

    protected static AudioDiscLayout ValidateLayout(ImmutableArray<AudioDiscTrack> tracks, int leadOut)
    {
        if (!tracks.Any(track => track.IsAudio))
            throw new OpticalDiscException(OpticalDiscFault.Unavailable);
        // A basic TOC cannot establish the audio-session lead-out on an enhanced or mixed-mode disc.
        if (tracks.Any(track => !track.IsAudio))
            throw new OpticalDiscException(OpticalDiscFault.Unsupported);

        try
        {
            return new AudioDiscLayout(tracks, leadOut);
        }
        catch (ArgumentException)
        {
            throw new OpticalDiscException(OpticalDiscFault.Unavailable);
        }
    }
}

internal enum OpticalDiscFault
{
    Unavailable,
    Denied,
    Changed,
    ReadFailed,
    Unsupported
}

internal sealed class OpticalDiscException(OpticalDiscFault fault) : IOException
{
    internal OpticalDiscFault Fault { get; } = fault;

    internal Outcome<T> ToOutcome<T>() => Fault switch
    {
        OpticalDiscFault.Denied => new Outcome<T>.DependencyFailure("disc-access-denied", false),
        OpticalDiscFault.Changed => new Outcome<T>.Conflict("disc-source-changed", null),
        OpticalDiscFault.ReadFailed => new Outcome<T>.DependencyFailure("disc-read-failed", true),
        OpticalDiscFault.Unsupported => new Outcome<T>.DependencyFailure("disc-reader-unsupported", false),
        _ => new Outcome<T>.DependencyFailure("disc-unavailable", true)
    };
}
