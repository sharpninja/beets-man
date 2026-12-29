using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace BeetsMan.Desktop.Adapters.PeerSync;

internal sealed partial class DirectPeerAudioDestination
{
    private const uint WindowsDelete = 0x00010000;
    private const uint RenameNoReplace = 1;
    private const int ConflictPath = 80;
    private const int ExistingWindowsPath = 183;

    /// <summary>Opens the private operation-specific quarantine with the same no-follow directory walk as replica media.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation attributes captured bytes to one library, catalog, and operation through restart.</remarks>
    internal static DirectPeerAudioDestination OpenDeletionQuarantine(string root, Guid library, Guid catalog, Guid operation, bool create)
    {
        var destination = new DirectPeerAudioDestination(root, $"{StagingDirectory}/delete-{library:N}-{catalog:N}-{operation:N}.quarantine",
            create, privateStage: true);
        try
        {
            if (OperatingSystem.IsLinux())
            {
                const int emptyPath = 0x1000;
                const uint ownerAndMode = 0x0A;
                if (Statx(destination.DirectoryFd, string.Empty, emptyPath, ownerAndMode, out var attributes) != 0)
                    throw NativeIo();
                if ((attributes.Mask & ownerAndMode) != ownerAndMode || attributes.Owner != EffectiveUser() || (attributes.Mode & 0x003F) != 0)
                    throw new InvalidDataException("The audio deletion quarantine is not private to the current user.");
            }
            return destination;
        }
        catch { destination.Dispose(); throw; }
    }

    /// <summary>Moves only a same-volume directory entry and refuses to overwrite either a quarantined or restored file.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-local-review retains competing content if an external file replacement wins the race.</remarks>
    /// <remarks>2026-12-29: Pass deep Windows quarantine paths to the no-replace move for FR-LIBRARYREPLICA-001#ac-native-pending-track.</remarks>
    internal bool TryMoveAudioEntryTo(DirectPeerAudioDestination destination)
    {
        if (OperatingSystem.IsLinux())
        {
            if (RenameAt2(DirectoryFd, fileName, destination.DirectoryFd, destination.fileName, RenameNoReplace) != 0)
                return Marshal.GetLastPInvokeError() is Missing or AlreadyExists ? false : throw NativeIo();
            if (Sync(DirectoryFd) != 0 || Sync(destination.DirectoryFd) != 0)
                throw NativeIo();
            return true;
        }
        if (MoveFileWithoutReplace(WindowsFileApiPath(LocalPath), WindowsFileApiPath(destination.LocalPath), flags: 8))
            return true;
        return Marshal.GetLastPInvokeError() is 2 or 3 or ConflictPath or ExistingWindowsPath ? false : throw NativeIo();
    }

    /// <summary>Checks whether the reopened source still names the previously pinned parent directory.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-local-review refuses an ancestor moved or replaced during catalog verification.</remarks>
    internal bool SameAudioParent(DirectPeerAudioDestination candidate)
    {
        if (OperatingSystem.IsWindows())
            return string.Equals(parent, candidate.parent, StringComparison.OrdinalIgnoreCase);
        const int emptyPath = 0x1000;
        const uint inode = 0x100;
        if (Statx(DirectoryFd, string.Empty, emptyPath, inode, out var first) != 0 ||
            Statx(candidate.DirectoryFd, string.Empty, emptyPath, inode, out var second) != 0)
            throw NativeIo();
        return (first.Mask & inode) != 0 && (second.Mask & inode) != 0 && first.Inode == second.Inode &&
            first.DeviceMajor == second.DeviceMajor && first.DeviceMinor == second.DeviceMinor;
    }

    /// <summary>Opens a regular quarantined file on Windows with DELETE access and denies competing write and rename handles.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-local-review keeps Windows hash verification and deletion on the same pinned handle.</remarks>
    internal FileStream? OpenQuarantinedAudioForDeletion()
    {
        if (!OperatingSystem.IsWindows())
            return OpenExisting();
        var handle = OpenWindows(LocalPath, GenericRead | WindowsDelete, FileShare.Read, OpenReparsePoint, directory: false);
        if (handle is null)
            return null;
        try { return new FileStream(handle, FileAccess.Read); }
        catch { handle.Dispose(); throw; }
    }

    /// <summary>Removes a previously pinned and verified private quarantine entry and flushes its directory on Linux.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-durable-reconciliation distinguishes missing evidence from an observed operation-owned removal.</remarks>
    internal bool PurgeVerifiedQuarantinedAudio(FileStream verified, (string Identity, long ModifiedSeconds, uint ModifiedFraction) expectedIdentity)
    {
        if (OperatingSystem.IsLinux())
        {
            using var current = OpenExisting();
            if (current is null || ReadOwnedAudioFileIdentity(current) != expectedIdentity || ReadOwnedAudioFileIdentity(verified) != expectedIdentity)
                return false;
            if (UnlinkAt(DirectoryFd, fileName, 0) != 0)
                return Marshal.GetLastPInvokeError() == Missing ? false : throw NativeIo();
            if (Sync(DirectoryFd) != 0)
                throw NativeIo();
            return true;
        }
        if (ReadOwnedAudioFileIdentity(verified) != expectedIdentity)
            return false;
        const int fileDispositionInfo = 4;
        byte deleteFile = 1;
        if (!SetAudioFileDisposition(verified.SafeFileHandle, fileDispositionInfo, ref deleteFile, 1))
            throw NativeIo();
        return true;
    }

    /// <summary>Reads stable birth identity and modification evidence from the exact regular handle.</summary>
    /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-local-review refuses same-byte replacement files and multiply linked entries.</remarks>
    internal static (string Identity, long ModifiedSeconds, uint ModifiedFraction) ReadOwnedAudioFileIdentity(FileStream file) =>
        ReadAudioFileIdentity(file, expectedLinks: 1);

    /// <summary>Identifies either an ordinary single-link file or an unnamed protected optical candidate.</summary>
    private static (string Identity, long ModifiedSeconds, uint ModifiedFraction) ReadAudioFileIdentity(FileStream file, uint expectedLinks)
    {
        if (OperatingSystem.IsLinux())
        {
            const int emptyPath = 0x1000;
            const uint identityFields = 0x0944;
            if (Statx(file.SafeFileHandle.DangerousGetHandle().ToInt32(), string.Empty, emptyPath, identityFields, out var data) != 0)
                throw NativeIo();
            if ((data.Mask & identityFields) != identityFields || data.Inode == 0)
                throw new PlatformNotSupportedException("The audio filesystem does not report a stable file birth identity.");
            if (data.Links != expectedLinks)
                throw new InvalidDataException("The reviewed audio file is shared through another hard link.");
            return (string.Create(CultureInfo.InvariantCulture, $"linux:{data.DeviceMajor:X8}:{data.DeviceMinor:X8}:{data.Inode:X16}:{data.BirthSeconds:X16}:{data.BirthNanoseconds:X8}"),
                data.WriteSeconds, data.WriteNanoseconds);
        }
        if (!GetAudioFileInformation(file.SafeFileHandle, out var info))
            throw NativeIo();
        if ((info.IndexHigh | info.IndexLow) == 0 || (info.CreationHigh | info.CreationLow) == 0)
            throw new PlatformNotSupportedException("The audio filesystem does not report a stable file birth identity.");
        if (info.Links != expectedLinks)
            throw new InvalidDataException("The reviewed audio file is shared through another hard link.");
        return (string.Create(CultureInfo.InvariantCulture,
            $"win:{info.Volume:X8}:{info.IndexHigh:X8}{info.IndexLow:X8}:{info.CreationHigh:X8}{info.CreationLow:X8}"),
            ((long)info.WriteHigh << 32) | info.WriteLow, 0);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowsAudioFileInformation
    {
        public uint Attributes;
        public uint CreationLow;
        public uint CreationHigh;
        public uint AccessLow;
        public uint AccessHigh;
        public uint WriteLow;
        public uint WriteHigh;
        public uint Volume;
        public uint SizeHigh;
        public uint SizeLow;
        public uint Links;
        public uint IndexHigh;
        public uint IndexLow;
    }

    [DllImport("libc", EntryPoint = "renameat2", ExactSpelling = true, SetLastError = true)]
    private static extern int RenameAt2(int sourceDirectory, [MarshalAs(UnmanagedType.LPUTF8Str)] string source, int destinationDirectory,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string destination, uint flags);

    [DllImport("libc", EntryPoint = "unlinkat", ExactSpelling = true, SetLastError = true)]
    private static extern int UnlinkAt(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "geteuid", ExactSpelling = true)]
    private static extern uint EffectiveUser();

    [DllImport("kernel32.dll", EntryPoint = "MoveFileExW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileWithoutReplace(string source, string destination, uint flags);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandle", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetAudioFileInformation(SafeFileHandle file, out WindowsAudioFileInformation information);

    [DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetAudioFileDisposition(SafeFileHandle file, int informationType, ref byte information, uint size);
}
