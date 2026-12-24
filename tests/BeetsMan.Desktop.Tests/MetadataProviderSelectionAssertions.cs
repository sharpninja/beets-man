using Xunit;

namespace BeetsMan.Testing;

/// <summary>Checks the shared metadata provider observations across the three approved consumers.</summary>
/// <remarks>2026-12-12: Binds FR-MEDIAWORKFLOW-001#ac-explicit-provider, TR-MEDIAWORKFLOW-ARCH-001#ac-contract, and TEST-MEDIAWORKFLOW-001#ac-mock-then-bind to the selected consumer, capability, preference, and observed requests.</remarks>
internal static class MetadataProviderSelectionAssertions
{
    internal const string MusicBrainz = "musicbrainz";
    internal const string AlbumAndTrack = "configured-album-track";
    internal const string DiscOnly = "configured-disc";
    internal const string EmbeddedTags = "embedded-tags";

    [Flags]
    internal enum Capability { None = 0, DiscId = 1, Album = 2, Track = 4 }
    internal enum Consumer { DiscIdentification, GuidedImport, TrackDetails }
    internal enum Status { MatchForReview, EmbeddedForReview, Unsupported }
    internal enum Alternative { MusicBrainz, EmbeddedTags, ManualTags }

    internal sealed record Provider(string Id, string Label, Capability Capabilities);
    internal sealed record Preference(Guid Listener, string ProviderId);
    internal sealed record Subject(Guid Listener, Consumer Consumer, string NativeIdentity);
    internal sealed record Lookup(Subject Subject, string ProviderId, Capability Required);
    internal sealed record Result(Lookup Lookup, string VisibleProvider, Status Status, string? Title, Alternative[] Alternatives);
    internal sealed record Observation(
        Preference DefaultPreference,
        Provider[] VisibleProviders,
        Preference BeforeUse,
        Preference AfterUse,
        Preference OtherListener,
        Result[] Attempts,
        Lookup[] OutboundCalls,
        Subject[] EmbeddedReads,
        int TagWrites);

    /// <summary>Checks the default and configured sources, the exact requested workflow, and how the result is presented for review.</summary>
    internal static void Verify(Observation expected, Observation actual)
    {
        Assert.True(expected.DefaultPreference == actual.DefaultPreference, "Settings must default to MusicBrainz for a new listener.");
        Assert.True(expected.VisibleProviders.OrderBy(provider => provider.Id, StringComparer.Ordinal)
            .SequenceEqual(actual.VisibleProviders.OrderBy(provider => provider.Id, StringComparer.Ordinal)),
            "Settings must show the configured providers and their exact supported lookup capabilities.");
        Assert.True(expected.BeforeUse == actual.BeforeUse && expected.AfterUse == actual.AfterUse && expected.OtherListener == actual.OtherListener,
            "The accepted preference must persist by listener and one-time recovery must preserve it.");
        Assert.True(expected.Attempts.Length == actual.Attempts.Length, "Every consumer request must appear in the observed workflow.");
        for (var index = 0; index < expected.Attempts.Length; index++)
        {
            var planned = expected.Attempts[index];
            var result = actual.Attempts[index];
            Assert.True(planned.Lookup == result.Lookup && string.Equals(planned.VisibleProvider, result.VisibleProvider, StringComparison.Ordinal),
                "The visible provider, required capability, and exact consumer subject must match the chosen source.");
            Assert.True(planned.Status == result.Status && string.Equals(planned.Title, result.Title, StringComparison.Ordinal) &&
                planned.Alternatives.SequenceEqual(result.Alternatives),
                "Unsupported lookups must show recovery choices and successful lookups must preserve data for review.");
        }
        Assert.True(expected.OutboundCalls.SequenceEqual(actual.OutboundCalls),
            "Only authorized supported lookups may make outbound requests. Embedded and unsupported paths must make zero calls.");
        Assert.True(expected.EmbeddedReads.SequenceEqual(actual.EmbeddedReads), "Embedded lookup must read only the requested local media.");
        Assert.True(expected.TagWrites == actual.TagWrites, "Looking up metadata must preserve tags until a separate review is accepted.");
    }
}
