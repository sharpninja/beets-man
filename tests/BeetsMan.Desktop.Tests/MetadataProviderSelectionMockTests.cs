using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.MetadataProviderSelectionAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Exercises independently scripted providers, preference ownership, and local-only metadata behavior.</summary>
/// <remarks>2026-12-12: Proves Task 4 pre-code interactions for FR-MEDIAWORKFLOW-001#ac-explicit-provider with the assertions used for real binding.</remarks>
public sealed partial class MetadataProviderSelectionMockTests
{
    private static readonly Guid ListenerId = Guid.Parse("f5da9164-899d-4596-ac25-c83b00c01626");
    private static readonly Guid OtherListenerId = Guid.Parse("0d459ac3-25ee-4964-b9c5-04bdfd341aaf");

    /// <summary>Proves profile defaults, explicit selection, unsupported recovery, and zero remote requests for local media.</summary>
    /// <remarks>2026-12-24: FR-MEDIAWORKFLOW-001#ac-explicit-provider and TEST-MEDIAWORKFLOW-001 exercise an explicitly configured DiscId source and reject wrong capability or preview attribution.</remarks>
    [Theory]
    [InlineData("disc", "default")]
    [InlineData("album", "default")]
    [InlineData("track", "default")]
    [InlineData("disc", "configured")]
    [InlineData("album", "configured")]
    [InlineData("track", "configured")]
    [InlineData("disc", "embedded")]
    [InlineData("album", "embedded")]
    [InlineData("track", "embedded")]
    [InlineData("disc", "unsupported")]
    [InlineData("album", "unsupported")]
    [InlineData("track", "unsupported")]
    [InlineData("disc", "recover-once")]
    [InlineData("album", "recover-once")]
    [InlineData("track", "recover-once")]
    public void MetadataProviderIsExplicit(string workflow, string route)
    {
        var subject = GetSubject(workflow);
        Verify(Expected(subject, route), Exercise(subject, route, null));
    }

    /// <summary>Shows that the same assertion accepts correct observations and rejects deliberate provider faults.</summary>
    [Theory]
    [InlineData("disc", "default", "wrong-default", "default to MusicBrainz")]
    [InlineData("track", "configured", "false-capability", "exact supported lookup capabilities")]
    [InlineData("disc", "recover-once", "persist-override", "one-time recovery must preserve")]
    [InlineData("track", "configured", "foreign-listener", "by listener")]
    [InlineData("album", "default", "mislabel-provider", "visible provider")]
    [InlineData("album", "configured", "wrong-capability-route", "required capability")]
    [InlineData("disc", "configured", "wrong-capability-route", "required capability")]
    [InlineData("disc", "configured", "mislabel-provider", "visible provider")]
    [InlineData("album", "unsupported", "hide-recovery", "show recovery choices")]
    [InlineData("disc", "unsupported", "unsupported-network", "Only authorized supported lookups")]
    [InlineData("track", "embedded", "embedded-network", "Embedded and unsupported paths must make zero calls")]
    [InlineData("album", "embedded", "foreign-embedded", "only the requested local media")]
    [InlineData("track", "default", "commit-unreviewed", "preserve tags until a separate review")]
    public void MetadataProviderIsExplicitRejectsIncorrectResponses(string workflow, string route, string fault, string rejection)
    {
        var subject = GetSubject(workflow);
        var expected = Expected(subject, route);
        var actual = Exercise(subject, route, fault);
        Assert.Contains(rejection, Assert.ThrowsAny<XunitException>(() => Verify(expected, actual)).Message, StringComparison.Ordinal);
    }

    private static Subject GetSubject(string workflow) => workflow switch
    {
        "disc" => new(ListenerId, Consumer.DiscIdentification, "disc-layout-014"),
        "album" => new(ListenerId, Consumer.GuidedImport, "open-water-folder"),
        "track" => new(ListenerId, Consumer.TrackDetails, "native-recording-517"),
        _ => throw new ArgumentOutOfRangeException(nameof(workflow))
    };

    private static Capability Required(Consumer consumer) => consumer switch
    {
        Consumer.DiscIdentification => Capability.DiscId,
        Consumer.GuidedImport => Capability.Album,
        Consumer.TrackDetails => Capability.Track,
        _ => throw new ArgumentOutOfRangeException(nameof(consumer))
    };

    private static string PreferenceFor(Subject subject, string route) => route switch
    {
        "default" => MusicBrainz,
        "configured" => subject.Consumer == Consumer.DiscIdentification ? DiscOnly : AlbumAndTrack,
        "embedded" => EmbeddedTags,
        "unsupported" or "recover-once" => subject.Consumer == Consumer.DiscIdentification ? AlbumAndTrack : DiscOnly,
        _ => throw new ArgumentOutOfRangeException(nameof(route))
    };

    private static Observation Expected(Subject subject, string route)
    {
        var selected = PreferenceFor(subject, route);
        var required = subject.NativeIdentity switch
        {
            "disc-layout-014" => Capability.DiscId,
            "open-water-folder" => Capability.Album,
            "native-recording-517" => Capability.Track,
            _ => throw new InvalidOperationException("No expected capability was given for this fixture source.")
        };
        var lookup = new Lookup(subject, selected, required);
        var available = subject.Consumer == Consumer.DiscIdentification
            ? new[] { Alternative.MusicBrainz, Alternative.ManualTags }
            : new[] { Alternative.MusicBrainz, Alternative.EmbeddedTags };
        Result[] attempts = route switch
        {
            "default" => [new(lookup, "MusicBrainz", Status.MatchForReview, "Open Water", [])],
            "configured" when subject.Consumer == Consumer.DiscIdentification =>
                [new(lookup, "Configured disc-only provider", Status.MatchForReview, "Open Water", [])],
            "configured" => [new(lookup, "Configured album and track provider", Status.MatchForReview, "Open Water", [])],
            "embedded" when subject.Consumer == Consumer.DiscIdentification =>
                [new(lookup, "Embedded tags only", Status.Unsupported, null, available)],
            "embedded" => [new(lookup, "Embedded tags only", Status.EmbeddedForReview, "Local Open Water", [])],
            "unsupported" => [new(lookup, UnsupportedLabel(subject.Consumer), Status.Unsupported, null, available)],
            "recover-once" => [new(lookup, UnsupportedLabel(subject.Consumer), Status.Unsupported, null, available),
                new(lookup with { ProviderId = MusicBrainz }, "MusicBrainz", Status.MatchForReview, "Open Water", [])],
            _ => throw new ArgumentOutOfRangeException(nameof(route))
        };
        Lookup[] outbound = route switch
        {
            "default" or "configured" => [lookup],
            "recover-once" => [lookup with { ProviderId = MusicBrainz }],
            _ => []
        };
        var preference = new Preference(ListenerId, selected);
        var readsEmbedded = string.Equals(route, "embedded", StringComparison.Ordinal) && subject.Consumer != Consumer.DiscIdentification;
        return new(new(ListenerId, MusicBrainz),
            [
                new(MusicBrainz, "MusicBrainz", Capability.DiscId | Capability.Album | Capability.Track),
                new(AlbumAndTrack, "Configured album and track provider", Capability.Album | Capability.Track),
                new(DiscOnly, "Configured disc-only provider", Capability.DiscId),
                new(EmbeddedTags, "Embedded tags only", Capability.None)
            ],
            preference, preference, new(OtherListenerId, AlbumAndTrack), attempts,
            outbound, readsEmbedded ? [subject] : [], 0);
    }

    private static string UnsupportedLabel(Consumer consumer) => consumer == Consumer.DiscIdentification
        ? "Configured album and track provider"
        : "Configured disc-only provider";

    private static Observation Exercise(Subject subject, string route, string? fault)
    {
        var settings = new TestPreferenceStore(fault);
        var selected = PreferenceFor(subject, route);
        var first = settings.Open(ListenerId);
        if (!string.Equals(route, "default", StringComparison.Ordinal))
            settings.Apply(ListenerId, selected);
        var reopened = settings.Open(ListenerId);
        var fixture = new ScriptedMetadataPort(settings, fault);
        var results = new List<Result> { fixture.Read(subject, null) };
        if (string.Equals(route, "recover-once", StringComparison.Ordinal))
            results.Add(fixture.Read(subject, MusicBrainz));
        return new(first, fixture.ReadProviders(), reopened, settings.Open(ListenerId), settings.Open(OtherListenerId),
            [.. results], [.. fixture.Network], [.. fixture.Embedded], fixture.TagWrites);
    }

    /// <summary>Keeps accepted preferences independently of the metadata requests.</summary>
    private sealed class TestPreferenceStore(string? fault)
    {
        private readonly Dictionary<Guid, string> accepted = new() { [OtherListenerId] = AlbumAndTrack };

        internal Preference Open(Guid listener) => new(listener, accepted.GetValueOrDefault(listener,
            string.Equals(fault, "wrong-default", StringComparison.Ordinal) ? AlbumAndTrack : MusicBrainz));

        internal void Apply(Guid listener, string source) => accepted[listener] = source;
    }

    /// <summary>Records scoped metadata requests and local interactions at the test-owned source boundaries.</summary>
    private sealed class ScriptedMetadataPort(TestPreferenceStore settings, string? fault)
    {
        private readonly Dictionary<string, Provider> registry = new(StringComparer.Ordinal)
        {
            [MusicBrainz] = new(MusicBrainz, "MusicBrainz", Capability.Track | Capability.DiscId | Capability.Album),
            [AlbumAndTrack] = new(AlbumAndTrack, "Configured album and track provider", Capability.Track | Capability.Album),
            [DiscOnly] = new(DiscOnly, "Configured disc-only provider", Capability.DiscId),
            [EmbeddedTags] = new(EmbeddedTags, "Embedded tags only", Capability.None)
        };

        internal List<Lookup> Network { get; } = [];
        internal List<Subject> Embedded { get; } = [];
        internal int TagWrites { get; private set; }

        internal Provider[] ReadProviders() => registry.Values.Select(provider =>
            string.Equals(fault, "false-capability", StringComparison.Ordinal) && string.Equals(provider.Id, DiscOnly, StringComparison.Ordinal)
                ? provider with { Capabilities = provider.Capabilities | Capability.Album }
                : provider).ToArray();

        internal Result Read(Subject subject, string? oneTimeSource)
        {
            var required = string.Equals(fault, "wrong-capability-route", StringComparison.Ordinal) ? Capability.Track : Required(subject.Consumer);
            var provider = registry[oneTimeSource ?? settings.Open(subject.Listener).ProviderId];
            var lookup = new Lookup(subject, provider.Id, required);
            if (string.Equals(fault, "persist-override", StringComparison.Ordinal) && oneTimeSource is not null)
                settings.Apply(subject.Listener, provider.Id);
            if (string.Equals(fault, "foreign-listener", StringComparison.Ordinal))
                settings.Apply(OtherListenerId, MusicBrainz);
            var visible = string.Equals(fault, "mislabel-provider", StringComparison.Ordinal) ? "Configured provider" : provider.Label;
            if (string.Equals(provider.Id, EmbeddedTags, StringComparison.Ordinal) && required != Capability.DiscId)
            {
                Embedded.Add(string.Equals(fault, "foreign-embedded", StringComparison.Ordinal)
                    ? subject with { NativeIdentity = "different-recording" }
                    : subject);
                if (string.Equals(fault, "embedded-network", StringComparison.Ordinal))
                    Network.Add(lookup with { ProviderId = MusicBrainz });
                return new(lookup, visible, Status.EmbeddedForReview, "Local Open Water", []);
            }
            if ((provider.Capabilities & required) == 0)
            {
                if (string.Equals(fault, "unsupported-network", StringComparison.Ordinal))
                    Network.Add(lookup);
                Alternative[] choices = required == Capability.DiscId
                    ? [Alternative.MusicBrainz, Alternative.ManualTags]
                    : [Alternative.MusicBrainz, Alternative.EmbeddedTags];
                return new(lookup, visible, Status.Unsupported, null,
                    string.Equals(fault, "hide-recovery", StringComparison.Ordinal) ? [] : choices);
            }
            Network.Add(lookup);
            if (string.Equals(fault, "commit-unreviewed", StringComparison.Ordinal))
                TagWrites++;
            return new(lookup, visible, Status.MatchForReview, "Open Water", []);
        }
    }
}
