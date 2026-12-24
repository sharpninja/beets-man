namespace BeetsMan.Desktop.Application.MediaJobs;

/// <summary>Opens and commits protected optical output and identifies approved effects across a reopen.</summary>
/// <remarks>2026-12-13: TR-MEDIAWORKFLOW-ARCH-001#ac-contract keeps native exact-object publication separate from conversion staging.</remarks>
public interface IDiscPublicationFiles
{
    /// <summary>Opens an existing regular file without following filesystem links.</summary>
    FileStream? OpenExisting(string path);

    /// <summary>Reads the stable filesystem birth identity from the exact open file.</summary>
    string ReadIdentity(FileStream file);

    /// <summary>Creates a protected candidate on the destination volume, with a named reservation only where required.</summary>
    IDiscPublicationCandidate CreateCandidate(string destination, string reservation);

    /// <summary>Removes a file from the private spool only when its birth identity matches the owned evidence.</summary>
    bool TryRemoveOwned(string path, string expectedIdentity);
}

/// <summary>Holds the destination's protected output object from byte verification through commit.</summary>
public interface IDiscPublicationCandidate : IDisposable
{
    /// <summary>Gets the held file used for writing and independent readback.</summary>
    FileStream Content { get; }

    /// <summary>Reads the final object's stable birth identity before publishing it.</summary>
    string ReadIdentity();

    /// <summary>Commits the same held object without replacing an existing directory entry.</summary>
    bool TryCommitNoReplace(CancellationToken cancellationToken);
}
