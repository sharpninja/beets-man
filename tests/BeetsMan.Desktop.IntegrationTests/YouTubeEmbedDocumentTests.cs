using BeetsMan.Desktop.Views;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Checks the document used by the native embedded player without retrieving provider media.</summary>
/// <remarks>2026-12-29: Verify the player authority and controls for FR-MUSICVIDEO-001#ac-video-choice.</remarks>
public sealed class YouTubeEmbedDocumentTests
{
    /// <summary>Verifies that the document uses the supported player and correlates only its own lifecycle events.</summary>
    [Fact]
    public void DocumentRetainsProviderControlsAndReportsOnlyItsOwnAttempt()
    {
        var attempt = Guid.NewGuid();
        const string video = "fixture_001";
        var document = YouTubeVideoAttempt.BuildDocument(video, attempt);
        Assert.Contains("https://www.youtube.com/iframe_api", document, StringComparison.Ordinal);
        Assert.Contains($"videoId: '{video}'", document, StringComparison.Ordinal);
        Assert.Contains("controls: 1, autoplay: 0", document, StringComparison.Ordinal);
        Assert.Contains($"{attempt:N}/", document, StringComparison.Ordinal);
        Assert.Contains("onAutoplayBlocked", document, StringComparison.Ordinal);
        Assert.Contains("YT.PlayerState.ENDED", document, StringComparison.Ordinal);
        Assert.Contains("window.beetsPause", document, StringComparison.Ordinal);
        Assert.Contains("window.beetsResume", document, StringComparison.Ordinal);
        Assert.Contains("YT.PlayerState.PAUSED", document, StringComparison.Ordinal);
        Assert.Contains("intersectionRatio > 0.5", document, StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => YouTubeVideoAttempt.BuildDocument("https://example.invalid", attempt));
    }
}
