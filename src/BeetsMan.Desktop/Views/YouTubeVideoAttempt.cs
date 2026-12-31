using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.Threading;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Extensions;
using BeetsMan.Desktop.Application.Playback;

namespace BeetsMan.Desktop.Views;

/// <summary>Hosts one supported YouTube player inside the opt-in video panel.</summary>
/// <remarks>2026-12-29: Route this player through the single audio owner for FR-MUSICVIDEO-001#ac-video-choice and ac-single-source-fallback.</remarks>
internal sealed class YouTubeVideoAttempt(Border host, string videoId, string browserProfileDirectory, Action<Guid, string> finished)
    : ISuspendableEmbeddedVideoAudio
{
    private static readonly Uri ClientOrigin = new("https://io.github.sharpninja.beetsman/");
    private readonly TaskCompletionSource<Outcome<bool>> started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource detached = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private NativeWebView? browser;
    private (string State, TaskCompletionSource<Outcome<bool>> Receipt)? transition;
    private bool adapterCreated;
    private bool stopping;

    /// <inheritdoc />
    public Guid AttemptId { get; } = Guid.NewGuid();

    /// <inheritdoc />
    public async Task<Outcome<bool>> StartAsync(CancellationToken token)
    {
        if (!VideoCandidate.IsValidId(videoId))
            return new Outcome<bool>.Invalid([new("invalid-video-id")]);
        try
        {
            await Dispatcher.UIThread.InvokeAsync(Attach, DispatcherPriority.Normal, token);
            return await started.Task.WaitAsync(TimeSpan.FromSeconds(18), token).ConfigureAwait(false);
        }
        catch (TimeoutException) { return Unavailable("video-embed-timeout"); }
        catch (Exception error) when (error is InvalidOperationException or NotSupportedException or DllNotFoundException or
            IOException or UnauthorizedAccessException)
        {
            return Unavailable("video-embed-unavailable");
        }
    }

    /// <inheritdoc />
    public async Task<Outcome<bool>> StopAsync(CancellationToken token)
    {
        try
        {
            await Dispatcher.UIThread.InvokeAsync(Detach, DispatcherPriority.Normal, token);
            await detached.Task.WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
            return new Outcome<bool>.Success(true);
        }
        catch (TimeoutException) { return Unavailable("video-stop-unconfirmed"); }
    }

    /// <inheritdoc />
    public Task<Outcome<bool>> SuspendAsync(CancellationToken token) => ChangePlaybackAsync("beetsPause()", "paused", token);

    /// <inheritdoc />
    public Task<Outcome<bool>> ResumeAsync(CancellationToken token) => ChangePlaybackAsync("beetsResume()", "playing", token);

    /// <summary>Requests a player-state change and waits for the attached document to acknowledge it.</summary>
    /// <remarks>2026-12-29: Retain the original embed on failed replacement for TEST-MUSICVIDEO-001#ac-silence-during-video-replacement.</remarks>
    private async Task<Outcome<bool>> ChangePlaybackAsync(string script, string expected, CancellationToken token)
    {
        var receipt = new TaskCompletionSource<Outcome<bool>>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            var invoke = Dispatcher.UIThread.InvokeAsync(async () =>
            {
                if (stopping || browser is not { } current || transition is not null)
                {
                    receipt.TrySetResult(Unavailable("video-embed-unavailable"));
                    return;
                }
                transition = (expected, receipt);
                await current.InvokeScript(script);
            }, DispatcherPriority.Normal, token);
            await (await invoke).WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
            return await receipt.Task.WaitAsync(TimeSpan.FromSeconds(5), token).ConfigureAwait(false);
        }
        catch (TimeoutException) { return Unavailable("video-state-unconfirmed"); }
        catch (Exception error) when (error is InvalidOperationException or NotSupportedException or DllNotFoundException)
        {
            return Unavailable("video-embed-unavailable");
        }
        finally
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (transition?.Receipt == receipt)
                    transition = null;
            });
        }
    }

    /// <summary>Mounts the document after the playback lane has yielded audio authority.</summary>
    private void Attach()
    {
        if (stopping || browser is not null || host.Child is not null)
        {
            started.TrySetResult(Unavailable("video-embed-unavailable"));
            return;
        }
        var control = new NativeWebView { MinWidth = 200, MinHeight = 200 };
        ConfigureBrowserProfile(control, browserProfileDirectory);
        AutomationProperties.SetAutomationId(control, "Video.YouTube.Player");
        control.AdapterCreated += (_, _) => adapterCreated = true;
        control.AdapterDestroyed += (_, _) =>
        {
            detached.TrySetResult();
            if (!stopping)
                Finish("video-embed-detached");
        };
        control.NavigationCompleted += (_, args) =>
        {
            if (!args.IsSuccess && !stopping)
                Finish("video-embed-unavailable");
        };
        control.NavigationStarted += (_, args) =>
        {
            if (args.Request is { } request && request != ClientOrigin && request.AbsoluteUri != "about:blank")
                args.Cancel = true;
        };
        control.NewWindowRequested += (_, args) => args.Handled = true;
        control.WebResourceRequested += (_, args) =>
        {
            var request = args.Request;
            if (request.Uri is { Scheme: "https", Host: "www.youtube.com" } target &&
                string.Equals(target.AbsolutePath, "/embed/" + videoId, StringComparison.Ordinal))
                request.Headers.TrySet("Referer", ClientOrigin.AbsoluteUri);
        };
        control.WebMessageReceived += (_, args) => Observe(args.Body);
        browser = control;
        host.Child = control;
        control.NavigateToString(BuildDocument(videoId, AttemptId), ClientOrigin);
    }

    /// <summary>Sets the WebView2 data directory before the Windows adapter starts.</summary>
    /// <remarks>2026-12-29: Initialize the Windows browser in the workspace's private data directory for FR-MUSICVIDEO-001#ac-single-source-fallback.</remarks>
    /// <param name="control">The browser control that is about to be mounted.</param>
    /// <param name="profileDirectory">The browser data directory under the configured Beets Man data location.</param>
    internal static void ConfigureBrowserProfile(NativeWebView control, string profileDirectory)
    {
        if (!OperatingSystem.IsWindows())
            return;
        Directory.CreateDirectory(profileDirectory);
        control.EnvironmentRequested += (_, args) =>
        {
            if (args is WindowsWebView2EnvironmentRequestedEventArgs windows)
                windows.UserDataFolder = profileDirectory;
        };
    }

    /// <summary>Detaches the browser and waits for its native adapter to release the player.</summary>
    private void Detach()
    {
        stopping = true;
        if (browser is { } control && ReferenceEquals(host.Child, control))
        {
            control.Stop();
            host.Child = null;
        }
        if (!adapterCreated)
            detached.TrySetResult();
    }

    /// <summary>Accepts only lifecycle messages for the current document.</summary>
    /// <remarks>2026-12-29: Preserve embedding denial separately from autoplay for FR-MUSICVIDEO-001#ac-video-choice.</remarks>
    private void Observe(string? message)
    {
        if (stopping || message is null || !message.StartsWith(AttemptId.ToString("N") + "/", StringComparison.Ordinal))
            return;
        var observed = message[33..];
        if (transition is { } requested && string.Equals(requested.State, observed, StringComparison.Ordinal))
            requested.Receipt.TrySetResult(new Outcome<bool>.Success(true));
        switch (observed)
        {
            case "playing":
                started.TrySetResult(new Outcome<bool>.Success(true));
                break;
            case "ended":
                Finish("video-ended");
                break;
            case "blocked":
                Finish("video-autoplay-blocked");
                break;
            case "embed-blocked":
                Finish("video-embed-blocked");
                break;
            case "error":
                Finish("video-embed-unavailable");
                break;
        }
    }

    /// <summary>Completes failed starts or reports a terminal event for a live player.</summary>
    private void Finish(string reason)
    {
        transition?.Receipt.TrySetResult(Unavailable(reason));
        if (!started.TrySetResult(Unavailable(reason)) && started.Task.Result is Outcome<bool>.Success { Value: true })
            finished(AttemptId, reason);
    }

    /// <summary>Uses the provider's player API and retains its input controls and branding.</summary>
    /// <remarks>2026-12-29: The document receives a validated video ID and current attempt ID for FR-MUSICVIDEO-001#ac-video-choice.</remarks>
    /// <remarks>2026-12-29: Report the provider's embed-policy codes separately from browser autoplay denial and other video errors.</remarks>
    internal static string BuildDocument(string video, Guid attempt)
    {
        if (!VideoCandidate.IsValidId(video))
            throw new ArgumentException("The YouTube video ID is invalid.", nameof(video));
        return $$"""
            <!doctype html>
            <html><head><meta charset="utf-8">
            <meta name="referrer" content="strict-origin-when-cross-origin">
            <meta name="viewport" content="width=device-width,initial-scale=1">
            <meta http-equiv="Content-Security-Policy" content="default-src 'none'; script-src 'unsafe-inline' https://www.youtube.com https://s.ytimg.com; style-src 'unsafe-inline'; frame-src https://www.youtube.com">
            <style>html,body,#player{margin:0;width:100%;height:100%;background:#000;overflow:hidden}</style>
            </head><body><div id="player"></div>
            <script>
            const report = event => {
                if (typeof invokeCSharpAction === 'function')
                    invokeCSharpAction('{{attempt:N}}/' + event);
            };
            window.onYouTubeIframeAPIReady = () => {
                let suspended = false;
                let previouslyMuted = false;
                const player = new YT.Player('player', {
                    videoId: '{{video}}',
                    width: '100%',
                    height: '100%',
                    playerVars: { controls: 1, autoplay: 0, playsinline: 1, origin: '{{ClientOrigin.GetLeftPart(UriPartial.Authority)}}' },
                    events: {
                        onReady: event => {
                            const observer = new IntersectionObserver(entries => {
                                const entry = entries[0];
                                if (entry.intersectionRatio > 0.5 && entry.boundingClientRect.width >= 200 &&
                                    entry.boundingClientRect.height >= 200 && document.visibilityState === 'visible') {
                                    observer.disconnect();
                                    event.target.playVideo();
                                }
                            }, { threshold: [0.51, 1] });
                            observer.observe(event.target.getIframe());
                        },
                        onStateChange: event => {
                            if (event.data === YT.PlayerState.PLAYING && suspended) {
                                event.target.pauseVideo();
                                return;
                            }
                            if (event.data === YT.PlayerState.PLAYING) report('playing');
                            if (event.data === YT.PlayerState.PAUSED) report('paused');
                            if (event.data === YT.PlayerState.ENDED) report('ended');
                        },
                        onAutoplayBlocked: () => report('blocked'),
                        onError: event => report(event.data === 101 || event.data === 150 ? 'embed-blocked' : 'error')
                    }
                });
                window.beetsPause = () => {
                    if (!suspended) {
                        previouslyMuted = player.isMuted();
                        player.mute();
                        suspended = true;
                    }
                    if (player.getPlayerState() === YT.PlayerState.PAUSED) report('paused');
                    else player.pauseVideo();
                };
                window.beetsResume = () => {
                    if (suspended && !previouslyMuted) player.unMute();
                    suspended = false;
                    if (player.getPlayerState() === YT.PlayerState.PLAYING) report('playing');
                    else player.playVideo();
                };
            };
            </script>
            <script src="https://www.youtube.com/iframe_api"></script>
            </body></html>
            """;
    }

    /// <summary>Reports an embed failure without claiming that audio was acquired or stopped.</summary>
    private static Outcome<bool> Unavailable(string reason) => new Outcome<bool>.DependencyFailure(reason, true);
}
