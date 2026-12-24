using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MediaJobs;
using Microsoft.Win32.SafeHandles;

namespace BeetsMan.Desktop.Adapters.MediaJobs;

/// <summary>Reads local Linux optical drives through the kernel CDROM ioctl ABI.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc binds physical MMC CD-DA without a host or helper process.</remarks>
internal sealed class LinuxAudioDiscReader : IAudioDiscReader
{
    private const string SysBlock = "/sys/class/block";
    private const string DevicePrefix = "/dev/";

    public async ValueTask<ImmutableArray<AudioDiscDevice>> ListAsync(CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsLinux() || !Directory.Exists(SysBlock))
            return [];

        return await Task.Run(() =>
        {
            var devices = ImmutableArray.CreateBuilder<AudioDiscDevice>();
            foreach (var sysPath in Directory.EnumerateDirectories(SysBlock, "sr*").Order(StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var name = Path.GetFileName(sysPath);
                var path = DevicePrefix + name;
                if (IsDriveName(name) && File.Exists(path))
                    devices.Add(new AudioDiscDevice(path, $"CD drive ({name})"));
            }
            return devices.ToImmutable();
        }, cancellationToken).ConfigureAwait(false);
    }

    public ValueTask<Outcome<IAudioDiscSession>> OpenAsync(string deviceId, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsLinux())
            return ValueTask.FromResult(new OpticalDiscException(OpticalDiscFault.Unsupported).ToOutcome<IAudioDiscSession>());
        if (string.IsNullOrEmpty(deviceId) || !deviceId.StartsWith(DevicePrefix, StringComparison.Ordinal) ||
            !IsDriveName(deviceId[DevicePrefix.Length..]))
            return ValueTask.FromResult<Outcome<IAudioDiscSession>>(new Outcome<IAudioDiscSession>.Invalid([new ValidationIssue("disc-device-invalid", nameof(deviceId))]));

        return PhysicalAudioDiscSession.OpenAsync(() => LinuxTransport.Open(deviceId), cancellationToken);
    }

    private static bool IsDriveName(string name) =>
        name.StartsWith("sr", StringComparison.Ordinal) && name.Length > 2 && name.AsSpan(2).IndexOfAnyExceptInRange('0', '9') < 0;

    private sealed class LinuxTransport(SafeFileHandle handle) : OpticalDiscTransport(handle)
    {
        // Linux UAPI values for little-endian x86, x64 and ARM Linux.
        private const int ReadOnlyNonBlockingCloseOnExec = 0x80800;
        private const nuint ReadTocHeader = 0x5305;
        private const nuint ReadTocEntry = 0x5306;
        private const nuint ReadAudio = 0x530e;
        private const nuint DriveStatus = 0x5326;
        private const nuint SendPacket = 0x5393;
        private const nuint TimedMediaChange = 0x5396;
        private const int CurrentSlot = int.MaxValue;
        private const int DiscReady = 4;
        private const byte LogicalBlockAddress = 1;

        internal static LinuxTransport Open(string path)
        {
            if (!BitConverter.IsLittleEndian || RuntimeInformation.ProcessArchitecture is not
                (Architecture.X86 or Architecture.X64 or Architecture.Arm or Architecture.Arm64))
                throw new OpticalDiscException(OpticalDiscFault.Unsupported);

            var name = path[DevicePrefix.Length..];
            if (!Directory.Exists(Path.Combine(SysBlock, name)))
                throw new OpticalDiscException(OpticalDiscFault.Unavailable);

            var fd = OpenFile(path, ReadOnlyNonBlockingCloseOnExec);
            if (fd < 0)
                throw Error(OpticalDiscFault.Unavailable);
            return new LinuxTransport(new SafeFileHandle(fd, ownsHandle: true));
        }

        internal override long GetMediumGeneration(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var status = ScalarIoctl(Handle, DriveStatus, CurrentSlot);
            if (status < 0)
                throw Error(OpticalDiscFault.Unavailable);
            if (status != DiscReady)
                throw new OpticalDiscException(OpticalDiscFault.Unavailable);

            token.ThrowIfCancellationRequested();
            var change = new MediaChange(0, 0);
            if (MediaChangeIoctl(Handle, TimedMediaChange, ref change) < 0)
                throw Error(OpticalDiscFault.Unavailable);
            token.ThrowIfCancellationRequested();
            return change.LastChange;
        }

        internal override AudioDiscLayout ReadLayout(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var header = new byte[2];
            if (TocIoctl(Handle, ReadTocHeader, header) < 0)
                throw Error(OpticalDiscFault.Unavailable);

            var (first, last) = (header[0], header[1]);
            if (first == 0 || last > 99 || first > last)
                throw new OpticalDiscException(OpticalDiscFault.Unavailable);

            var tracks = ImmutableArray.CreateBuilder<AudioDiscTrack>(last - first + 1);
            var entry = new byte[12];
            for (var track = (int)first; track <= last; track++)
            {
                var sector = ReadTrackEntry(entry, track, token);
                // The Linux UAPI packs Adr in the low nibble on supported little-endian layouts.
                tracks.Add(new AudioDiscTrack(track, sector, ((entry[1] >> 4) & DataTrack) == 0));
            }
            var leadOut = ReadTrackEntry(entry, LeadOutTrack, token);
            return ValidateLayout(tracks.MoveToImmutable(), leadOut);
        }

        internal override void RequireMmcCdRead(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var reply = new byte[MmcCdReadReplyBytes];
            var pinned = GCHandle.Alloc(reply, GCHandleType.Pinned);
            try
            {
                // MMC GET CONFIGURATION, one feature (CD Read), data direction from device.
                var request = new GenericPacket([0x46, 0x02, 0, MmcCdReadFeature, 0, 0, 0, 0, MmcCdReadReplyBytes, 0, 0, 0],
                    pinned.AddrOfPinnedObject(), (uint)reply.Length);
                if (PacketIoctl(Handle, SendPacket, ref request) < 0)
                    throw Error(OpticalDiscFault.Unsupported);
                if (request.Status != 0)
                    throw new OpticalDiscException(OpticalDiscFault.Unsupported);
                VerifyMmcCdRead(reply);
            }
            finally
            {
                pinned.Free();
            }
        }

        internal override void ReadSectors(int firstSector, int count, byte[] pcm, int offset, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var pinned = GCHandle.Alloc(pcm, GCHandleType.Pinned);
            try
            {
                var request = new AudioRead(firstSector, LogicalBlockAddress, count, pinned.AddrOfPinnedObject() + offset);
                if (AudioIoctl(Handle, ReadAudio, ref request) < 0)
                {
                    token.ThrowIfCancellationRequested();
                    throw Error(OpticalDiscFault.ReadFailed);
                }
            }
            finally
            {
                pinned.Free();
            }
        }

        private int ReadTrackEntry(byte[] entry, int track, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Array.Clear(entry);
            entry[0] = (byte)track;
            entry[2] = LogicalBlockAddress;
            if (TocIoctl(Handle, ReadTocEntry, entry) < 0)
                throw Error(OpticalDiscFault.Unavailable);
            if (entry[0] != track || entry[2] != LogicalBlockAddress)
                throw new OpticalDiscException(OpticalDiscFault.Unavailable);
            return BinaryPrimitives.ReadInt32LittleEndian(entry.AsSpan(4));
        }

        private static OpticalDiscException Error(OpticalDiscFault otherwise) => new(Marshal.GetLastPInvokeError() switch
        {
            1 or 13 => OpticalDiscFault.Denied,      // EPERM, EACCES
            2 or 6 or 19 or 123 => OpticalDiscFault.Unavailable, // ENOENT, ENXIO, ENODEV, ENOMEDIUM
            25 or 38 or 95 => OpticalDiscFault.Unsupported,     // ENOTTY, ENOSYS, EOPNOTSUPP
            _ => otherwise
        });

        [StructLayout(LayoutKind.Sequential)]
        private struct MediaChange(long lastChange, ulong flags)
        {
            public long LastChange = lastChange;
            public ulong Flags = flags;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct AudioRead(int sector, byte addressFormat, int frames, nint buffer)
        {
            public int Sector = sector;
            public byte AddressFormat = addressFormat;
            public int Frames = frames;
            public nint Buffer = buffer;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct GenericPacket(byte[] command, nint buffer, uint bufferLength)
        {
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 12)]
            public byte[] Command = command;
            public nint Buffer = buffer;
            public uint BufferLength = bufferLength;
            public int Status = 0;
            public nint Sense = 0;
            public byte DataDirection = 2;
            public int Quiet = 1;
            public int Timeout = 0;
            public nint Reserved = 0;
        }

        [DllImport("libc", EntryPoint = "open", SetLastError = true)]
        private static extern int OpenFile([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

        [DllImport("libc", EntryPoint = "ioctl", SetLastError = true)]
        private static extern int ScalarIoctl(SafeFileHandle fd, nuint request, nuint value);

        [DllImport("libc", EntryPoint = "ioctl", SetLastError = true)]
        private static extern int TocIoctl(SafeFileHandle fd, nuint request, [In, Out] byte[] structure);

        [DllImport("libc", EntryPoint = "ioctl", SetLastError = true)]
        private static extern int MediaChangeIoctl(SafeFileHandle fd, nuint request, ref MediaChange structure);

        [DllImport("libc", EntryPoint = "ioctl", SetLastError = true)]
        private static extern int PacketIoctl(SafeFileHandle fd, nuint request, ref GenericPacket structure);

        [DllImport("libc", EntryPoint = "ioctl", SetLastError = true)]
        private static extern int AudioIoctl(SafeFileHandle fd, nuint request, ref AudioRead structure);
    }
}
