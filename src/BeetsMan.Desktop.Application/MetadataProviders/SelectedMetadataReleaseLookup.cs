using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;

namespace BeetsMan.Desktop.Application.MetadataProviders;

/// <summary>Identifies one ordered medium returned for an explicitly selected album release.</summary>
/// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag keeps import member matching on reviewed disc and track positions.</remarks>
public sealed record MetadataReleaseMedium(int Position, ImmutableArray<MetadataTrackCandidate> Tracks);

/// <summary>Contains the exact selected provider release and its independently supplied medium track lists.</summary>
public sealed record MetadataReleaseDetail(string CandidateId, ImmutableArray<MetadataReleaseMedium> Media);

/// <summary>Supplies only the scoped verified release identity to the metadata provider.</summary>
public sealed record LookupMetadataRelease(MetadataLookupSubject Subject, string ProviderId, string CandidateId);

/// <summary>Uses the same provider that supplied a chosen candidate to resolve its track lists for import.</summary>
public interface IGuidedImportReleaseLookup
{
    Task<Outcome<MetadataReleaseDetail>> LookupReleaseAsync(MetadataLookupResult reviewed, string selectedCandidate,
        CancellationToken token);
}

/// <summary>Defines optional release-detail lookup on a configured network provider.</summary>
public interface IMetadataReleaseNetworkSource
{
    Task<Outcome<MetadataReleaseDetail>> FindReleaseAsync(LookupMetadataRelease request, CancellationToken token);
}

public sealed partial class MetadataProviderHandlers : IGuidedImportReleaseLookup
{
    /// <inheritdoc />
    public async Task<Outcome<MetadataReleaseDetail>> LookupReleaseAsync(MetadataLookupResult reviewed, string selectedCandidate,
        CancellationToken token)
    {
        if (reviewed.Subject.ListenerId != listener || reviewed.Subject.Consumer != MetadataConsumer.GuidedImport ||
            reviewed.Subject.NativeCatalogId is not { } local || local == Guid.Empty || reviewed.Required != MetadataCapability.Album ||
            reviewed.Status != MetadataLookupStatus.MatchForReview ||
            reviewed.Candidates.Count(candidate => string.Equals(candidate.Id, selectedCandidate, StringComparison.Ordinal)) != 1 ||
            catalog.FindNetwork(reviewed.Provider.Id) is not { Adapter: IMetadataReleaseNetworkSource source, Descriptor: var provider } ||
            (provider.Capabilities & MetadataCapability.Album) == 0)
            return new Outcome<MetadataReleaseDetail>.Invalid([new("metadata-release-selection-unavailable")]);

        var response = await source.FindReleaseAsync(new(reviewed.Subject, provider.Id, selectedCandidate), token).ConfigureAwait(false);
        if (response is Outcome<MetadataReleaseDetail>.Success { Value: var found } &&
            (!string.Equals(found.CandidateId, selectedCandidate, StringComparison.Ordinal) || !WellFormed(found.Media)))
            return new Outcome<MetadataReleaseDetail>.Conflict("metadata-release-selection-mismatch", null);
        return response;
    }

    private static bool WellFormed(ImmutableArray<MetadataReleaseMedium> media) => !media.IsDefaultOrEmpty &&
        media.All(item => item.Position > 0 && !item.Tracks.IsDefaultOrEmpty && item.Tracks.All(track => track.Number > 0) &&
            item.Tracks.Select(track => track.Number).Distinct().Count() == item.Tracks.Length) &&
        media.Select(item => item.Position).Distinct().Count() == media.Length;
}
