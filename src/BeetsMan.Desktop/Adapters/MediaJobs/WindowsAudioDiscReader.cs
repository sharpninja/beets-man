using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MediaJobs;
using Microsoft.Win32.SafeHandles;

namespace BeetsMan.Desktop.Adapters.MediaJobs;

/// <summary>Reads drive-letter Windows optical devices with the Windows CD-ROM class driver.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc binds cancellable CD-DA reads to the selected drive.</remarks>
internal sealed class WindowsAudioDiscReader : IAudioDiscReader
{
    public async ValueTask<ImmutableArray<AudioDiscDevice>> ListAsync(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
            return [];

        return await Task.Run(() =>
        {
            var devices = ImmutableArray.CreateBuilder<AudioDiscDevice>();
            foreach (var drive in DriveInfo.GetDrives())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (drive.DriveType == DriveType.CDRom)
                {
                    var id = drive.Name[..2];
                    devices.Add(new AudioDiscDevice(id, $"CD drive ({id})"));
                }
            }
            return devices.ToImmutable();
        }, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask<Outcome<IAudioDiscSession>> OpenAsync(string deviceId, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
            return ValueTask.FromResult(new OpticalDiscException(OpticalDiscFault.Unsupported).ToOutcome<IAudioDiscSession>());
        if (string.IsNullOrEmpty(deviceId) || deviceId.Length != 2 || !char.IsAsciiLetter(deviceId[0]) || deviceId[1] != ':')
            return ValueTask.FromResult<Outcome<IAudioDiscSession>>(new Outcome<IAudioDiscSession>.Invalid([new ValidationIssue("disc-device-invalid", nameof(deviceId))]));

        return PhysicalAudioDiscSession.OpenAsync(() => WindowsTransport.Open(deviceId), cancellationToken);
    }

    private sealed class WindowsTransport(SafeFileHandle handle) : OpticalDiscTransport(handle)
    {
        private const uint GenericRead = 0x80000000;
        private const uint ShareReadAndWrite = 3;
        private const uint OpenExisting = 3;
        private const uint Overlapped = 0x40000000;

        // CTL_CODE values from the WDK's ntddstor.h and ntddcdrm.h.
        private const uint StorageCheckVerify = 0x002d4800;
        private const uint CdromReadTocEx = 0x00024054;
        private const uint CdromGetConfiguration = 0x00024058;
        private const uint CdromRawRead = 0x0002403e;
        private const int CompactDiscDigitalAudio = 2;
        private const int CookedSectorBytes = 2048;
        private const int IoPending = 997;
        private const int TocHeaderBytes = 4;
        private const int TrackDataBytes = 8;

        internal static WindowsTransport Open(string deviceId)
        {
            if (new DriveInfo(deviceId).DriveType != DriveType.CDRom)
                throw new OpticalDiscException(OpticalDiscFault.Unavailable);

            var device = CreateFile($@"\\.\{deviceId}", GenericRead, ShareReadAndWrite, 0, OpenExisting, Overlapped, 0);
            if (device.IsInvalid)
            {
                var error = Marshal.GetLastPInvokeError();
                device.Dispose();
                throw Error(error, OpticalDiscFault.Unavailable);
            }
            return new WindowsTransport(device);
        }

        internal override long GetMediumGeneration(CancellationToken token)
        {
            var generation = new byte[sizeof(uint)];
            if (Control(StorageCheckVerify, [], generation, 0, generation.Length, OpticalDiscFault.Unavailable, token) != generation.Length)
                throw new OpticalDiscException(OpticalDiscFault.Unsupported);
            return BinaryPrimitives.ReadUInt32LittleEndian(generation);
        }

        internal override AudioDiscLayout ReadLayout(CancellationToken token)
        {
            // READ_TOC_EX format 0, MSF = 0, starting track 0 requests the full LBA TOC.
            var toc = new byte[TocHeaderBytes + 100 * TrackDataBytes];
            var received = Control(CdromReadTocEx, new byte[4], toc, 0, toc.Length, OpticalDiscFault.Unavailable, token);
            if (received < TocHeaderBytes)
                throw new OpticalDiscException(OpticalDiscFault.Unavailable);

            var tocLength = BinaryPrimitives.ReadUInt16BigEndian(toc) + 2;
            var (first, last) = (toc[2], toc[3]);
            if (first == 0 || first > last || last > 99 || tocLength > received ||
                tocLength != TocHeaderBytes + (last - first + 2) * TrackDataBytes)
                throw new OpticalDiscException(OpticalDiscFault.Unavailable);

            var tracks = ImmutableArray.CreateBuilder<AudioDiscTrack>(last - first + 1);
            for (var track = (int)first; track <= last; track++)
            {
                var data = toc.AsSpan(TocHeaderBytes + (track - first) * TrackDataBytes, TrackDataBytes);
                var sector = ReadTrackEntry(data, track);
                tracks.Add(new AudioDiscTrack(track, sector, (data[1] & DataTrack) == 0));
            }
            var leadOut = ReadTrackEntry(toc.AsSpan(tocLength - TrackDataBytes, TrackDataBytes), LeadOutTrack);
            return ValidateLayout(tracks.MoveToImmutable(), leadOut);
        }

        internal override void RequireMmcCdRead(CancellationToken token)
        {
            // GET_CONFIGURATION_IOCTL_INPUT contains two native pointer-sized reserved fields.
            var input = new byte[2 * sizeof(uint) + 2 * IntPtr.Size];
            BinaryPrimitives.WriteUInt32LittleEndian(input, MmcCdReadFeature);
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(sizeof(uint)), 2); // REQUEST_TYPE_ONE
            var reply = new byte[MmcCdReadReplyBytes];
            var received = Control(CdromGetConfiguration, input, reply, 0, reply.Length, OpticalDiscFault.Unsupported, token);
            VerifyMmcCdRead(reply.AsSpan(0, received));
        }

        internal override void ReadSectors(int firstSector, int count, byte[] pcm, int offset, CancellationToken token)
        {
            var input = new byte[sizeof(long) + 2 * sizeof(uint)];
            BinaryPrimitives.WriteInt64LittleEndian(input, (long)firstSector * CookedSectorBytes);
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(sizeof(long)), (uint)count);
            BinaryPrimitives.WriteUInt32LittleEndian(input.AsSpan(sizeof(long) + sizeof(uint)), CompactDiscDigitalAudio);

            var length = count * SectorBytes;
            if (Control(CdromRawRead, input, pcm, offset, length, OpticalDiscFault.ReadFailed, token) != length)
                throw new OpticalDiscException(OpticalDiscFault.ReadFailed);
        }

        private static int ReadTrackEntry(ReadOnlySpan<byte> entry, int track)
        {
            if (entry[2] != track)
                throw new OpticalDiscException(OpticalDiscFault.Unavailable);
            return BinaryPrimitives.ReadInt32BigEndian(entry[4..]);
        }

        private int Control(uint controlCode, byte[] input, byte[] output, int outputOffset, int outputLength,
            OpticalDiscFault failure, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            using var completion = new EventWaitHandle(false, EventResetMode.ManualReset);
            var request = Marshal.AllocHGlobal(Marshal.SizeOf<OverlappedState>());
            GCHandle pinnedInput = default;
            GCHandle pinnedOutput = default;
            try
            {
                if (input.Length > 0)
                    pinnedInput = GCHandle.Alloc(input, GCHandleType.Pinned);
                pinnedOutput = GCHandle.Alloc(output, GCHandleType.Pinned);
                Marshal.StructureToPtr(new OverlappedState(completion.SafeWaitHandle.DangerousGetHandle()), request, fDeleteOld: false);

                var inputAddress = pinnedInput.IsAllocated ? pinnedInput.AddrOfPinnedObject() : 0;
                if (!DeviceIoControl(Handle, controlCode, inputAddress, (uint)input.Length,
                    pinnedOutput.AddrOfPinnedObject() + outputOffset, (uint)outputLength, out var transferred, request))
                {
                    var error = Marshal.GetLastPInvokeError();
                    if (error != IoPending)
                        throw Error(error, failure);

                    // Cancel the specific pending IRP. Wait for native completion before releasing either buffer or OVERLAPPED.
                    using var registration = token.UnsafeRegister(static state =>
                    {
                        var (device, operation) = ((SafeFileHandle, nint))state!;
                        _ = CancelIoEx(device, operation);
                    }, (Handle, request));
                    if (!GetOverlappedResult(Handle, request, out transferred, wait: true))
                    {
                        error = Marshal.GetLastPInvokeError();
                        token.ThrowIfCancellationRequested();
                        throw Error(error, failure);
                    }
                }

                token.ThrowIfCancellationRequested();
                if (transferred > outputLength)
                    throw new OpticalDiscException(failure);
                return (int)transferred;
            }
            finally
            {
                if (pinnedInput.IsAllocated)
                    pinnedInput.Free();
                if (pinnedOutput.IsAllocated)
                    pinnedOutput.Free();
                Marshal.FreeHGlobal(request);
            }
        }

        private static OpticalDiscException Error(int error, OpticalDiscFault otherwise) => new(error switch
        {
            5 => OpticalDiscFault.Denied, // ERROR_ACCESS_DENIED
            1110 => OpticalDiscFault.Changed, // ERROR_MEDIA_CHANGED
            2 or 3 or 15 or 21 or 32 or 55 or 1112 or 1167 => OpticalDiscFault.Unavailable,
            1 or 50 => OpticalDiscFault.Unsupported, // ERROR_INVALID_FUNCTION, ERROR_NOT_SUPPORTED
            _ => otherwise
        });

        [StructLayout(LayoutKind.Sequential)]
        private struct OverlappedState(nint completion)
        {
            public nuint Internal = 0;
            public nuint InternalHigh = 0;
            public uint Offset = 0;
            public uint OffsetHigh = 0;
            public nint Event = completion;
        }

        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
        private static extern SafeFileHandle CreateFile(string path, uint desiredAccess, uint shareMode,
            nint securityAttributes, uint creationDisposition, uint flags, nint template);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DeviceIoControl(SafeFileHandle device, uint controlCode, nint input,
            uint inputLength, nint output, uint outputLength, out uint transferred, nint overlapped);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetOverlappedResult(SafeFileHandle device, nint overlapped, out uint transferred,
            [MarshalAs(UnmanagedType.Bool)] bool wait);

        [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CancelIoEx(SafeFileHandle device, nint overlapped);
    }
}
