using System.Collections.Concurrent;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Testing;

public sealed partial class NativeAudioPolicyMockTests
{
    /// <summary>Distinguishes concurrent control work from work invoked by the audio callback.</summary>
    /// <remarks>2026-12-24: TR-PLAYBACKPROFILE-ARCH-001#ac-contract and TEST-PLAYBACKPROFILE-001#ac-mock-then-bind retain an observable callback boundary when rendering moves to its own thread.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CallbackObservationSeparatesConcurrentControlWork(bool useGlobalFlag)
    {
        var observer = new AudioCallbackObserver();
        if (!useGlobalFlag)
        {
            await VerifyConcurrentCallbackScopeAsync(observer.InCallback, observer.Record, () => observer.Calls).ConfigureAwait(true);
            return;
        }

        var shared = new SharedFlagObserver();
        var failure = await Assert.ThrowsAnyAsync<XunitException>(() =>
            VerifyConcurrentCallbackScopeAsync(shared.InCallback, shared.Record, () => shared.Calls)).ConfigureAwait(true);
        Assert.Contains("Concurrent control work is outside the audio callback", failure.Message, StringComparison.Ordinal);
    }

    /// <summary>Detects extra work in a nested callback and restores scope after a thrown callback.</summary>
    /// <remarks>2026-12-24: TEST-PLAYBACKPROFILE-001 verifies the sentinel discriminates nested rendering and its exception path.</remarks>
    [Fact]
    public void CallbackObservationRestoresContextWhenRenderThrows()
    {
        var observer = new AudioCallbackObserver();
        Assert.Throws<InvalidOperationException>(() => observer.InCallback<int>(() =>
        {
            observer.InCallback(() =>
            {
                observer.Record(AudioActivity.Profile);
                return 0;
            });
            observer.Record(AudioActivity.Logger);
            throw new InvalidOperationException("fixture render failure");
        }));

        observer.Record(AudioActivity.Repository);
        Assert.Equal(new[]
        {
            new AudioActivityReadback(AudioActivity.Profile, true),
            new AudioActivityReadback(AudioActivity.Logger, true),
            new AudioActivityReadback(AudioActivity.Repository, false)
        }, observer.Calls);
    }

    /// <summary>Runs the same assertions against the actual sentinel and the rejected shared-flag fixture.</summary>
    /// <remarks>2026-12-24: TEST-PLAYBACKPROFILE-001 coordinates real concurrent contexts with explicit signals.</remarks>
    private static async Task VerifyConcurrentCallbackScopeAsync(Func<Func<int>, int> inCallback, Action<AudioActivity> record,
        Func<IEnumerable<AudioActivityReadback>> read)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        var render = Task.Run(() => inCallback(() =>
        {
            entered.SetResult();
            resume.Wait(token);
            record(AudioActivity.Profile);
            return 0;
        }), token);

        try
        {
            await entered.Task.WaitAsync(token).ConfigureAwait(false);
            record(AudioActivity.Repository);
        }
        finally
        {
            resume.Set();
            // 2026-12-26: TEST-PLAYBACKPROFILE-001 joins the signaled fixture worker before disposing its synchronization event.
            await render.ConfigureAwait(false);
        }

        var calls = read().ToArray();
        Assert.Equal(2, calls.Length);
        Assert.True(calls[0] == new AudioActivityReadback(AudioActivity.Repository, false),
            "Concurrent control work is outside the audio callback.");
        Assert.Equal(new AudioActivityReadback(AudioActivity.Profile, true), calls[1]);
    }

    /// <summary>Models the prior process-wide depth flag, which incorrectly marks concurrent control work.</summary>
    /// <remarks>2026-12-24: Negative control for TEST-PLAYBACKPROFILE-001.</remarks>
    private sealed class SharedFlagObserver
    {
        private readonly ConcurrentQueue<AudioActivityReadback> calls = new();
        private int depth;

        internal IEnumerable<AudioActivityReadback> Calls => calls;
        internal void Record(AudioActivity activity) => calls.Enqueue(new(activity, Volatile.Read(ref depth) != 0));

        internal int InCallback(Func<int> operation)
        {
            Interlocked.Increment(ref depth);
            try { return operation(); }
            finally { Interlocked.Decrement(ref depth); }
        }
    }
}
