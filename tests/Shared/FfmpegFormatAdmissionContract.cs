using Xunit;
using static BeetsMan.Testing.FfmpegPairReadinessAssertions;

namespace BeetsMan.Testing;

/// <summary>Shared scenarios and observations for admitting a usable encoder/muxer pair.</summary>
/// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-runtime-capabilities, ac-wix-ffmpeg, TR-MEDIAWORKFLOW-ARCH-001#ac-contract and TEST-MEDIAWORKFLOW-001#ac-mock-then-bind require matching encoder/muxer combinations.</remarks>
internal static class FfmpegFormatAdmissionContract
{
    internal const string FinalDiscoveryFailure = "compatible-encoder-discovery-failed";
    internal sealed record Listings(string[] Encoders, string[] Muxers);
    internal sealed record ObservedListings(string Encoder, Listings Availability);
    internal sealed record Scenario(string Route, Listings Incompatible)
    {
        internal bool IsDesktop => string.Equals(Route, "desktop", StringComparison.Ordinal);
        internal bool IsReuse => string.Equals(Route, "reuse", StringComparison.Ordinal);
        internal bool UsesArchive => !IsDesktop && !IsReuse;
    }

    internal sealed record Evidence(Pair Incompatible, Pair Supported, Pair? Retained, Observation Result,
        Observation? Retried, ObservedListings[] InitialReads, ObservedListings[] RetryReads,
        string[] Encodings, string[] StreamCopies, string[] Sources);

    internal static Listings Valid { get; } = new(["flac"], ["flac", "mp3"]);

    internal static Scenario Create(string route, string encoderCase) =>
        new(route, encoderCase switch
        {
            "unrelated" => new(["libvorbis"], ["flac"]),
            "crossed" => new(["flac"], ["mp3"]),
            _ => throw new ArgumentOutOfRangeException(nameof(encoderCase))
        });

    internal static void VerifyResult(Scenario scenario, Evidence actual)
    {
        if (scenario.UsesArchive)
        {
            Verify(null, actual.Retained, FinalDiscoveryFailure, false, 1, actual.Result);
            Verify(actual.Supported, actual.Retained, null, false, 1, Assert.IsType<Observation>(actual.Retried));
            Assert.Equal([scenario.Route, scenario.Route], actual.Sources);
            VerifyReads(actual.InitialReads, (actual.Retained!.Encoder, scenario.Incompatible), (actual.Incompatible.Encoder, scenario.Incompatible));
            VerifyReads(actual.RetryReads, (actual.Retained.Encoder, scenario.Incompatible), (actual.Supported.Encoder, Valid));
            return;
        }

        var retained = scenario.IsReuse ? actual.Supported : null;
        Verify(actual.Supported, retained, null, scenario.IsReuse, 0, actual.Result);
        Assert.Empty(actual.Sources);
        Assert.Null(actual.Retried);
        if (scenario.IsDesktop)
        {
            Assert.Equal(["flac:flac"], actual.Encodings);
            Assert.Equal(["flac:flac", "mp3:mp3"], actual.StreamCopies);
            VerifyReads(actual.InitialReads, (actual.Incompatible.Encoder, scenario.Incompatible), (actual.Supported.Encoder, Valid));
        }
        else
        {
            VerifyReads(actual.InitialReads, (actual.Incompatible.Encoder, scenario.Incompatible), (actual.Supported.Encoder, Valid),
                (actual.Incompatible.Encoder, scenario.Incompatible), (actual.Supported.Encoder, Valid));
        }
        Assert.Empty(actual.RetryReads);
    }

    private static void VerifyReads(ObservedListings[] actual, params (string Encoder, Listings Availability)[] expected)
    {
        Assert.Equal(expected.Length, actual.Length);
        for (var index = 0; index < expected.Length; index++)
        {
            Assert.Equal(expected[index].Encoder, actual[index].Encoder);
            Assert.Equal(expected[index].Availability.Encoders, actual[index].Availability.Encoders);
            Assert.Equal(expected[index].Availability.Muxers, actual[index].Availability.Muxers);
        }
    }
}
