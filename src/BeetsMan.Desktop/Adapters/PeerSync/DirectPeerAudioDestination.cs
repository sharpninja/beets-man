using System.ComponentModel;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using BeetsMan.Desktop.Application.PeerSync;
using Microsoft.Win32.SafeHandles;

namespace BeetsMan.Desktop.Adapters.PeerSync;

/// <summary>Pins the approved destination's directory chain and publishes verified bytes without replacing a file.</summary>
/// <remarks>2026-11-30: Reject symlinks and reparse points and preserve the staging original for FR-PEERSYNC-001#ac-missing-audio.</remarks>
/// <remarks>2026-11-30: Keep resumable request bytes under the approved root for FR-PEERSYNC-001#ac-missing-audio.</remarks>
internal sealed class DirectPeerAudioDestination : IDisposable
{
    private const string StagingDirectory = ".beetsman-peer";
    private const uint ReadAttributes = 0x80;
    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint OpenExistingDisposition = 3;
    private const uint OpenAlwaysDisposition = 4;
    private const uint DirectoryAttribute = 0x10;
    private const uint ReparseAttribute = 0x400;
    private const uint DirectoryFlags = 0x02200000;
    private const uint OpenReparsePoint = 0x00200000;
    private const int NoFollow = 0x20000;
    private const int DirectoryOnly = 0x10000;
    private const int CloseOnExec = 0x80000;
    private const int NonBlocking = 0x800;
    private const int FollowSourceLink = 0x400;
    private const int CurrentDirectory = -100;
    private const int AlreadyExists = 17;
    private const int Missing = 2;
    private readonly List<SafeFileHandle> directories = [];
    private readonly string fileName;
    private string parent;

    private DirectPeerAudioDestination(string root, string relative, bool createDirectories, bool privateStage = false)
    {
        if (!Path.IsPathFullyQualified(root) || !privateStage && !IsSafeRelativePath(relative))
            throw new InvalidDataException("Invalid approved audio destination.");
        var pathRoot = Path.GetPathRoot(Path.GetFullPath(root))!;
        var parts = Path.GetFullPath(root)[pathRoot.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        var target = relative.Split('/');
        fileName = target[^1];
        parent = pathRoot;
        try
        {
            AddDirectory(pathRoot, allowCreate: false);
            foreach (var part in parts)
                AddDirectory(part, allowCreate: false);
            foreach (var part in target.AsSpan(0, target.Length - 1))
                AddDirectory(part, createDirectories, privateStage ? 0x1C0u : 0x1EDu);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>Opens an existing approved root and walks the portable relative path without following links.</summary>
    internal static DirectPeerAudioDestination Open(string root, string relative, bool createDirectories) => new(root, relative, createDirectories);

    /// <summary>Pins the request's private staging directory on the approved volume.</summary>
    /// <remarks>2026-11-30: A stable per-request name allows restart for FR-PEERSYNC-001#ac-missing-audio.</remarks>
    internal static DirectPeerAudioDestination OpenStaging(string root, Guid agreement, Guid transfer) =>
        new(root, $"{StagingDirectory}/{agreement:N}-{transfer:N}.part", createDirectories: true, privateStage: true);

    /// <summary>Opens a private seekable staging file while excluding concurrent writers and following no symbolic links.</summary>
    /// <remarks>2026-11-30: Preserve verified ranges and reject directory or link replacement for FR-PEERSYNC-001#ac-missing-audio.</remarks>
    internal FileStream OpenStagingStream()
    {
        SafeFileHandle handle;
        if (OperatingSystem.IsLinux())
        {
            const int readWrite = 2;
            const int create = 0x40;
            const int exclusiveNonBlocking = 6;
            var fd = OpenAt(DirectoryFd, fileName, NoFollow | CloseOnExec | NonBlocking | readWrite | create, 0x180);
            if (fd < 0)
                throw Marshal.GetLastPInvokeError() is 21 or 40 ? new InvalidDataException("The audio stage is not a regular file.") : NativeIo();
            handle = new(fd, ownsHandle: true);
            if (LockFile(fd, exclusiveNonBlocking) != 0)
            {
                var failure = NativeIo();
                handle.Dispose();
                throw failure;
            }
        }
        else
            handle = OpenWindows(LocalPath, GenericRead | GenericWrite, FileShare.None, OpenReparsePoint, directory: false, OpenAlwaysDisposition)
                ?? throw new IOException("Cannot open the private audio staging file.");

        try
        {
            var file = new FileStream(handle, FileAccess.ReadWrite);
            if (file.CanSeek)
                return file;
            file.Dispose();
            throw new InvalidDataException("The audio stage is not a seekable file.");
        }
        catch { handle.Dispose(); throw; }
    }

    /// <summary>Gets the verified file's local playback path while the directory chain remains pinned.</summary>
    internal string LocalPath => Path.Combine(parent, fileName);

    /// <summary>Returns the exact existing file identity and separates a missing file from different local content.</summary>
    internal DirectPeerAudioStatus CheckExisting(DirectPeerAudioContent content)
    {
        using var existing = OpenExisting();
        return existing is null ? DirectPeerAudioStatus.Staging : Matches(existing, content) ? DirectPeerAudioStatus.Existing :
            DirectPeerAudioStatus.DestinationConflict;
    }

    /// <summary>Checks that a previously published file still exists as a seekable file of the recorded length.</summary>
    /// <remarks>2026-11-30: Keep grid availability reads inexpensive for FR-PEERSYNC-001#ac-missing-audio. Playback verifies the full digest.</remarks>
    internal bool HasExpectedLength(long length)
    {
        using var file = OpenExisting();
        return file is { CanSeek: true } && file.Length == length;
    }

    /// <summary>Links a verified private copy into the destination without exchanging it for existing bytes.</summary>
    internal DirectPeerAudioStatus Publish(FileStream staging, DirectPeerAudioContent content)
    {
        var existing = CheckExisting(content);
        if (existing != DirectPeerAudioStatus.Staging)
            return existing;
        if (!Matches(staging, content))
            throw new InvalidDataException("The staged audio no longer matches its verified content.");

        var scratchName = $".beetsman-{Guid.NewGuid():N}.part";
        var scratch = Path.Combine(WorkingParent, scratchName);
        var created = false;
        try
        {
            using (var copy = new FileStream(scratch, FileMode.CreateNew, FileAccess.ReadWrite,
                OperatingSystem.IsWindows() ? FileShare.Read : FileShare.None))
            {
                created = true;
                staging.Position = 0;
                staging.CopyTo(copy);
                copy.Flush(flushToDisk: true);
                if (!Matches(copy, content))
                    throw new InvalidDataException("The publication copy differs from the verified audio.");
                if (OperatingSystem.IsLinux())
                {
                    if (LinkAt(CurrentDirectory, DescriptorPath(copy.SafeFileHandle), DirectoryFd, fileName, FollowSourceLink) == 0)
                    {
                        if (Sync(DirectoryFd) != 0)
                            throw NativeIo();
                        return DirectPeerAudioStatus.Available;
                    }
                    if (Marshal.GetLastPInvokeError() != AlreadyExists)
                        throw NativeIo();
                }
                else
                {
                    if (CreateHardLink(LocalPath, scratch, IntPtr.Zero))
                        return DirectPeerAudioStatus.Available;
                    if (Marshal.GetLastPInvokeError() is not (80 or 183))
                        throw NativeIo();
                }
            }
            var collision = CheckExisting(content);
            return collision != DirectPeerAudioStatus.Staging ? collision : throw new IOException("The audio destination changed during publication.");
        }
        finally
        {
            if (created)
                File.Delete(scratch);
        }
    }

    /// <summary>Allows only portable path components that have the same names on Windows and Linux.</summary>
    internal static bool IsSafeRelativePath(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return false;
        var parts = path.Split('/');
        return !parts[0].Equals(StagingDirectory, StringComparison.OrdinalIgnoreCase) && parts.All(part =>
            part.Length > 0 && part[^1] is not ('.' or ' ') && part.IndexOfAny(['\\', ':', '<', '>', '"', '|', '?', '*']) < 0 &&
            !part.Any(char.IsControl) && !IsDeviceName(part));
    }

    private static bool IsDeviceName(string part)
    {
        var separator = part.IndexOf('.', StringComparison.Ordinal);
        var stem = (separator < 0 ? part : part[..separator]).TrimEnd().ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" || stem.Length == 4 &&
            stem[3] is >= '0' and <= '9' or '¹' or '²' or '³' &&
            (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal));
    }

    private int DirectoryFd => directories.Count == 0 ? CurrentDirectory : directories[^1].DangerousGetHandle().ToInt32();
    private string WorkingParent => OperatingSystem.IsLinux() ? DescriptorPath(directories[^1]) : parent;
    private static string DescriptorPath(SafeFileHandle handle) => "/proc/self/fd/" + handle.DangerousGetHandle().ToInt32().ToString(CultureInfo.InvariantCulture);

    private void AddDirectory(string name, bool allowCreate, uint mode = 0x1ED)
    {
        var full = Path.Combine(parent, name);
        if (OperatingSystem.IsLinux())
        {
            var fd = OpenAt(DirectoryFd, name, DirectoryOnly | NoFollow | CloseOnExec, 0);
            if (fd < 0 && Marshal.GetLastPInvokeError() == Missing && allowCreate)
            {
                if (MakeDirectoryAt(DirectoryFd, name, mode) != 0 && Marshal.GetLastPInvokeError() != AlreadyExists)
                    throw NativeIo();
                fd = OpenAt(DirectoryFd, name, DirectoryOnly | NoFollow | CloseOnExec, 0);
            }
            if (fd < 0)
                throw Marshal.GetLastPInvokeError() switch
                {
                    Missing => new DirectoryNotFoundException("The approved audio directory does not exist."),
                    20 or 40 => new InvalidDataException("An audio destination ancestor is not a regular directory."),
                    _ => NativeIo()
                };
            directories.Add(new SafeFileHandle((IntPtr)fd, ownsHandle: true));
        }
        else if (OperatingSystem.IsWindows())
        {
            var handle = OpenWindows(full, ReadAttributes, FileShare.ReadWrite, DirectoryFlags, directory: true);
            if (handle is null && allowCreate)
            {
                Directory.CreateDirectory(full);
                handle = OpenWindows(full, ReadAttributes, FileShare.ReadWrite, DirectoryFlags, directory: true);
            }
            directories.Add(handle ?? throw new DirectoryNotFoundException("The approved audio directory does not exist."));
        }
        else
            throw new IOException("The current platform does not support verified audio publication.");
        parent = full;
    }

    private FileStream? OpenExisting()
    {
        SafeFileHandle? handle;
        if (OperatingSystem.IsLinux())
        {
            var fd = OpenAt(DirectoryFd, fileName, NoFollow | CloseOnExec | NonBlocking, 0);
            if (fd < 0)
            {
                var error = Marshal.GetLastPInvokeError();
                if (error == Missing)
                    return null;
                throw error == 40 ? new InvalidDataException("Audio destination is a symbolic link.") : NativeIo();
            }
            handle = new SafeFileHandle((IntPtr)fd, ownsHandle: true);
        }
        else
            handle = OpenWindows(LocalPath, GenericRead, FileShare.Read, OpenReparsePoint, directory: false);
        if (handle is null)
            return null;
        try { return new FileStream(handle, FileAccess.Read); }
        catch { handle.Dispose(); throw; }
    }

    private static SafeFileHandle? OpenWindows(string path, uint access, FileShare share, uint flags, bool directory,
        uint disposition = OpenExistingDisposition)
    {
        var handle = CreateFile(path, access, share, IntPtr.Zero, disposition, flags, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            return error is 2 or 3 ? null : throw new IOException("Cannot open the approved audio path.", new Win32Exception(error));
        }
        if (GetAttributes(handle, 9, out var data, 8) && (data.Attributes & ReparseAttribute) == 0 &&
            ((data.Attributes & DirectoryAttribute) != 0) == directory)
            return handle;
        handle.Dispose();
        throw new InvalidDataException("The approved audio path has a reparse point or the wrong file type.");
    }

    private static bool Matches(FileStream file, DirectPeerAudioContent content)
    {
        if (!file.CanSeek)
            throw new InvalidDataException("The audio path is not a seekable file.");
        if (file.Length != content.Length)
            return false;
        file.Position = 0;
        return Convert.ToHexString(SHA256.HashData(file)).Equals(content.Digest, StringComparison.Ordinal);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        foreach (var handle in directories)
            handle.Dispose();
        directories.Clear();
    }

    private static IOException NativeIo() => new("The audio destination operation failed.", new Win32Exception(Marshal.GetLastPInvokeError()));

    [StructLayout(LayoutKind.Sequential)]
    private struct FileAttributesAndTag { internal uint Attributes; internal uint Tag; }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, FileShare share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetAttributes(SafeFileHandle handle, int attributeClass, out FileAttributesAndTag attributes, uint size);

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string destination, string existing, IntPtr reserved);

    [DllImport("libc", EntryPoint = "openat", ExactSpelling = true, SetLastError = true)]
    private static extern int OpenAt(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags, uint mode);

    [DllImport("libc", EntryPoint = "mkdirat", ExactSpelling = true, SetLastError = true)]
    private static extern int MakeDirectoryAt(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);

    [DllImport("libc", EntryPoint = "linkat", ExactSpelling = true, SetLastError = true)]
    private static extern int LinkAt(int oldDirectory, [MarshalAs(UnmanagedType.LPUTF8Str)] string existing, int newDirectory,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string destination, int flags);

    [DllImport("libc", EntryPoint = "fsync", ExactSpelling = true, SetLastError = true)]
    private static extern int Sync(int descriptor);

    [DllImport("libc", EntryPoint = "flock", ExactSpelling = true, SetLastError = true)]
    private static extern int LockFile(int descriptor, int operation);
}
