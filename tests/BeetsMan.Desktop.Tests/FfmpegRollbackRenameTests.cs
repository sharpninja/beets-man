using BeetsMan.MediaSetup;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.Tests;

/// <summary>Checks the rename outcomes required when an unaccepted FFmpeg pair must be rolled back.</summary>
/// <remarks>2026-12-28: TEST-MEDIAWORKFLOW-001#ac-mock-then-bind covers transient Windows rename denial and exact failure at the retry boundary.</remarks>
public sealed class FfmpegRollbackRenameTests
{
    private const int WindowsAccessDenied = 5;
    private const int WindowsSharingViolation = 32;
    private const int WindowsLockViolation = 33;
    private const int WindowsMappedFile = 1224;
    private const int WindowsAlreadyExists = 183;

    /// <summary>Proves the assertions against an independent script, then binds them to the native rollback retry policy.</summary>
    /// <remarks>2026-12-28: TEST-MEDIAWORKFLOW-001#ac-windows-rollback-retry binds the same positive cases and checks broken call order.</remarks>
    [Theory]
    [InlineData(true, WindowsAccessDenied, 0, 1, 0, false)]
    [InlineData(true, WindowsAccessDenied, 2, 3, 2, false)]
    [InlineData(true, WindowsSharingViolation, 1, 2, 1, false)]
    [InlineData(true, WindowsLockViolation, 1, 2, 1, false)]
    [InlineData(true, WindowsMappedFile, 1, 2, 1, false)]
    [InlineData(true, WindowsAccessDenied, 3, 3, 2, true)]
    [InlineData(true, WindowsAlreadyExists, 1, 1, 0, true)]
    [InlineData(false, WindowsAccessDenied, 1, 1, 0, true)]
    public async Task ScriptedRenamePreservesAttemptOrderAndTerminalFailure(
        bool windows, int errorCode, int initialFailures, int attempts, int waits, bool rejected)
    {
        var scenario = CreateScenario(windows, errorCode, initialFailures, attempts, waits, rejected);
        await VerifyAsync(scenario, (rename, wait, _) => RunScriptAsync(rename, wait, attempts));
        await Assert.ThrowsAnyAsync<XunitException>(() => VerifyAsync(scenario, (_, _, _) => Task.CompletedTask));
        if (waits > 0)
            await Assert.ThrowsAnyAsync<XunitException>(() =>
                VerifyAsync(scenario, (rename, _, _) => RunScriptAsync(rename, () => Task.CompletedTask, attempts)));
        await VerifyAsync(scenario, (rename, wait, platform) =>
            FfmpegSetupAction.RetryRollbackRenameAsync(rename, wait, platform, retryLimit: 2));
    }

    private static Scenario CreateScenario(bool windows, int errorCode, int failures, int attempts, int waits, bool rejected) =>
        new(windows, failures, attempts, waits, rejected, new IOException("Scripted directory rename failure.",
            unchecked((int)0x80070000) | errorCode));

    /// <summary>Runs a test-owned sequence with independently supplied attempt and wait counts.</summary>
    private static async Task RunScriptAsync(Action rename, Func<Task> wait, int attempts)
    {
        for (var index = 1; index < attempts; index++)
        {
            try { rename(); }
            catch (IOException) { await wait(); }
        }

        rename();
    }

    /// <summary>Verifies the real call order and retains the exact exception when a rename cannot finish.</summary>
    private static async Task VerifyAsync(Scenario scenario, Func<Action, Func<Task>, bool, Task> run)
    {
        var events = new List<string>();
        var attempts = 0;
        var error = await Record.ExceptionAsync(() => run(Rename, Wait, scenario.Windows));
        var expected = new List<string>();
        for (var index = 0; index < scenario.Attempts; index++)
        {
            expected.Add("rename");
            if (index < scenario.Waits)
                expected.Add("wait");
        }

        Assert.Equal(expected, events);
        Assert.Same(scenario.Rejected ? scenario.Error : null, error);

        void Rename()
        {
            events.Add("rename");
            if (++attempts <= scenario.InitialFailures)
                throw scenario.Error;
        }

        Task Wait()
        {
            events.Add("wait");
            return Task.CompletedTask;
        }
    }

    private sealed record Scenario(bool Windows, int InitialFailures, int Attempts, int Waits, bool Rejected, IOException Error);
}
