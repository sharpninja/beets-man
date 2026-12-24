using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;

namespace BeetsMan.Desktop.Application.MetadataProviders;

/// <summary>Identifies the device-local metadata selection and built-in provider IDs.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-explicit-provider uses a common preference across all three metadata consumers.</remarks>
public static class MetadataProviderPreferences
{
    public const string Category = "metadata";
    public const string Source = "metadata.source";
    public const string MusicBrainz = "musicbrainz";
    public const string EmbeddedTags = "embedded-tags";

    /// <summary>Validates a stable ID independently of the currently installed adapters.</summary>
    public static bool IsProviderId(string value) => value is { Length: >= 1 and <= 64 } &&
        IsLetterOrDigit(value[0]) && value.All(character => IsLetterOrDigit(character) || character is '-' or '_' or '.');

    private static bool IsLetterOrDigit(char character) => character is >= 'a' and <= 'z' or >= '0' and <= '9';
}

/// <summary>Identifies the lookup operations an installed network provider supports.</summary>
[Flags]
public enum MetadataCapability { None = 0, DiscId = 1, Album = 2, Track = 4 }

/// <summary>Identifies the application workflow requesting metadata for review.</summary>
public enum MetadataConsumer { DiscIdentification, GuidedImport, TrackDetails }

/// <summary>Distinguishes available suggestions, lack of a match, and an unsupported lookup.</summary>
public enum MetadataLookupStatus { MatchForReview, EmbeddedForReview, Unsupported, NoMatch }

/// <summary>Identifies an explicitly chosen alternative to an unsupported or unmatched query.</summary>
public enum MetadataRecoveryAction { MusicBrainz, EmbeddedTags, ManualTags }

/// <summary>Describes the stable ID, display label and capabilities of an available source.</summary>
public sealed record MetadataProviderDescriptor(string Id, string Label, MetadataCapability Capabilities);

/// <summary>Identifies the local listener and the exact subject delegated by its owning consumer.</summary>
/// <remarks>2026-12-13: A Direct Sync consumer carries its selected native catalog identity alongside the subject.</remarks>
public sealed record MetadataLookupSubject(Guid ListenerId, MetadataConsumer Consumer, string NativeIdentity,
    Guid? NativeCatalogId = null);

/// <summary>Supplies source facts already resolved by the consumer that owns the selected subject.</summary>
/// <remarks>2026-12-13: The local media path is available exclusively to the embedded reader.</remarks>
public sealed record MetadataLookupFacts(string? DiscId = null, string? Album = null, string? Artist = null,
    string? TrackTitle = null, string? EmbeddedFile = null);

/// <summary>Describes one proposed track with its own compilation artist.</summary>
public sealed record MetadataTrackCandidate(int Number, string? Title, string? Artist);

/// <summary>Identifies one reviewable release, recording or local embedded suggestion.</summary>
public sealed record MetadataCandidate(string Id, string? Title, string? Artist = null, string? Album = null,
    string? AlbumArtist = null, ImmutableArray<MetadataTrackCandidate> Tracks = default, int? MediumPosition = null,
    string? ReleaseDate = null, string? Region = null);

/// <summary>Returns the actual provider and capability used for the exact subject, plus any suggested matches.</summary>
public sealed record MetadataLookupResult(MetadataLookupSubject Subject, MetadataProviderDescriptor Provider,
    MetadataCapability Required, MetadataLookupStatus Status, ImmutableArray<MetadataCandidate> Candidates,
    ImmutableArray<MetadataRecoveryAction> Alternatives);

/// <summary>Reads the configured sources and their capabilities for local Settings.</summary>
public sealed record GetMetadataProviders : IQuery<ImmutableArray<MetadataProviderDescriptor>>;

/// <summary>Requests metadata review using the saved or explicitly selected one-time source.</summary>
public sealed record LookupMetadata(MetadataLookupSubject Subject, MetadataLookupFacts Facts,
    string? OneTimeProviderId = null) : IQuery<MetadataLookupResult>;

/// <summary>Lets another application handler use the same provider selection as desktop CQRS.</summary>
public interface IMetadataLookup
{
    Task<Outcome<MetadataLookupResult>> LookupAsync(LookupMetadata query, CancellationToken token);
}

/// <summary>Supplies the approved lookup facts without exposing the embedded media file to the network adapter.</summary>
public sealed record MetadataProviderRequest(MetadataLookupSubject Subject, string ProviderId, MetadataCapability Required,
    string? DiscId, string? Album, string? Artist, string? TrackTitle);

/// <summary>Provides one explicitly configured network source and its supported operations.</summary>
public interface IMetadataNetworkProvider
{
    MetadataProviderDescriptor Descriptor { get; }

    Task<Outcome<ImmutableArray<MetadataCandidate>>> FindAsync(MetadataProviderRequest request, CancellationToken token);
}

/// <summary>Reads embedded tags only from the media already resolved by the authorized consumer.</summary>
public interface IMetadataEmbeddedReader
{
    Task<Outcome<ImmutableArray<MetadataCandidate>>> ReadAsync(MetadataLookupSubject subject, string path, CancellationToken token);
}
