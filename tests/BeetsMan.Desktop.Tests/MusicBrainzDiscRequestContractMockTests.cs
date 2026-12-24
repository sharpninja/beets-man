using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

/// <summary>Proves the MusicBrainz disc request assertions against independently observed wire shapes.</summary>
/// <remarks>2026-12-24: FR-MEDIAWORKFLOW-001#ac-explicit-provider and TEST-MEDIAWORKFLOW-001 cover the supported disc includes and reject unsupported forms.</remarks>
public sealed class MusicBrainzDiscRequestContractMockTests
{
    private const string DiscId = "123456789012345678901234567-";
    private const string Request = "https://metadata.test/ws/2/discid/" + DiscId;

    /// <summary>Accepts the include set whose public response already contains the disc and tracks.</summary>
    [Fact]
    public void AcceptsSupportedDiscLookupRequest() =>
        MusicBrainzDiscRequestAssertions.Verify(new Uri(Request + "?fmt=json&inc=recordings+artist-credits&cdstubs=no"), DiscId);

    /// <summary>Rejects the two include sets rejected by MusicBrainz and missing CD stub suppression.</summary>
    [Theory]
    [InlineData("?fmt=json&inc=recordings+artist-credits+discids&cdstubs=no")]
    [InlineData("?fmt=json&inc=releases+recordings+artist-credits+discids&cdstubs=no")]
    [InlineData("?fmt=json&inc=recordings+artist-credits")]
    public void RejectsUnsupportedDiscLookupRequest(string query) =>
        Assert.ThrowsAny<XunitException>(() => MusicBrainzDiscRequestAssertions.Verify(new Uri(Request + query), DiscId));
}

/// <summary>Verifies the MusicBrainz disc request contract in the mock controls and bound HTTP fixture.</summary>
/// <remarks>2026-12-24: FR-MEDIAWORKFLOW-001#ac-explicit-provider and TEST-MEDIAWORKFLOW-001 keep explicit medium membership and recorded credits.</remarks>
internal static class MusicBrainzDiscRequestAssertions
{
    /// <summary>Requires the approved parameters for exact disc identification.</summary>
    /// <remarks>2026-12-24: MusicBrainz returns disc membership for the supported recordings and artist-credits include set.</remarks>
    internal static void Verify(Uri uri, string discId)
    {
        Assert.Equal($"/ws/2/discid/{discId}", uri.AbsolutePath);
        var parameters = Uri.UnescapeDataString(uri.Query).TrimStart('?').Split('&').Order(StringComparer.Ordinal);
        Assert.Equal(["cdstubs=no", "fmt=json", "inc=recordings+artist-credits"], parameters);
    }
}
