using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using BeetsMan.Desktop.Application.MediaJobs;
using BeetsMan.Desktop.Application.MetadataProviders;
using BeetsMan.Desktop.IntegrationTests;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using BeetsMan.Testing;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BeetsMan.Desktop.Tests;

[Collection(RemoteControlTestApp.CollectionName)]
public sealed partial class ReviewedDiscRipBindingTests
{
    /// <summary>Drives the Library's Add music action through the actual CD release review and verified output.</summary>
    /// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc and TEST-MEDIAWORKFLOW-001#ac-mock-then-bind verify the shared grid, metadata edits, and partial publication action.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LibraryMediaDialogReviewsAndPublishesExactCdTracks(bool interrupted)
    {
        var token = TestContext.Current.CancellationToken;
        using var harness = new OpticalHarness("Linux");
        harness.Metadata.Partial = interrupted;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var services = new PresentationServices(harness.Routes, new AvaloniaUiScheduler());
            var playback = new PlaybackPresentation(Guid.NewGuid());
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var playlist = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback, Guid.NewGuid());
            using var shell = new ShellViewModel(services, Guid.NewGuid());
            using var model = new MediaJobViewModel(services, Guid.NewGuid());
            var content = new LibraryView(library, playlist, shell: shell, mediaJobs: model,
                mediaImportTarget: () => OpticalHarness.ImportTarget, mediaLogger: NullLogger.Instance);
            var window = new Window { Content = content, Width = 1280, Height = 900 };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
            {
                var screen = new DiscScreen(client, headers, deadline, token);
                var expected = await ReviewDiscOnScreenAsync(screen, model, window, interrupted);
                await PublishDiscOnScreenAsync(screen, model, harness, expected, window, interrupted);
            }, token, allowedProperties: ["Text", "SelectedIndex"], maxSnapshotBytes: 16 * 1024 * 1024);
            return true;
        }, token);
    }

    private static async Task<ReviewedDiscRipAssertions.Tag[]> ReviewDiscOnScreenAsync(
        DiscScreen screen, MediaJobViewModel model, Window window, bool interrupted)
    {
        await screen.ClickAsync("Library.MediaJobs");
        await screen.ClickAsync("Media.Source.Disc");
        await screen.WaitStateAsync(() => model.Drives.Length == 1);
        await screen.ClickAsync("Media.Disc.Lookup");
        await screen.WaitStateAsync(() => model.DiscMetadata?.Candidates.Length == (interrupted ? 1 : 2));
        Assert.Equal(MetadataProviderPreferences.MusicBrainz, model.DiscMetadata!.Provider.Id);
        if (interrupted)
            Assert.Equal(1, Assert.Single(Assert.Single(model.DiscMetadata.Candidates).Tracks).Number);
        else
            await screen.SetAsync("Media.Disc.Release", "SelectedIndex", "1");
        var name = interrupted ? "partial" : "reissue";
        RemoteControlIntegrationTests.CaptureEvidence(window, $"media-cd-{name}-lookup.png");
        await screen.ClickAsync("Media.Disc.ReviewRelease");

        var expected = ApprovedTags(reissue: !interrupted);
        await screen.AssertDescendantTextAsync("Media.Disc.Release", [$"{expected[0].Album} · {expected[0].AlbumArtist}"]);
        if (interrupted)
        {
            await screen.FocusAsync("Media.Disc.ApplyTrack");
            await screen.AssertUnclippedAsync("Media.Disc.ApplyTrack");
            RemoteControlIntegrationTests.CaptureEvidence(window, "media-cd-partial-missing-tags.png");
            expected[1] = expected[1] with { Title = "Full Tide (Reviewed)" };
            await screen.SetAsync("Media.Disc.Track02.Title", "Text", expected[1].Title);
            await screen.SetAsync("Media.Disc.Track02.Artist", "Text", expected[1].Artist);
            await screen.SetAsync("Media.Disc.Track02.Album", "Text", expected[1].Album);
            await screen.SetAsync("Media.Disc.Track02.AlbumArtist", "Text", expected[1].AlbumArtist);
            await screen.ClickAsync("Media.Disc.ApplyTrack");
        }

        await screen.AssertDescendantTextAsync("Media.Disc.Tracks", [expected[0].Title, expected[1].Title, expected[1].Artist, expected[1].Album]);
        RemoteControlIntegrationTests.CaptureEvidence(window, $"media-cd-{name}-reviewed-grid.png");
        return expected;
    }

    private static async Task PublishDiscOnScreenAsync(DiscScreen screen, MediaJobViewModel model, OpticalHarness harness,
        ReviewedDiscRipAssertions.Tag[] expected, Window window, bool interrupted)
    {
        var name = interrupted ? "partial" : "reissue";
        await screen.ClickAsync("Media.Disc.ChooseEncoding");
        await screen.WaitStateAsync(() => model.Runtime is not null);
        var flac = model.Runtime!.Encodings
            .Select((choice, index) => (Choice: choice, Index: index))
            .Single(option => option.Choice.Encoder == "flac").Index;
        await screen.SetAsync("Media.Disc.Encoding", "SelectedIndex", flac.ToString(System.Globalization.CultureInfo.InvariantCulture));
        await screen.SetAsync("Media.Disc.OutputDirectory", "Text", harness.ScreenOutput);
        RemoteControlIntegrationTests.CaptureEvidence(window, $"media-cd-{name}-encoding.png");
        if (interrupted)
            harness.Disc.Fault = "interrupt";
        await screen.ClickAsync("Media.Disc.Start");
        if (interrupted)
        {
            await screen.WaitStateAsync(() => model.Job?.State == MediaJobState.Interrupted);
            Assert.Empty(model.Job!.Published);
            var staged = Assert.Single(model.Job.StagedDiscFiles);
            Assert.True(File.Exists(staged.StagedPath));
            Assert.False(File.Exists(staged.Output.Path));
            Assert.Equal(2, model.Job.InterruptedDiscTrack);
            await screen.AssertDescendantTextAsync("Media.Job.Outputs", [expected[0].Title, "Verified in staging",
                expected[1].Title, "Incomplete staging file discarded"], absent: "Media.Job.Cancel");
            RemoteControlIntegrationTests.CaptureEvidence(window, "media-cd-partial-interrupted.png");
            await screen.ClickAsync("Media.Job.PublishVerified");
        }

        await screen.WaitStateAsync(() => model.Job?.State == MediaJobState.Published);
        var done = Assert.IsType<MediaJob>(model.Job);
        Assert.Equal(OpticalHarness.Encoding, done.Encoding);
        Assert.Equal(new(MetadataProviderPreferences.MusicBrainz,
            (interrupted ? ReviewedDiscRipAssertions.OriginalId : ReviewedDiscRipAssertions.ReissueId).ToString("D")), done.Disc!.Metadata);
        Assert.Equal(expected.Select(ConvertTags), done.Disc.Tracks.Select(track => track.Tags));
        Assert.Equal(interrupted ? 1 : 2, done.Published.Length);
        for (var index = 0; index < done.Published.Length; index++)
        {
            var output = done.Published[index];
            Assert.Equal(Path.Combine(harness.ScreenOutput, ReviewedDiscRipAssertions.FileName(expected[index])), output.Path);
        }
        await screen.AssertDescendantTextAsync("Media.Job.Outputs", [.. expected.Take(done.Published.Length).Select(track => track.Title),
            "Published and verified"], absent: "Media.Job.Cancel");
        RemoteControlIntegrationTests.CaptureEvidence(window, $"media-cd-{name}-published.png");
        for (var index = 0; index < done.Published.Length; index++)
            await harness.VerifyFile(done, done.Published[index], expected[index], harness.Disc.SourceDigests[index]);
        var persisted = Success(await harness.Query(new GetMediaJob(done.JobId)));
        Assert.Equal(done.Disc.Metadata, persisted.Disc!.Metadata);
        Assert.Equal(done.Published, persisted.Published);
        Assert.Empty(Directory.GetFiles(harness.NativeRoot));
    }

    private sealed class DiscScreen(RemoteControl.RemoteControlClient client, Metadata headers, DateTime deadline, CancellationToken token)
    {
        internal async Task ClickAsync(string id)
        {
            var node = await FindAsync(id);
            var response = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, deadline, token);
            Assert.True(response.Succeeded, response.Message);
        }

        internal async Task SetAsync(string id, string property, string value)
        {
            var node = await FindAsync(id);
            var response = await client.SetPropertyAsync(new SetPropertyRequest { NodeId = node.Id, PropertyName = property, Value = value },
                headers, deadline, token);
            Assert.True(response.Succeeded, response.Message);
        }

        internal async Task FocusAsync(string id)
        {
            var node = await FindAsync(id);
            var response = await client.InvokeFocusAsync(new InvokeFocusRequest { NodeId = node.Id }, headers, deadline, token);
            Assert.True(response.Succeeded, response.Message);
        }

        internal async Task AssertUnclippedAsync(string id)
        {
            var node = await FindAsync(id);
            var snapshot = await SnapshotAsync();
            var nodes = snapshot.Nodes.ToDictionary(item => item.Id, StringComparer.Ordinal);
            Assert.True(nodes.TryGetValue(node.Id, out var current), $"The focused {id} button was redrawn before measuring.");
            var bounds = current!.AbsoluteBounds;
            var outer = current;
            while (nodes.TryGetValue(outer.ParentId, out var parent))
            {
                if (string.IsNullOrEmpty(parent.ParentId) || parent.Properties.Any(property =>
                    property.Name == "ClipToBounds" && property.Value == bool.TrueString))
                {
                    var visible = parent.AbsoluteBounds;
                    Assert.True(bounds.Y >= visible.Y - 1 && bounds.Y + bounds.Height <= visible.Y + visible.Height + 1,
                        $"Focus did not scroll {id} into the visible dialog area.");
                }
                outer = parent;
            }
        }

        internal async Task WaitStateAsync(Func<bool> ready)
        {
            while (DateTime.UtcNow < deadline)
            {
                if (ready())
                    return;
                await Task.Delay(35, token);
            }
            throw new TimeoutException("The CD workspace did not display the expected job or review state.");
        }

        internal async Task AssertDescendantTextAsync(string id, string[] expected, string? absent = null)
        {
            var observed = Array.Empty<string>();
            while (DateTime.UtcNow < deadline)
            {
                var snapshot = await SnapshotAsync();
                if (snapshot.Nodes.FirstOrDefault(node => node.IsVisible &&
                    string.Equals(node.AutomationId, id, StringComparison.Ordinal)) is { } control)
                {
                    var nodes = snapshot.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
                    observed = snapshot.Nodes.Where(node => node.IsVisible && IsWithin(node, control.Id, nodes)).Select(Text).ToArray();
                    if (expected.All(value => observed.Contains(value, StringComparer.Ordinal)) &&
                        (absent is null || !snapshot.Nodes.Any(node => node.IsVisible && string.Equals(node.AutomationId, absent, StringComparison.Ordinal))))
                        return;
                }
                await Task.Delay(35, token);
            }
            Assert.Fail($"The CD control '{id}' did not contain [{string.Join(", ", expected)}]. Observed [{string.Join(", ", observed)}].");
        }

        private async Task<TreeNode> FindAsync(string id)
        {
            while (DateTime.UtcNow < deadline)
            {
                var tree = await SnapshotAsync();
                if (tree.Nodes.FirstOrDefault(node => node.IsVisible && node.IsEnabled &&
                    string.Equals(node.AutomationId, id, StringComparison.Ordinal)) is { } found)
                    return found;
                await Task.Delay(35, token);
            }
            throw new TimeoutException($"The CD action '{id}' did not become visible and enabled.");
        }

        private async Task<TreeSnapshot> SnapshotAsync() =>
            await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);

        private static string Text(TreeNode node) =>
            node.Properties.FirstOrDefault(property => property.Name == "Text")?.Value ?? node.AutomationName;

        private static bool IsWithin(TreeNode node, string grid, Dictionary<string, TreeNode> nodes)
        {
            while (nodes.TryGetValue(node.ParentId, out var parent))
            {
                if (string.Equals(parent.Id, grid, StringComparison.Ordinal))
                    return true;
                node = parent;
            }
            return false;
        }
    }
}
