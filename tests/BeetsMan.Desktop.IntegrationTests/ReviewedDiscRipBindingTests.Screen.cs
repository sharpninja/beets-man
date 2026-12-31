using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using BeetsMan.Desktop.Application.MediaJobs;
using BeetsMan.Desktop.Application.MetadataProviders;
using BeetsMan.Desktop.IntegrationTests;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using BeetsMan.Testing;
using CommunityToolkit.Mvvm.Input;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BeetsMan.Desktop.Tests;

[Collection(RemoteControlTestApp.CollectionName)]
public sealed partial class ReviewedDiscRipBindingTests
{
    /// <summary>Drives the Library's Add music action through the actual CD release review and verified output.</summary>
    /// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-rip-tagged-disc and TEST-MEDIAWORKFLOW-001#ac-mock-then-bind verify the shared grid, metadata edits, and partial publication action.</remarks>
    /// <remarks>2026-12-30: Join the actual commands before checking publication and tearing down the fixture for TEST-MEDIAWORKFLOW-001#ac-mounted-disc-job-lifetime.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LibraryMediaDialogReviewsAndPublishesExactCdTracks(bool interrupted)
    {
        var token = TestContext.Current.CancellationToken;
        var harness = new OpticalHarness("Linux");
        harness.Metadata.Partial = interrupted;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await RunWithDiscCleanupAsync(async () =>
        {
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
                await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, _) =>
                {
                    var screen = new DiscScreen(client, headers, token);
                    await RunWithDiscCleanupAsync(async () =>
                    {
                        var expected = await ReviewDiscOnScreenAsync(screen, model, window, interrupted);
                        await PublishDiscOnScreenAsync(screen, model, harness, expected, window, interrupted);
                    }, () => DrainDiscCommandsAsync(model));
                }, token, allowedProperties: ["Text", "SelectedIndex"], maxSnapshotBytes: 16 * 1024 * 1024);
                return true;
            }, token);
        }, harness.DisposeScreenAsync);
    }

    /// <summary>Joins the requested cleanup on success and preserves both failures when cleanup also fails.</summary>
    /// <remarks>2026-12-30: Retain the original CD observation for TEST-MEDIAWORKFLOW-001#ac-mounted-disc-job-lifetime.</remarks>
    private static async Task RunWithDiscCleanupAsync(Func<Task> action, Func<Task> cleanup)
    {
        try { await action().ConfigureAwait(true); }
        catch (Exception failure)
        {
            try { await cleanup().ConfigureAwait(true); }
            catch (Exception cleanupFailure)
            {
                throw new AggregateException("The CD screen workflow and its cleanup both failed.", failure, cleanupFailure);
            }
            throw;
        }
        await cleanup().ConfigureAwait(true);
    }

    /// <summary>Stops and joins any pending jobs before the mounted window and owned storage close.</summary>
    /// <remarks>2026-12-30: Keep the native worker, publication command and store lifetimes ordered for TEST-MEDIAWORKFLOW-001#ac-mounted-disc-job-lifetime.</remarks>
    private static async Task DrainDiscCommandsAsync(MediaJobViewModel model)
    {
        foreach (var command in new IAsyncRelayCommand[] { model.ReviewRipCommand, model.RunJobCommand, model.KeepVerifiedTracksCommand })
        {
            if (command.ExecutionTask is not { IsCompleted: false } pending)
                continue;
            command.Cancel();
            try { await pending; }
            catch (OperationCanceledException) when (pending.IsCanceled) { }
        }
    }

    private static async Task<ReviewedDiscRipAssertions.Tag[]> ReviewDiscOnScreenAsync(
        DiscScreen screen, MediaJobViewModel model, Window window, bool interrupted)
    {
        await screen.ClickAsync("Library.MediaJobs");
        await screen.ClickAsync("Media.Source.Disc");
        await screen.WaitStateAsync("one available CD drive", () => model.Drives.Length == 1,
            () => $"drives={model.Drives.Length}, {DescribeDiscFailure(model)}");
        await screen.ClickAsync("Media.Disc.Lookup");
        await screen.WaitStateAsync("CD metadata candidates", () => model.DiscMetadata?.Candidates.Length == (interrupted ? 1 : 2),
            () => $"lookup={model.DiscMetadata?.Status}, candidates={model.DiscMetadata?.Candidates.Length}, {DescribeDiscFailure(model)}");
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
        await screen.WaitStateAsync("CD encoding runtime", () => model.Runtime is not null,
            () => $"runtime present={model.Runtime is not null}, {DescribeDiscFailure(model)}");
        var flac = model.Runtime!.Encodings
            .Select((choice, index) => (Choice: choice, Index: index))
            .Single(option => option.Choice.Encoder == "flac").Index;
        await screen.SetAsync("Media.Disc.Encoding", "SelectedIndex", flac.ToString(System.Globalization.CultureInfo.InvariantCulture));
        await screen.SetAsync("Media.Disc.OutputDirectory", "Text", harness.ScreenOutput);
        RemoteControlIntegrationTests.CaptureEvidence(window, $"media-cd-{name}-encoding.png");
        if (interrupted)
            harness.Disc.Fault = "interrupt";
        await screen.ClickAsync("Media.Disc.Start");
        await screen.CompleteCommandAsync(model.RunJobCommand, "CD execution", () => DescribeDiscJob(model));
        if (interrupted)
        {
            Assert.True(model.Job?.State == MediaJobState.Interrupted, DescribeDiscJob(model));
            Assert.Empty(model.Job!.Published);
            var staged = Assert.Single(model.Job.StagedDiscFiles);
            Assert.True(File.Exists(staged.StagedPath));
            Assert.False(File.Exists(staged.Output.Path));
            Assert.Equal(2, model.Job.InterruptedDiscTrack);
            await screen.AssertDescendantTextAsync("Media.Job.Outputs", [expected[0].Title, "Verified in staging",
                expected[1].Title, "Incomplete staging file discarded"], absent: "Media.Job.Cancel");
            RemoteControlIntegrationTests.CaptureEvidence(window, "media-cd-partial-interrupted.png");
            await screen.ClickAsync("Media.Job.PublishVerified");
            await screen.CompleteCommandAsync(model.KeepVerifiedTracksCommand, "verified CD publication", () => DescribeDiscJob(model));
        }

        Assert.True(model.Job?.State == MediaJobState.Published, DescribeDiscJob(model));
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

    private static string DescribeDiscJob(MediaJobViewModel model) =>
        $"job={model.Job?.State.ToString() ?? "none"}, diagnostic={model.Job?.Diagnostic ?? "none"}, " +
        $"writing={model.IsWriting}, {DescribeDiscFailure(model)}";

    private static string DescribeDiscFailure(MediaJobViewModel model) =>
        $"presentation outcome={model.Failure?.Kind.ToString() ?? "none"}/{model.Failure?.Code ?? "none"}";

    private sealed class DiscScreen(RemoteControl.RemoteControlClient client, Metadata headers, CancellationToken token)
    {
        private static readonly TimeSpan OperationBudget = TimeSpan.FromSeconds(15);
        private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(35);

        internal async Task ClickAsync(string id)
        {
            var node = await FindAsync(id);
            var response = await InvokeAsync($"click '{id}'", deadline =>
                client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, deadline, token));
            Assert.True(response.Succeeded, response.Message);
        }

        internal async Task SetAsync(string id, string property, string value)
        {
            var node = await FindAsync(id);
            var response = await InvokeAsync($"set '{id}.{property}'", deadline =>
                client.SetPropertyAsync(new SetPropertyRequest { NodeId = node.Id, PropertyName = property, Value = value },
                    headers, deadline, token));
            Assert.True(response.Succeeded, response.Message);
        }

        internal async Task FocusAsync(string id)
        {
            var node = await FindAsync(id);
            var response = await InvokeAsync($"focus '{id}'", deadline =>
                client.InvokeFocusAsync(new InvokeFocusRequest { NodeId = node.Id }, headers, deadline, token));
            Assert.True(response.Succeeded, response.Message);
        }

        internal async Task AssertUnclippedAsync(string id)
        {
            var node = await FindAsync(id);
            var snapshot = await SnapshotAsync($"bounds of '{id}'");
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

        internal async Task WaitStateAsync(string description, Func<bool> ready, Func<string> describe)
        {
            var wait = new ScreenWait(description);
            while (wait.Remaining > TimeSpan.Zero)
            {
                token.ThrowIfCancellationRequested();
                if (ready())
                    return;
                wait.LastObservation = describe();
                await DelayPollAsync(wait);
            }

            token.ThrowIfCancellationRequested();
            throw wait.Timeout();
        }

        /// <summary>Waits for the gesture to launch a command and then joins its actual completion task.</summary>
        /// <remarks>2026-12-30: The UI observation budget covers the gesture handoff, while FFmpeg work follows its command cancellation and completion contract for TEST-MEDIAWORKFLOW-001#ac-mounted-disc-job-lifetime.</remarks>
        internal async Task CompleteCommandAsync(IAsyncRelayCommand command, string description, Func<string> describe)
        {
            await WaitStateAsync(description, () => command.ExecutionTask is not null, describe);
            await Assert.IsAssignableFrom<Task>(command.ExecutionTask).WaitAsync(token);
        }

        internal async Task AssertDescendantTextAsync(string id, string[] expected, string? absent = null)
        {
            var wait = new ScreenWait($"'{id}' contains [{string.Join(", ", expected)}]" +
                (absent is null ? "" : $" and '{absent}' is hidden"));
            while (wait.Remaining > TimeSpan.Zero)
            {
                var snapshot = await SnapshotAsync(id, wait);
                if (snapshot.Nodes.FirstOrDefault(node => node.IsVisible &&
                    string.Equals(node.AutomationId, id, StringComparison.Ordinal)) is { } control)
                {
                    var nodes = snapshot.Nodes.ToDictionary(node => node.Id, StringComparer.Ordinal);
                    var observed = snapshot.Nodes.Where(node => node.IsVisible && IsWithin(node, control.Id, nodes)).Select(Text).ToArray();
                    var unexpectedVisible = absent is not null && snapshot.Nodes.Any(node => node.IsVisible &&
                        string.Equals(node.AutomationId, absent, StringComparison.Ordinal));
                    if (expected.All(value => observed.Contains(value, StringComparer.Ordinal)) && !unexpectedVisible)
                        return;
                    wait.LastObservation = $"text=[{string.Join(", ", observed)}], unexpected control visible={unexpectedVisible}";
                }
                else
                {
                    wait.LastObservation = $"'{id}' is missing or hidden";
                }
                await DelayPollAsync(wait);
            }

            token.ThrowIfCancellationRequested();
            Assert.Fail(wait.Timeout().Message);
        }

        private async Task<TreeNode> FindAsync(string id)
        {
            var wait = new ScreenWait($"'{id}' visible and enabled");
            while (wait.Remaining > TimeSpan.Zero)
            {
                var tree = await SnapshotAsync(id, wait);
                if (tree.Nodes.FirstOrDefault(node => node.IsVisible && node.IsEnabled &&
                    string.Equals(node.AutomationId, id, StringComparison.Ordinal)) is { } found)
                    return found;
                wait.LastObservation = $"'{id}' is missing, hidden, or disabled";
                await DelayPollAsync(wait);
            }

            token.ThrowIfCancellationRequested();
            throw wait.Timeout();
        }

        internal Task<TreeSnapshot> SnapshotAsync(string subject) => SnapshotAsync(subject, null);

        private Task<TreeSnapshot> SnapshotAsync(string subject, ScreenWait? wait) =>
            InvokeAsync($"snapshot for {subject}", deadline =>
                client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token), wait);

        private async Task<T> InvokeAsync<T>(string operation, Func<DateTime, AsyncUnaryCall<T>> call, ScreenWait? parent = null)
        {
            token.ThrowIfCancellationRequested();
            var rpc = new ScreenWait(operation);
            var remaining = Min(rpc.Remaining, parent?.Remaining ?? OperationBudget);
            if (remaining <= TimeSpan.Zero)
                throw (parent ?? rpc).Timeout();

            try
            {
                using var response = call(DateTime.UtcNow + remaining);
                return await response.ResponseAsync;
            }
            catch (RpcException error) when (error.StatusCode is StatusCode.DeadlineExceeded or StatusCode.Cancelled)
            {
                token.ThrowIfCancellationRequested();
                if (error.StatusCode == StatusCode.Cancelled)
                    throw;

                rpc.LastObservation = error.Status.Detail;
                var timeout = rpc.Timeout(error);
                throw parent?.Timeout(timeout) ?? timeout;
            }
        }

        private Task DelayPollAsync(ScreenWait wait)
        {
            var remaining = wait.Remaining;
            return remaining > TimeSpan.Zero ? Task.Delay(Min(remaining, PollInterval), token) : Task.CompletedTask;
        }

        private static TimeSpan Min(TimeSpan left, TimeSpan right) => left <= right ? left : right;

        private sealed class ScreenWait(string description)
        {
            private readonly long started = Stopwatch.GetTimestamp();
            internal TimeSpan Remaining => OperationBudget - Stopwatch.GetElapsedTime(started);
            internal string LastObservation { get; set; } = "none";

            internal TimeoutException Timeout(Exception? cause = null)
            {
                var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                var detail = cause is null ? "" : $" {cause.Message}";
                return new TimeoutException(
                    $"Timed out waiting for {description} after {elapsed:F0} ms. Last observation: {LastObservation}.{detail}", cause);
            }
        }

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
