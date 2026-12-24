using BeetsMan.Desktop.Adapters.PeerSync;
using BeetsMan.Desktop.Application.MediaJobs;

namespace BeetsMan.Desktop.Adapters.MediaJobs;

/// <summary>Applies the desktop's existing native no-follow and no-replace file boundary to approved optical transfers.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc uses the same native ownership checks as desktop audio reconciliation.</remarks>
internal sealed class NativeDiscPublicationFiles : IDiscPublicationFiles
{
    /// <inheritdoc />
    public FileStream? OpenExisting(string path)
    {
        if (!Directory.Exists(Path.GetDirectoryName(path)))
            return null;
        using var entry = Open(path);
        return entry.OpenExisting();
    }

    /// <inheritdoc />
    public string ReadIdentity(FileStream file) => DirectPeerAudioDestination.ReadOwnedAudioFileIdentity(file).Identity;

    /// <inheritdoc />
    public IDiscPublicationCandidate CreateCandidate(string destination, string reservation) =>
        new Candidate(DirectPeerAudioDestination.OpenProtectedCommit(destination, reservation));

    /// <summary>Exposes only the held native file and its no-replace commit to the optical coordinator.</summary>
    private sealed class Candidate(DirectPeerAudioDestination.ProtectedAudioCommit owner) : IDiscPublicationCandidate
    {
        public FileStream Content => owner.Content;
        public string ReadIdentity() => owner.ReadIdentity();

        public bool TryCommitNoReplace(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return owner.TryCommitNoReplace();
        }

        public void Dispose() => owner.Dispose();
    }

    /// <inheritdoc />
    public bool TryRemoveOwned(string path, string expectedIdentity)
    {
        using var entry = Open(path);
        using var file = entry.OpenQuarantinedAudioForDeletion();
        if (file is null)
            return false;
        var current = DirectPeerAudioDestination.ReadOwnedAudioFileIdentity(file);
        return string.Equals(current.Identity, expectedIdentity, StringComparison.Ordinal) &&
            entry.PurgeVerifiedQuarantinedAudio(file, current);
    }

    /// <summary>Pins the containing directory and the approved filename through the native file boundary.</summary>
    private static DirectPeerAudioDestination Open(string path) =>
        DirectPeerAudioDestination.Open(Path.GetDirectoryName(path)!, Path.GetFileName(path), createDirectories: false);
}
