using Xunit;
using Xunit.Sdk;
using static BeetsMan.Testing.ScopedTrackDetailsAssertions;

namespace BeetsMan.Desktop.Tests;

public sealed partial class ScopedTrackDetailsMockTests
{
    [Theory]
    [InlineData("Library", "default")]
    [InlineData("NowPlaying", "configured")]
    [InlineData("Library", "embedded")]
    [InlineData("NowPlaying", "unsupported")]
    [InlineData("NowPlaying", "recover-once")]
    public void TrackDetailsPreservesScopeAndDraftUsesProviderCapability(string entry, string route) =>
        VerifyProvider(ExerciseProvider(Enum.Parse<Entry>(entry), route, ""), route);

    [Theory]
    [InlineData("NowPlaying", "configured", "wrong-scope", "exact library, catalog and recording")]
    [InlineData("NowPlaying", "configured", "wrong-listener", "Read only the active listener's preference")]
    [InlineData("Library", "configured", "album-capability", "Track Details requires the Track capability")]
    [InlineData("NowPlaying", "unsupported", "skip-capability", "Inspect the selected provider capability")]
    [InlineData("NowPlaying", "unsupported", "unsupported-network", "Only the supported selected source")]
    [InlineData("Library", "embedded", "embedded-network", "Only the supported selected source")]
    [InlineData("Library", "embedded", "wrong-embedded", "Read embedded tags from the exact selected recording")]
    [InlineData("NowPlaying", "recover-once", "save-fallback", "The one-time source preserves the saved preference")]
    [InlineData("NowPlaying", "configured", "stale-source-label", "Show the selected source from the provider owner")]
    [InlineData("NowPlaying", "configured", "wrong-stable-adapter", "Dispatch the exact track request to the selected stable adapter")]
    [InlineData("NowPlaying", "recover-once", "wrong-recovery-adapter", "Dispatch the exact track request to the selected stable adapter")]
    [InlineData("NowPlaying", "configured", "request-before-capability", "Inspect capability before dispatching that request.")]
    public void TrackDetailsPreservesScopeAndDraftRejectsWrongProviderEffects(string entry, string route, string fault, string rejection)
    {
        var observed = ExerciseProvider(Enum.Parse<Entry>(entry), route, fault);
        Assert.Contains(rejection, Assert.ThrowsAny<XunitException>(() => VerifyProvider(observed, route)).Message, StringComparison.Ordinal);
    }

    private enum Capability { DiscId, Album, Track }
    private enum Source { MusicBrainz, AlbumAndTrack, DiscOnly, EmbeddedTags }
    private enum Status { MatchForReview, EmbeddedForReview, Unsupported }
    private enum Recovery { AnotherSource, ManualTags }
    private sealed record Lookup(Scope Scope, Source Source, Capability Required);
    private sealed record AdapterDispatch(string AdapterId, Lookup Request, int PriorCapabilityReads);
    private sealed record Response(Lookup Request, string VisibleSource, Status Status, string? Genre, Recovery[] Choices);
    private sealed record ProviderJourney(Scope Target, Scope Decoy, Source SavedBefore, Source SavedAfter, Source OtherAfter,
        Guid[] PreferenceReads, Response[] Responses, Lookup[] CapabilityReads, Lookup[] Remote, AdapterDispatch[] Dispatched, Scope[] Embedded,
        Submission[] Writes, string[] TransportWrites);
    private static readonly Guid Listener = Guid.Parse("9d97abb1-9435-43a9-a16d-f9d4f3cbc2dd");
    private static readonly Guid OtherListener = Guid.Parse("58821bf8-352c-462a-a70c-2b185bfb73ee");

    private static ProviderJourney ExerciseProvider(Entry entry, string route, string fault)
    {
        var owners = new Owners(entry);
        var active = owners.ResolveOccurrence(owners.ActiveOccurrence);
        var transport = new TransportOwner(new(active.Scope, owners.ActiveOccurrence, Transport.Paused, 58));
        var selected = new Presenter(owners, transport, "").Open(entry).Recording.Scope;
        var preferred = route switch
        {
            "default" => (Source?)null,
            "configured" => Source.AlbumAndTrack,
            "embedded" => Source.EmbeddedTags,
            _ => Source.DiscOnly
        };
        var sources = new ProviderOwner(preferred, owners);
        var before = sources.ObservedPreference(Listener);
        var source = sources.ReadPreference(fault == "wrong-listener" ? OtherListener : Listener);
        var requested = fault == "wrong-scope" ? owners.Decoy.Scope : selected;
        var required = fault == "album-capability" ? Capability.Album : Capability.Track;
        var results = new List<Response> { LookupSource(new(requested, source, required), sources, fault) };
        if (route == "recover-once")
        {
            if (fault == "save-fallback") sources.SavePreference(Listener, Source.MusicBrainz);
            results.Add(LookupSource(new(requested, Source.MusicBrainz, required), sources, fault));
        }
        return new(owners.Target.Scope, owners.Decoy.Scope, before, sources.ObservedPreference(Listener),
            sources.ObservedPreference(OtherListener), [.. sources.PreferenceReads], [.. results],
            [.. sources.CapabilityReads], [.. sources.Remote], sources.ReadDispatches(), [.. sources.Embedded],
            [.. owners.Submissions], [.. transport.Calls]);
    }

    private static Response LookupSource(Lookup request, ProviderOwner owner, string fault)
    {
        var label = owner.ReadLabel(fault == "stale-source-label" ? Source.MusicBrainz : request.Source);
        if (request.Source == Source.EmbeddedTags)
        {
            if (fault == "embedded-network") owner.Fetch(request);
            return new(request, label, Status.EmbeddedForReview,
                owner.ReadEmbedded(fault == "wrong-embedded" ? owner.Decoy : request.Scope), []);
        }
        if (fault == "request-before-capability")
        {
            var genre = owner.Fetch(request);
            owner.Supports(request);
            return new(request, label, Status.MatchForReview, genre, []);
        }
        var supported = fault != "skip-capability" && owner.Supports(request);
        if (supported)
        {
            var adapter = fault switch
            {
                "wrong-stable-adapter" => Source.MusicBrainz,
                "wrong-recovery-adapter" => Source.AlbumAndTrack,
                _ => request.Source
            };
            return new(request, label, Status.MatchForReview, owner.Fetch(request, adapter), []);
        }
        if (fault == "unsupported-network") owner.Fetch(request);
        return new(request, label, Status.Unsupported, null, [Recovery.AnotherSource, Recovery.ManualTags]);
    }

    private static void VerifyProvider(ProviderJourney observed, string route)
    {
        var preferred = route switch
        {
            "default" => Source.MusicBrainz,
            "configured" => Source.AlbumAndTrack,
            "embedded" => Source.EmbeddedTags,
            _ => Source.DiscOnly
        };
        Assert.True(observed.PreferenceReads.SequenceEqual([Listener]), "Read only the active listener's preference.");
        Assert.True(observed.SavedBefore == preferred && observed.SavedAfter == preferred && observed.OtherAfter == Source.DiscOnly,
            "The one-time source preserves the saved preference and the other listener's preference.");
        Assert.NotEqual(observed.Target.Library, observed.Decoy.Library);
        Assert.NotEqual(observed.Target.Catalog, observed.Decoy.Catalog);
        Assert.All(observed.Responses, result =>
        {
            Assert.True(result.Request.Scope == observed.Target, "Look up the exact library, catalog and recording.");
            Assert.True(result.Request.Required == Capability.Track, "Track Details requires the Track capability.");
        });
        var selected = new Lookup(observed.Target, preferred, Capability.Track);
        var fallback = selected with { Source = Source.MusicBrainz };
        Lookup[] inspections = route switch { "embedded" => [], "recover-once" => [selected, fallback], _ => [selected] };
        Lookup[] remote = route switch
        {
            "embedded" or "unsupported" => [],
            "recover-once" => [fallback],
            _ => [selected]
        };
        Scope[] local = route == "embedded" ? [observed.Target] : [];
        string[] labels = route switch
        {
            "default" => ["MusicBrainz"],
            "configured" => ["Configured album and track provider"],
            "embedded" => ["Embedded tags only"],
            "recover-once" => ["Configured disc-only provider", "MusicBrainz"],
            _ => ["Configured disc-only provider"]
        };
        Assert.True(inspections.SequenceEqual(observed.CapabilityReads), "Inspect the selected provider capability before any remote request.");
        Assert.True(remote.SequenceEqual(observed.Remote), "Only the supported selected source receives a remote request.");
        var expectedDispatches = remote.Select(request => (
            request.Source == Source.MusicBrainz ? "musicbrainz" : "configured-album-track", request));
        Assert.True(expectedDispatches.SequenceEqual(observed.Dispatched.Select(dispatch => (dispatch.AdapterId, dispatch.Request))),
            "Dispatch the exact track request to the selected stable adapter.");
        // 2026-12-26: FR-PLAYBACKPROFILE-001#ac-track-details and TEST-PLAYBACKPROFILE-001 require capability before provider dispatch.
        Assert.All(observed.Dispatched, dispatch => Assert.True(
            observed.CapabilityReads.Take(dispatch.PriorCapabilityReads).Contains(dispatch.Request),
            "Inspect capability before dispatching that request."));
        Assert.True(local.SequenceEqual(observed.Embedded), "Read embedded tags from the exact selected recording.");
        Assert.True(labels.SequenceEqual(observed.Responses.Select(response => response.VisibleSource)),
            "Show the selected source from the provider owner.");
        Assert.Equal(selected, observed.Responses[0].Request);
        if (route is "unsupported" or "recover-once")
        {
            Assert.Equal(Status.Unsupported, observed.Responses[0].Status);
            Assert.Null(observed.Responses[0].Genre);
            Assert.Equal([Recovery.AnotherSource, Recovery.ManualTags], observed.Responses[0].Choices);
        }
        if (route != "unsupported")
        {
            var last = observed.Responses[^1];
            Assert.Equal(route == "embedded" ? Status.EmbeddedForReview : Status.MatchForReview, last.Status);
            Assert.Equal(route == "embedded" ? "Rock" : "Provider genre for track 39", last.Genre);
            Assert.Empty(last.Choices);
        }
        Assert.Equal(route == "recover-once" ? 2 : 1, observed.Responses.Length);
        Assert.Empty(observed.Writes);
        Assert.Empty(observed.TransportWrites);
    }

    private sealed class ProviderOwner(Source? preferred, Owners owners)
    {
        private readonly Dictionary<Guid, Source> preferences = preferred is { } source
            ? new() { [Listener] = source, [OtherListener] = Source.DiscOnly }
            : new() { [OtherListener] = Source.DiscOnly };
        private static readonly Dictionary<Source, Capability[]> Capabilities = new()
        {
            [Source.MusicBrainz] = [Capability.DiscId, Capability.Album, Capability.Track],
            [Source.AlbumAndTrack] = [Capability.Album, Capability.Track],
            [Source.DiscOnly] = [Capability.DiscId]
        };
        private static readonly Dictionary<Source, string> Labels = new()
        {
            [Source.MusicBrainz] = "MusicBrainz",
            [Source.AlbumAndTrack] = "Configured album and track provider",
            [Source.DiscOnly] = "Configured disc-only provider",
            [Source.EmbeddedTags] = "Embedded tags only"
        };
        private readonly List<AdapterDispatch> adapterCalls = [];
        private readonly Dictionary<Source, RemoteAdapter> adapters = new()
        {
            [Source.MusicBrainz] = new("musicbrainz"),
            [Source.AlbumAndTrack] = new("configured-album-track"),
            [Source.DiscOnly] = new("configured-disc"),
            [Source.EmbeddedTags] = new("embedded-tags")
        };
        internal AdapterDispatch[] ReadDispatches() => [.. adapterCalls];

        internal Scope Decoy => owners.Decoy.Scope;
        internal List<Guid> PreferenceReads { get; } = [];
        internal List<Lookup> CapabilityReads { get; } = [];
        internal List<Lookup> Remote { get; } = [];
        internal List<Scope> Embedded { get; } = [];
        internal Source ObservedPreference(Guid listener) => preferences.GetValueOrDefault(listener, Source.MusicBrainz);
        internal string ReadLabel(Source source) => Labels[source];
        internal void SavePreference(Guid listener, Source source) => preferences[listener] = source;

        internal Source ReadPreference(Guid listener)
        {
            PreferenceReads.Add(listener);
            return ObservedPreference(listener);
        }

        internal bool Supports(Lookup request)
        {
            CapabilityReads.Add(request);
            return Capabilities[request.Source].Contains(request.Required);
        }

        internal string Fetch(Lookup request, Source? selectedAdapter = null)
        {
            Remote.Add(request);
            return adapters[selectedAdapter ?? request.Source].LookupTrack(request, CapabilityReads.Count, adapterCalls);
        }

        internal string ReadEmbedded(Scope scope)
        {
            Embedded.Add(scope);
            return owners.ReadMetadata(scope).EmbeddedGenre;
        }
    }

    private sealed class RemoteAdapter(string stableId)
    {
        internal string LookupTrack(Lookup request, int priorCapabilityReads, List<AdapterDispatch> observed)
        {
            observed.Add(new(stableId, request, priorCapabilityReads));
            return $"Provider genre for track {request.Scope.NativeKey}";
        }
    }
}
