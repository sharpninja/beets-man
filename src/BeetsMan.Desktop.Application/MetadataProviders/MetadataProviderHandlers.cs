using System.Collections.Frozen;
using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;

namespace BeetsMan.Desktop.Application.MetadataProviders;

/// <summary>Indexes the sources actually configured for this desktop.</summary>
public sealed class MetadataProviderCatalog
{
    internal static readonly MetadataProviderDescriptor Embedded =
        new(MetadataProviderPreferences.EmbeddedTags, "Embedded tags only", MetadataCapability.None);

    private readonly FrozenDictionary<string, (MetadataProviderDescriptor Descriptor, IMetadataNetworkProvider Adapter)> network;

    /// <summary>Uses the exact descriptors declared by the configured adapters.</summary>
    public MetadataProviderCatalog(IEnumerable<IMetadataNetworkProvider> networkProviders)
    {
        var providers = networkProviders.Select(provider => (provider.Descriptor, Adapter: provider)).ToArray();
        if (providers.Any(provider => !IsNetworkDescriptor(provider.Descriptor)))
            throw new ArgumentException("A configured metadata provider has invalid identity or capabilities.", nameof(networkProviders));
        network = providers.ToFrozenDictionary(provider => provider.Descriptor.Id, StringComparer.Ordinal);
        Providers = [.. providers.Select(provider => provider.Descriptor), Embedded];
    }

    /// <summary>Gets the ordered Settings options in this composition.</summary>
    public ImmutableArray<MetadataProviderDescriptor> Providers { get; }

    /// <summary>Checks whether a provider can be selected in this composition.</summary>
    public bool CanSelect(string id) => string.Equals(id, Embedded.Id, StringComparison.Ordinal) || network.ContainsKey(id);

    internal (MetadataProviderDescriptor Descriptor, IMetadataNetworkProvider Adapter)? FindNetwork(string id) =>
        network.TryGetValue(id, out var provider) ? provider : null;

    private static bool IsNetworkDescriptor(MetadataProviderDescriptor descriptor)
    {
        const MetadataCapability supported = MetadataCapability.Album | MetadataCapability.DiscId | MetadataCapability.Track;
        return MetadataProviderPreferences.IsProviderId(descriptor.Id) && !string.Equals(descriptor.Id, Embedded.Id, StringComparison.Ordinal) &&
            descriptor.Label is { Length: <= 128 } && !string.IsNullOrWhiteSpace(descriptor.Label) &&
            descriptor.Capabilities != MetadataCapability.None && (descriptor.Capabilities & ~supported) == MetadataCapability.None;
    }
}

/// <summary>Resolves the local preference and dispatches a capability-checked metadata lookup for review.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-explicit-provider binds disc, album, and track consumers to one local owner.</remarks>
public sealed partial class MetadataProviderHandlers(Guid listener, IQueryHandler<GetPreference, EffectivePreference> preferences,
    MetadataProviderCatalog catalog, IMetadataEmbeddedReader embedded) : IMetadataLookup,
    IQueryHandler<GetMetadataProviders, ImmutableArray<MetadataProviderDescriptor>>, IQueryHandler<LookupMetadata, MetadataLookupResult>
{
    /// <summary>Registers the shared provider queries in the desktop workspace.</summary>
    public RequestDispatcher.Builder Register(RequestDispatcher.Builder routes) => routes
        .RegisterQuery<GetMetadataProviders, ImmutableArray<MetadataProviderDescriptor>>(this)
        .RegisterQuery<LookupMetadata, MetadataLookupResult>(this);

    /// <inheritdoc />
    public Task<Outcome<ImmutableArray<MetadataProviderDescriptor>>> HandleAsync(GetMetadataProviders query, RequestContext context,
        CancellationToken token) =>
        Task.FromResult<Outcome<ImmutableArray<MetadataProviderDescriptor>>>(
            context.OriginInstanceId is Guid origin && origin != listener
                ? new Outcome<ImmutableArray<MetadataProviderDescriptor>>.Invalid([new("metadata-listener-scope-mismatch")])
                : new Outcome<ImmutableArray<MetadataProviderDescriptor>>.Success(catalog.Providers));

    /// <inheritdoc />
    public Task<Outcome<MetadataLookupResult>> HandleAsync(LookupMetadata query, RequestContext context, CancellationToken token) =>
        context.OriginInstanceId is Guid origin && origin != listener ||
        context.DirectCatalog is { } target && query.Subject.NativeCatalogId != target.LocalCatalogId
            ? Task.FromResult(Invalid("metadata-listener-scope-mismatch"))
            : LookupAsync(query, context, token);

    /// <inheritdoc />
    public Task<Outcome<MetadataLookupResult>> LookupAsync(LookupMetadata query, CancellationToken token) =>
        LookupAsync(query, new(Guid.NewGuid(), listener), token);

    private async Task<Outcome<MetadataLookupResult>> LookupAsync(LookupMetadata query, RequestContext context, CancellationToken token)
    {
        if (token.IsCancellationRequested)
            return new Outcome<MetadataLookupResult>.Cancelled();
        if (listener == Guid.Empty || query.Subject.ListenerId != listener || query.Subject.NativeCatalogId == Guid.Empty ||
            query.Subject.NativeIdentity is not { Length: > 0 and <= 512 } identity || string.IsNullOrWhiteSpace(identity))
            return Invalid("metadata-subject-invalid");

        var required = query.Subject.Consumer switch
        {
            MetadataConsumer.DiscIdentification => MetadataCapability.DiscId,
            MetadataConsumer.GuidedImport => MetadataCapability.Album,
            MetadataConsumer.TrackDetails => MetadataCapability.Track,
            _ => MetadataCapability.None
        };
        if (required == MetadataCapability.None)
            return Invalid("metadata-consumer-invalid");

        string id;
        if (query.OneTimeProviderId is { } oneTime)
        {
            if (!catalog.CanSelect(oneTime))
                return Invalid("metadata-provider-not-configured");
            id = oneTime;
        }
        else
        {
            var read = await preferences.HandleAsync(new GetPreference(MetadataProviderPreferences.Source), context, token).ConfigureAwait(false);
            if (read is not Outcome<EffectivePreference>.Success { Value: var preference })
                return LibraryBatchHandlers.CopyFailure<EffectivePreference, MetadataLookupResult>(read);
            if (preference is not { Key: MetadataProviderPreferences.Source, Value: PreferenceValue.Text selection } ||
                !MetadataProviderPreferences.IsProviderId(selection.Value))
                return new Outcome<MetadataLookupResult>.DependencyFailure("metadata-preference-invalid", false);
            id = selection.Value;
        }

        if (string.Equals(id, MetadataProviderPreferences.EmbeddedTags, StringComparison.Ordinal))
        {
            if (required == MetadataCapability.DiscId)
                return Review(query.Subject, MetadataProviderCatalog.Embedded, required, MetadataLookupStatus.Unsupported, []);
            if (query.Facts.EmbeddedFile is not { } path || !Path.IsPathFullyQualified(path))
                return Invalid("metadata-embedded-file-required");
            var tags = await embedded.ReadAsync(query.Subject, path, token).ConfigureAwait(false);
            return FromCandidates(query.Subject, MetadataProviderCatalog.Embedded, required, MetadataLookupStatus.EmbeddedForReview, tags);
        }

        if (catalog.FindNetwork(id) is not { } provider)
            return Review(query.Subject, new(id, id, MetadataCapability.None), required, MetadataLookupStatus.Unsupported, []);
        var descriptor = provider.Descriptor;
        if ((descriptor.Capabilities & required) == MetadataCapability.None)
            return Review(query.Subject, descriptor, required, MetadataLookupStatus.Unsupported, []);

        if (token.IsCancellationRequested)
            return new Outcome<MetadataLookupResult>.Cancelled();
        var found = await provider.Adapter.FindAsync(new(query.Subject, id, required, query.Facts.DiscId,
            query.Facts.Album, query.Facts.Artist, query.Facts.TrackTitle), token).ConfigureAwait(false);
        return FromCandidates(query.Subject, descriptor, required, MetadataLookupStatus.MatchForReview, found);
    }

    private Outcome<MetadataLookupResult> FromCandidates(MetadataLookupSubject subject, MetadataProviderDescriptor provider,
        MetadataCapability required, MetadataLookupStatus matched, Outcome<ImmutableArray<MetadataCandidate>> outcome) =>
        outcome is Outcome<ImmutableArray<MetadataCandidate>>.Success { Value: var choices }
            ? Review(subject, provider, required, choices.IsDefaultOrEmpty ? MetadataLookupStatus.NoMatch : matched,
                choices.IsDefault ? [] : choices)
            : LibraryBatchHandlers.CopyFailure<ImmutableArray<MetadataCandidate>, MetadataLookupResult>(outcome);

    private Outcome<MetadataLookupResult> Review(MetadataLookupSubject subject, MetadataProviderDescriptor provider,
        MetadataCapability required, MetadataLookupStatus status, ImmutableArray<MetadataCandidate> candidates)
    {
        ImmutableArray<MetadataRecoveryAction> alternatives = [];
        if (status is MetadataLookupStatus.Unsupported or MetadataLookupStatus.NoMatch)
        {
            var choices = ImmutableArray.CreateBuilder<MetadataRecoveryAction>(2);
            if (!string.Equals(provider.Id, MetadataProviderPreferences.MusicBrainz, StringComparison.Ordinal) &&
                catalog.FindNetwork(MetadataProviderPreferences.MusicBrainz) is { } musicBrainz &&
                (musicBrainz.Descriptor.Capabilities & required) != MetadataCapability.None)
                choices.Add(MetadataRecoveryAction.MusicBrainz);
            if (required == MetadataCapability.DiscId)
                choices.Add(MetadataRecoveryAction.ManualTags);
            else if (!string.Equals(provider.Id, MetadataProviderPreferences.EmbeddedTags, StringComparison.Ordinal))
                choices.Add(MetadataRecoveryAction.EmbeddedTags);
            alternatives = choices.ToImmutable();
        }
        return new Outcome<MetadataLookupResult>.Success(new(subject, provider, required, status, candidates, alternatives));
    }

    private static Outcome<MetadataLookupResult> Invalid(string code) => new Outcome<MetadataLookupResult>.Invalid([new(code)]);
}
