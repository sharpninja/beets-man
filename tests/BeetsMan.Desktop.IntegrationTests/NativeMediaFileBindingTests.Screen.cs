using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using BeetsMan.Desktop.Application.MediaJobs;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Tests;
using BeetsMan.Desktop.Views;
using Grpc.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class NativeMediaFileBindingTests
{
    /// <summary>Drives the Library's Add music workflow through the production media dialog and an actual FFmpeg transcode.</summary>
    /// <remarks>2026-12-13: FR-MEDIAWORKFLOW-001#ac-convert-extract and TEST-MEDIAWORKFLOW-001#ac-mock-then-bind preserve visible source, verified output and reopened result.</remarks>
    /// <remarks>2026-12-31: Join mounted conversion commands before asserting publication or closing the fixture for TEST-MEDIAWORKFLOW-001#ac-mounted-conversion-job-lifetime.</remarks>
    [Fact]
    public async Task LibraryMediaDialogCreatesAndReopensVerifiedConversion()
    {
        var token = TestContext.Current.CancellationToken;
        var fixture = new Fixture();
        await RemoteControlIntegrationTests.RunWithCleanupAsync(async () =>
        {
            var tool = Accepted(await fixture.Worker.InspectRuntimeAsync(token).ConfigureAwait(true));
            var input = fixture.PathFor("library-source.wav");
            await Fixture.GenerateAsync(tool.Executable, ["-f", "lavfi", "-i", "sine=frequency=700:sample_rate=44100",
                "-t", "0.4", "-metadata", "title=Night Drive", "-c:a", "pcm_s16le", input], token).ConfigureAwait(true);
            var original = await File.ReadAllBytesAsync(input, token).ConfigureAwait(true);
            using var store = fixture.OpenStore();
            var routes = fixture.Routes(store);
            var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
            await session.Dispatch(async () =>
            {
                var services = new PresentationServices(routes, new AvaloniaUiScheduler());
                var playback = new PlaybackPresentation(Guid.NewGuid());
                using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
                using var playlist = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback, Guid.NewGuid());
                using var shell = new ShellViewModel(services, Guid.NewGuid());
                using var model = new MediaJobViewModel(services, Guid.NewGuid());
                var view = new LibraryView(library, playlist, shell: shell, mediaJobs: model, mediaImportTarget: () => null,
                    mediaLogger: NullLogger.Instance);
                var window = new Window { Content = view, Width = 1280, Height = 900 };
                await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, (client, headers, _) =>
                {
                    var remote = new ScreenControls(client, headers, token);
                    return RemoteControlIntegrationTests.RunWithCleanupAsync(
                        () => ConvertAndReopenAsync(remote, model, input, window, token),
                        () => RemoteControlIntegrationTests.DrainCommandsAsync(model.InspectSourceCommand,
                            model.ReviewConversionCommand, model.RunJobCommand, model.OpenJobCommand));
                }, token, allowedProperties: ["Text"]);
                return true;
            }, token);
            Assert.Equal(original, await File.ReadAllBytesAsync(input, token).ConfigureAwait(true));
        }, () =>
        {
            fixture.Dispose();
            return Task.CompletedTask;
        });
    }

    /// <summary>Waits for the conversion gesture, joins the actual job, and checks verified publication and history.</summary>
    /// <remarks>2026-12-31: TEST-MEDIAWORKFLOW-001#ac-mounted-conversion-job-lifetime keeps the gesture wait separate from FFmpeg execution.</remarks>
    private static async Task ConvertAndReopenAsync(ScreenControls remote, MediaJobViewModel model, string input, Window window,
        CancellationToken token)
    {
        await remote.ClickAsync("Library.MediaJobs");
        await remote.ClickAsync("Media.Source.Audio");
        await remote.WaitAsync("FFmpeg runtime", () => model.Runtime is not null);
        await remote.SetTextAsync("Media.File.Source", input);
        await remote.ClickAsync("Media.File.Inspect");
        await remote.WaitAsync("inspected audio source", () => string.Equals(model.Source?.FullPath, input, StringComparison.Ordinal));
        RemoteControlIntegrationTests.CaptureEvidence(window, "media-audio-conversion-review.png");
        await remote.ClickAsync("Media.File.Start");
        await remote.WaitAsync("conversion command", () => model.RunJobCommand.ExecutionTask is not null,
            () => $"Job={model.Job?.State}; diagnostic={model.Job?.Diagnostic}; failure={model.Failure?.Code}; writing={model.IsWriting}.");
        await Assert.IsAssignableFrom<Task>(model.ReviewConversionCommand.ExecutionTask).WaitAsync(token);
        await Assert.IsAssignableFrom<Task>(model.RunJobCommand.ExecutionTask).WaitAsync(token);
        var job = Assert.IsType<MediaJob>(model.Job);
        Assert.True(job.State == MediaJobState.Published,
            $"Expected published conversion. Job={job.State}; diagnostic={job.Diagnostic}; failure={model.Failure?.Code}.");
        var file = Assert.Single(job.Published);
        Assert.Equal(Path.ChangeExtension(input, "flac"), file.Path);
        Assert.Equal("Night Drive", file.Tags.Title);
        Assert.True(File.Exists(file.Path));
        RemoteControlIntegrationTests.CaptureEvidence(window, "media-audio-verified.png");

        await remote.ClickAsync("Media.Back");
        await remote.ClickAsync("Media.Source.History");
        await remote.ClickAsync($"Media.History.{job.JobId:N}");
        await Assert.IsAssignableFrom<Task>(model.OpenJobCommand.ExecutionTask).WaitAsync(token);
        Assert.Equal((job.JobId, job.Revision), (model.Job!.JobId, model.Job.Revision));
        Assert.Equal(file, Assert.Single(model.Job.Published));
        RemoteControlIntegrationTests.CaptureEvidence(window, "media-audio-verified-reopened.png");
    }

    /// <summary>Applies an independent bound to each remote action and observed conversion state.</summary>
    /// <remarks>2026-12-24: FR-MEDIAWORKFLOW-001#ac-convert-extract and TEST-MEDIAWORKFLOW-001#ac-mock-then-bind
    /// keep History and reopen observable after native runtime discovery, inspection, and publication.</remarks>
    private sealed class ScreenControls(RemoteControl.RemoteControlClient client, Metadata headers, CancellationToken token)
    {
        private static readonly TimeSpan OperationBudget = TimeSpan.FromSeconds(15);
        internal async Task ClickAsync(string id)
        {
            var deadline = DateTime.UtcNow + OperationBudget;
            var node = await AvailableAsync(id, deadline);
            var response = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, deadline, token);
            Assert.True(response.Succeeded, response.Message);
        }

        internal async Task SetTextAsync(string id, string text)
        {
            var deadline = DateTime.UtcNow + OperationBudget;
            var node = await AvailableAsync(id, deadline);
            var result = await client.SetPropertyAsync(new SetPropertyRequest { NodeId = node.Id, PropertyName = "Text", Value = text },
                headers, deadline, token);
            Assert.True(result.Succeeded, result.Message);
        }

        // 2026-12-29: Retain the observed job and failure state when TEST-MEDIAWORKFLOW-001#ac-mock-then-bind cannot publish.
        internal async Task WaitAsync(string operation, Func<bool> predicate, Func<string>? describe = null)
        {
            var deadline = DateTime.UtcNow + OperationBudget;
            while (DateTime.UtcNow < deadline)
            {
                if (predicate())
                    return;
                await Task.Delay(35, token);
            }
            throw new TimeoutException($"The media job did not reach the expected {operation} state. {describe?.Invoke()}".TrimEnd());
        }

        private async Task<TreeNode> AvailableAsync(string id, DateTime deadline)
        {
            while (DateTime.UtcNow < deadline)
            {
                var tree = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                if (tree.Nodes.FirstOrDefault(node => node.IsEnabled && node.IsVisible &&
                    string.Equals(node.AutomationId, id, StringComparison.Ordinal)) is { } node)
                    return node;
                await Task.Delay(35, token);
            }
            throw new TimeoutException($"The media action '{id}' did not become visible and enabled.");
        }
    }
}
