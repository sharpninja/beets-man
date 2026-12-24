using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace BeetsMan.Desktop.Adapters.PeerSync;

internal sealed partial class DirectPeerAudioDestination
{
    /// <summary>Opens an exclusive destination-volume object for optical publication.</summary>
    /// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc uses an unnamed Linux inode or a protected Windows file handle.</remarks>
    internal static ProtectedAudioCommit OpenProtectedCommit(string destination, string reservation)
    {
        var parentPath = Path.GetDirectoryName(destination)!;
        if (!string.Equals(Path.GetDirectoryName(reservation), parentPath,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ||
            !IsSafeRelativePath(Path.GetFileName(reservation)))
            throw new InvalidDataException("The protected publication reservation must be in the approved destination directory.");
        var target = Open(parentPath, Path.GetFileName(destination), createDirectories: false);
        try
        {
            var content = OperatingSystem.IsLinux()
                ? target.CreateUnnamedAudioFile()
                : target.CreateProtectedWindowsAudioFile(reservation);
            return new(target, content);
        }
        catch
        {
            target.Dispose();
            throw;
        }
    }

    /// <summary>Creates an unnamed regular file in the pinned target filesystem, without a path-based fallback.</summary>
    private FileStream CreateUnnamedAudioFile()
    {
        const int temporary = 0x410000;
        const int readWrite = 2;
        const uint filePermissions = 0x1B6;
        var descriptor = OpenAt(DirectoryFd, ".", temporary | readWrite | CloseOnExec, filePermissions);
        if (descriptor < 0)
        {
            if (Marshal.GetLastPInvokeError() is 21 or 22 or 38 or 95)
                throw new PlatformNotSupportedException("This destination cannot create a protected optical publication file.");
            throw NativeIo();
        }
        return OwnPublicationStream(new SafeFileHandle((IntPtr)descriptor, ownsHandle: true));
    }

    /// <summary>Creates a named file that denies other write and delete handles until it is renamed by its own handle.</summary>
    private FileStream CreateProtectedWindowsAudioFile(string reservation)
    {
        const uint createNew = 1;
        var handle = OpenWindows(reservation, GenericRead | GenericWrite | WindowsDelete, FileShare.Read, OpenReparsePoint,
            directory: false, createNew) ?? throw new DirectoryNotFoundException("The approved publication directory is unavailable.");
        return OwnPublicationStream(handle);
    }

    private static FileStream OwnPublicationStream(SafeFileHandle handle)
    {
        try { return new FileStream(handle, FileAccess.ReadWrite); }
        catch { handle.Dispose(); throw; }
    }

    /// <summary>Retains the verified object and pinned destination through the one native no-replace effect.</summary>
    internal sealed class ProtectedAudioCommit(DirectPeerAudioDestination target, FileStream content) : IDisposable
    {
        private bool committed;

        internal FileStream Content => content;

        internal string ReadIdentity() =>
            ReadAudioFileIdentity(content, expectedLinks: OperatingSystem.IsLinux() && !committed ? 0u : 1u).Identity;

        /// <summary>Commits via the held descriptor; existing destination entries are preserved by the operating system.</summary>
        internal bool TryCommitNoReplace()
        {
            if (committed)
                throw new InvalidOperationException("The protected optical file has already been committed.");
            if (OperatingSystem.IsLinux())
            {
                if (LinkAt(CurrentDirectory, DescriptorPath(content.SafeFileHandle), target.DirectoryFd, target.fileName, FollowSourceLink) != 0)
                {
                    if (Marshal.GetLastPInvokeError() == AlreadyExists)
                        return false;
                    if (Marshal.GetLastPInvokeError() is 18 or 38 or 95)
                        throw new PlatformNotSupportedException("This destination cannot commit a protected optical file.");
                    throw NativeIo();
                }
                committed = true;
                if (Sync(target.DirectoryFd) != 0)
                    throw NativeIo();
                return true;
            }

            committed = target.RenameWindowsHandleNoReplace(content.SafeFileHandle);
            return committed;
        }

        /// <inheritdoc />
        public void Dispose()
        {
            try
            {
                if (OperatingSystem.IsWindows() && !committed)
                {
                    const int fileDispositionInfo = 4;
                    byte deleteFile = 1;
                    _ = SetAudioFileDisposition(content.SafeFileHandle, fileDispositionInfo, ref deleteFile, 1);
                }
                content.Dispose();
            }
            finally { target.Dispose(); }
        }
    }

    /// <summary>Renames within the held source handle's directory by basename with replacement disabled.</summary>
    private bool RenameWindowsHandleNoReplace(SafeFileHandle source)
    {
        const int fileRenameInformation = 10;
        var rootOffset = (int)Marshal.OffsetOf<OpticalRenameInfo>(nameof(OpticalRenameInfo.Root));
        var sizeOffset = (int)Marshal.OffsetOf<OpticalRenameInfo>(nameof(OpticalRenameInfo.FilenameBytes));
        var nameOffset = (int)Marshal.OffsetOf<OpticalRenameInfo>(nameof(OpticalRenameInfo.FirstCharacter));
        var bytes = System.Text.Encoding.Unicode.GetBytes(fileName);
        var size = Marshal.SizeOf<OpticalRenameInfo>() + bytes.Length + sizeof(char);
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.WriteInt32(buffer, 0, 0);
            Marshal.WriteIntPtr(buffer, rootOffset, IntPtr.Zero);
            Marshal.WriteInt32(buffer, sizeOffset, bytes.Length);
            Marshal.Copy(bytes, 0, IntPtr.Add(buffer, nameOffset), bytes.Length);
            Marshal.WriteInt16(buffer, nameOffset + bytes.Length, 0);
            var status = NtSetOpticalFileInformation(source, out _, buffer, (uint)size, fileRenameInformation);
            if (status >= 0)
                return true;
            var error = OpticalDosError(status);
            if (error is ConflictPath or ExistingWindowsPath)
                return false;
            if (error is 1 or 50)
                throw new PlatformNotSupportedException("This destination cannot rename a protected optical file by its handle.");
            throw new IOException("Could not commit the protected optical handle.", new System.ComponentModel.Win32Exception((int)error));
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OpticalRenameInfo
    {
        internal uint Flags;
        internal IntPtr Root;
        internal uint FilenameBytes;
        internal ushort FirstCharacter;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct OpticalFileIoStatus
    {
        internal IntPtr Status;
        internal UIntPtr Information;
    }

    [DllImport("ntdll.dll", EntryPoint = "NtSetInformationFile", ExactSpelling = true)]
    private static extern int NtSetOpticalFileInformation(SafeFileHandle file, out OpticalFileIoStatus status,
        IntPtr information, uint size, int informationType);

    [DllImport("ntdll.dll", EntryPoint = "RtlNtStatusToDosError", ExactSpelling = true)]
    private static extern uint OpticalDosError(int status);
}
