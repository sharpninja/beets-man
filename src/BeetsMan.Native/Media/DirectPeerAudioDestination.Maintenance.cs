namespace BeetsMan.Desktop.Adapters.PeerSync;

internal sealed partial class DirectPeerAudioDestination
{
    /// <summary>Creates a pinned no-replace candidate in the reviewed maintenance destination's filesystem.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-organize-remove preserves an independent owner on a late collision.</remarks>
    internal static ProtectedAudioCommit OpenProtectedMaintenanceCopy(string root, string relative, Guid reservation)
    {
        var target = Open(root, relative, createDirectories: true);
        try
        {
            var file = OperatingSystem.IsLinux()
                ? target.CreateUnnamedAudioFile()
                : target.CreateProtectedWindowsAudioFile(Path.Combine(Path.GetDirectoryName(target.LocalPath)!, $".beetsman-{reservation:N}.part"));
            return new(target, file);
        }
        catch
        {
            target.Dispose();
            throw;
        }
    }
}
