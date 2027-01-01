using System.Net;
using System.Security.Cryptography;
using System.Collections.Immutable;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.RemoteControl.Server;
using Avalonia.RemoteControl.Server.Hosting;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using CommunityToolkit.Mvvm.Input;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Sdk;

[assembly: AvaloniaTestApplication(typeof(BeetsMan.Desktop.IntegrationTests.RemoteControlTestApp))]
[assembly: AvaloniaTestIsolation(AvaloniaTestIsolationLevel.PerAssembly)]

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>
/// 2026-11-24: Verifies the test driver for TEST-DISPATCH-002 and FR-DISPATCH-001#ac-routing.
/// Exercises the action path through Avalonia and a Toolkit command with low-level input disabled.
/// </summary>
/// <remarks>2026-11-25: Exercise the cursor binding for FR-DISPATCH-001#ac-wait-pointer and TEST-DISPATCH-002.</remarks>
/// <remarks>2026-11-26: Keep all TEST-DISPATCH-002 Avalonia sessions in one collection because the platform locator is process-wide.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class RemoteControlIntegrationTests
{
    /// <summary>Completes fixture cleanup and retains the original screen failure if cleanup also fails.</summary>
    /// <remarks>2026-12-31: Share the mounted media cleanup contract for TEST-MEDIAWORKFLOW-001#ac-mounted-conversion-job-lifetime and ac-mounted-disc-job-lifetime.</remarks>
    internal static async Task RunWithCleanupAsync(Func<Task> action, Func<Task> cleanup)
    {
        try { await action().ConfigureAwait(true); }
        catch (Exception failure)
        {
            try { await cleanup().ConfigureAwait(true); }
            catch (Exception cleanupFailure)
            {
                throw new AggregateException("The screen workflow and its cleanup both failed.", failure, cleanupFailure);
            }
            throw;
        }
        await cleanup().ConfigureAwait(true);
    }

    /// <summary>Cancels and joins pending screen operations before disposing their owner.</summary>
    /// <remarks>2026-12-31: Preserve command and fixture lifetime ordering for TEST-MEDIAWORKFLOW-001#ac-mounted-conversion-job-lifetime and ac-mounted-disc-job-lifetime.</remarks>
    internal static async Task DrainCommandsAsync(params IAsyncRelayCommand[] commands)
    {
        foreach (var command in commands)
        {
            if (command.ExecutionTask is not { IsCompleted: false } pending)
                continue;
            command.Cancel();
            try { await pending.ConfigureAwait(true); }
            catch (OperationCanceledException) when (pending.IsCanceled) { }
        }
    }

    /// <summary>Discovers a headless button by automation ID and observes its Toolkit command update through gRPC.</summary>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task InvokesToolkitCommandWithoutKeyboardOrMouse()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            await RunFixtureAsync(cancellationToken);
            return true;
        }, cancellationToken);
    }

    /// <summary>Proves the first-run screen test accepts the approved default path and rejects missing routing or waiting feedback.</summary>
    /// <remarks>2026-11-26: Bind the same mock gate assertions to the actual STB01 view for FR-CONFIG-001#ac-defaults and FR-DISPATCH-001#ac-wait-pointer.</remarks>
    [Theory]
    [InlineData("correct", null)]
    [InlineData("missing command", "typed initialization")]
    [InlineData("missing wait", "system wait cursor")]
    [InlineData("production", null)]
    [Trait("Category", "Integration")]
    public async Task FirstRunDefaultActionUsesContract(string fixture, string? expectedRejection)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var root = Path.Combine(Path.GetTempPath(), "beets-man-first-run");
            var settings = new BootstrapSettings(Path.Combine(root, "appsettings.json"), Path.Combine(root, "data", "beets-man.db"),
                Path.Combine(root, "Music"), ImmutableDictionary<string, string>.Empty);
            var handler = new ScriptedFirstRun(settings);
            var dispatcher = new RequestDispatcher.Builder()
                .RegisterQuery<GetBootstrapState, BootstrapState>(handler)
                .RegisterCommand<InitializeDesktop, BootstrapState>(handler)
                .Build();
            using var model = new BootstrapViewModel(new(dispatcher, new AvaloniaUiScheduler()), Guid.NewGuid());
            await model.LoadCommand.ExecuteAsync(null);
            using var converter = new WaitCursorConverter();
            var action = new Button { Content = "Use defaults", Command = fixture == "missing command" ? new RelayCommand(() => { }) : model.UseDefaultsCommand };
            AutomationProperties.SetAutomationId(action, "SCR01.C01");
            Control view = fixture == "production" ? new StartupView(model) : new ContentControl { Content = action };
            using var binding = fixture is "missing wait" or "production" ? null : view.Bind(InputElement.CursorProperty, new Binding(nameof(model.IsInteractionBlocked))
            {
                Source = model,
                Converter = converter
            });
            var window = new Window { Content = view, Width = 840, Height = 520 };
            try
            {
                await WithRemoteWindowAsync(window, async (client, headers, deadline) =>
                {
                    if (expectedRejection is null)
                        await AssertFirstRunDefaultActionAsync(client, headers, deadline, view, model, handler, token);
                    else
                    {
                        var rejected = await Assert.ThrowsAnyAsync<XunitException>(() =>
                            AssertFirstRunDefaultActionAsync(client, headers, deadline, view, model, handler, token));
                        Assert.Contains(expectedRejection, rejected.Message, StringComparison.Ordinal);
                    }
                }, token);
            }
            finally
            {
                handler.Reply.TrySetResult(new Outcome<BootstrapState>.Cancelled());
                if (model.UseDefaultsCommand.ExecutionTask is { } execution)
                    await execution.WaitAsync(token);
            }
            return true;
        }, token);
    }

    /// <summary>Checks real automation invocation, typed request fields, pending feedback and completed projection.</summary>
    /// <remarks>2026-11-26: Use the same FR-CONFIG-001#ac-defaults and FR-DISPATCH-001#ac-wait-pointer assertions for mock and production views.</remarks>
    /// <remarks>2026-11-27: Retain the pending STB01 render while the scripted configuration command is still held for TEST-CONFIG-002.</remarks>
    private static async Task AssertFirstRunDefaultActionAsync(RemoteControl.RemoteControlClient client, Metadata headers, DateTime deadline,
        Control view, BootstrapViewModel model, ScriptedFirstRun handler, CancellationToken token)
    {
        Assert.Null(view.Cursor);
        var tree = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
        var action = Assert.Single(tree.Nodes, node => node.AutomationId == "SCR01.C01");
        Assert.True(action.IsVisible && action.IsEnabled);
        var result = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = action.Id }, headers, deadline, token);
        Assert.True(result.Succeeded, result.Message);
        Assert.True(handler.Submitted is { CreationApproval: null } request && request.Settings == handler.Settings,
            "Use defaults must dispatch typed initialization with exactly the offered paths.");
        Assert.True(model.UseDefaultsCommand.ExecutionTask is { IsCompleted: false }, "The operation should still be pending.");
        Assert.True(view.Cursor?.ToString() == nameof(StandardCursorType.Wait), "A blocked view must expose the system wait cursor.");
        if (view is StartupView && TopLevel.GetTopLevel(view) is Window window)
        {
            Assert.Contains(view.GetVisualDescendants().OfType<Border>(), control => control.IsEffectivelyVisible &&
                AutomationProperties.GetAutomationId(control) == "Startup.Working");
            CaptureEvidence(window, "stb01-02-creating-configuration.png");
        }
        handler.Reply.SetResult(new Outcome<BootstrapState>.Success(new(2, BootstrapStatus.Ready, handler.Settings, null)));
        await model.UseDefaultsCommand.ExecutionTask!.WaitAsync(token);
        Assert.Null(view.Cursor);
        Assert.Equal(BootstrapStatus.Ready, model.State?.Status);
        Assert.Equal(handler.Settings, model.State?.Effective);
    }

    /// <summary>Proves the alternate startup path requires the offered database approval before using the edited paths.</summary>
    /// <remarks>2026-11-26: Cover STB01 frames 5–7 for FR-CONFIG-001#ac-overrides and FR-CONFIG-001#ac-repair.</remarks>
    [Theory]
    [InlineData("correct")]
    [InlineData("ignore approval")]
    [InlineData("production")]
    [Trait("Category", "Integration")]
    public async Task FirstRunCustomLocationsUseScopedApproval(string fixture)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var directory = Path.Combine(Path.GetTempPath(), "beets-man-first-run");
            var defaults = new BootstrapSettings(Path.Combine(directory, "appsettings.json"), Path.Combine(directory, "local.db"),
                Path.Combine(directory, "Music"), ImmutableDictionary<string, string>.Empty);
            var custom = defaults with { DatabasePath = Path.Combine(directory, "custom.db"), MusicRoot = Path.Combine(directory, "Records") };
            var handler = new ScriptedLocations(defaults, custom);
            var dispatcher = new RequestDispatcher.Builder()
                .RegisterQuery<GetBootstrapState, BootstrapState>(handler)
                .RegisterCommand<SaveBootstrapSettings, BootstrapState>(handler).Build();
            using var model = new BootstrapViewModel(new(dispatcher, new AvaloniaUiScheduler()), Guid.NewGuid());
            await model.LoadCommand.ExecuteAsync(null);
            var choose = new Button { Content = "Choose locations", Command = model.EditLocationsCommand };
            var apply = new Button { Content = "Use these locations", Command = model.ApplyLocationsCommand };
            var approve = new CheckBox { Content = "Create a local database at this path" };
            AutomationProperties.SetAutomationId(choose, "SCR01.C02");
            AutomationProperties.SetAutomationId(apply, "Startup.ApplyLocations");
            approve.IsCheckedChanged += (_, _) =>
            {
                if (fixture != "ignore approval")
                    model.DatabaseApproval = approve.IsChecked is true ? model.State?.CreationProposal : null;
            };
            var production = fixture == "production" ? new StartupView(model) : null;
            Control view = production is not null ? production : new StackPanel { Children = { choose, apply, approve } };
            var window = new Window { Content = view, Width = 840, Height = 520 };
            await WithRemoteWindowAsync(window, async (client, headers, deadline) =>
            {
                Task Click(string action) => InvokeFirstRunActionAsync(client, headers, deadline, action, token);
                async Task AssertPath()
                {
                    await Click("SCR01.C02");
                    await model.EditLocationsCommand.ExecutionTask!.WaitAsync(token);
                    Assert.True(model.EditingLocations);
                    Assert.Equal(defaults, model.ProposedSettings);
                    if (production is null)
                        model.ProposedSettings = custom;
                    else
                    {
                        FindStartupControl<TextBox>(production, "Startup.DatabasePath").Text = custom.DatabasePath;
                        FindStartupControl<TextBox>(production, "Startup.MusicRoot").Text = custom.MusicRoot;
                        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                    }
                    Assert.Equal(custom, model.ProposedSettings);
                    await Click("Startup.ApplyLocations");
                    await model.ApplyLocationsCommand.ExecutionTask!.WaitAsync(token);
                    Assert.Equal(BootstrapStatus.CreationApprovalRequired, model.State?.Status);
                    Assert.Equal(new SaveBootstrapSettings(custom, 1), Assert.Single(handler.Requests));
                    Assert.Null(model.DatabaseApproval);
                    if (production is not null)
                    {
                        Assert.False(FindStartupControl<Button>(production, "Startup.ApplyLocations").IsEnabled);
                        approve = FindStartupControl<CheckBox>(production, "Startup.CreateDatabase");
                        Assert.True(approve.IsVisible);
                    }
                    approve.IsChecked = true;
                    await Click("Startup.ApplyLocations");
                    await model.ApplyLocationsCommand.ExecutionTask!.WaitAsync(token);
                    Assert.True(handler.Requests[1] == new SaveBootstrapSettings(custom, 1, handler.Proposal),
                        "The request must carry the offered path-scoped creation approval.");
                    Assert.Equal(BootstrapStatus.Ready, model.State?.Status);
                    Assert.Equal(custom, model.State?.Effective);
                }
                if (fixture == "ignore approval")
                {
                    var rejected = await Assert.ThrowsAnyAsync<XunitException>(AssertPath);
                    Assert.Contains("path-scoped creation approval", rejected.Message, StringComparison.Ordinal);
                }
                else
                    await AssertPath();
            }, token);
            return true;
        }, token);
    }

    /// <summary>Finds the actual editor and confirmation controls by their automation IDs.</summary>
    /// <remarks>2026-11-26: Drive FR-CONFIG-001#ac-repair field and checkbox values without desktop input.</remarks>
    private static T FindStartupControl<T>(Control view, string id) where T : Control =>
        Assert.Single(view.GetVisualDescendants().OfType<T>(), control => AutomationProperties.GetAutomationId(control) == id);

    /// <summary>Invokes one visible, enabled control via the action-only RemoteControl API.</summary>
    /// <remarks>2026-11-26: Drive STB01 controls without keyboard or mouse for TEST-CONFIG-002.</remarks>
    private static async Task InvokeFirstRunActionAsync(RemoteControl.RemoteControlClient client, Metadata headers, DateTime deadline,
        string automationId, CancellationToken token)
    {
        var tree = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
        var button = Assert.Single(tree.Nodes, node => node.AutomationId == automationId);
        Assert.True(button.IsVisible && button.IsEnabled);
        var click = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = button.Id }, headers, deadline, token);
        Assert.True(click.Succeeded, click.Message);
    }

    /// <summary>Supplies a fixed approval independently of the location editor.</summary>
    /// <remarks>2026-11-26: Reject missing confirmation under FR-CONFIG-001#ac-repair.</remarks>
    private sealed class ScriptedLocations(BootstrapSettings defaults, BootstrapSettings custom) : IQueryHandler<GetBootstrapState, BootstrapState>,
        ICommandHandler<SaveBootstrapSettings, BootstrapState>
    {
        public DatabaseCreationApproval Proposal { get; } = new(Guid.NewGuid(), custom.DatabasePath);
        public List<SaveBootstrapSettings> Requests { get; } = [];

        public Task<Outcome<BootstrapState>> HandleAsync(GetBootstrapState query, RequestContext context, CancellationToken token) =>
            Task.FromResult<Outcome<BootstrapState>>(new Outcome<BootstrapState>.Success(new(1, BootstrapStatus.FirstRun, null, defaults)));

        public Task<Outcome<BootstrapState>> HandleAsync(SaveBootstrapSettings command, CommandContext context, CancellationToken token)
        {
            Requests.Add(command);
            var state = command.CreationApproval == Proposal
                ? new BootstrapState(2, BootstrapStatus.Ready, custom, null)
                : new BootstrapState(1, BootstrapStatus.CreationApprovalRequired, null, custom, Proposal);
            return Task.FromResult<Outcome<BootstrapState>>(new Outcome<BootstrapState>.Success(state));
        }
    }

    /// <summary>Provides the independent first-run snapshots and captures the exact initialization command.</summary>
    /// <remarks>2026-11-26: Hold the STB01 command boundary for TEST-CONFIG-002 and TEST-DISPATCH-002.</remarks>
    private sealed class ScriptedFirstRun(BootstrapSettings settings) : IQueryHandler<GetBootstrapState, BootstrapState>,
        ICommandHandler<InitializeDesktop, BootstrapState>
    {
        public BootstrapSettings Settings { get; } = settings;
        public InitializeDesktop? Submitted { get; private set; }
        public TaskCompletionSource<Outcome<BootstrapState>> Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<Outcome<BootstrapState>> HandleAsync(GetBootstrapState query, RequestContext context, CancellationToken token) =>
            Task.FromResult<Outcome<BootstrapState>>(new Outcome<BootstrapState>.Success(new(1, BootstrapStatus.FirstRun, null, Settings)));

        public Task<Outcome<BootstrapState>> HandleAsync(InitializeDesktop command, CommandContext context, CancellationToken token)
        {
            Submitted = command;
            return Reply.Task.WaitAsync(token);
        }
    }

    /// <summary>Verifies that the blocking command owns the wait cursor until its operation or scope ends.</summary>
    /// <remarks>2026-11-25: Exercise actual cursor values and an independent control for FR-DISPATCH-001#ac-wait-pointer.</remarks>
    [Theory]
    [InlineData("success")]
    [InlineData("failure")]
    [InlineData("cancel")]
    [InlineData("replace owner")]
    [Trait("Category", "Integration")]
    public async Task BlockingCommandOwnsWaitCursor(string ending)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            await RunWaitCursorFixtureAsync(ending, cancellationToken);
            return true;
        }, cancellationToken);
    }

    /// <summary>Asserts how a scoped one-way cursor binding follows the bootstrap command and releases the override.</summary>
    /// <remarks>2026-11-25: Bind the production ViewModel and cursor converter in the TEST-DISPATCH-002 fixture.</remarks>
    private static async Task RunWaitCursorFixtureAsync(string ending, CancellationToken cancellationToken)
    {
        const string retryId = "Fixture.Retry";
        const string independentId = "Fixture.Independent";
        var handler = new PendingBootstrap();
        var dispatcher = new RequestDispatcher.Builder().RegisterCommand<RetryDesktopBootstrap, BootstrapState>(handler).Build();
        using var viewModel = new BootstrapViewModel(new(dispatcher, new AvaloniaUiScheduler()), Guid.NewGuid());
        using var converter = new WaitCursorConverter();
        var retry = new Button { Content = "Retry", Command = viewModel.RetryCommand };
        AutomationProperties.SetAutomationId(retry, retryId);
        var scope = new ContentControl { Content = retry };
        using var cursorBinding = scope.Bind(InputElement.CursorProperty, new Binding(nameof(viewModel.IsInteractionBlocked))
        {
            Source = viewModel,
            Converter = converter,
            Mode = BindingMode.OneWay
        });
        var independentCalls = 0;
        var independent = new Button { Content = "Independent", Command = new RelayCommand(() => independentCalls++) };
        AutomationProperties.SetAutomationId(independent, independentId);
        var window = new Window { Content = new StackPanel { Children = { scope, independent } }, Width = 320, Height = 180 };

        await WithRemoteWindowAsync(window, async (client, headers, deadline) =>
        {
            Assert.Null(scope.Cursor);
            await InvokeEnabledButtonAsync(retryId);
            var operation = Assert.IsAssignableFrom<Task>(viewModel.RetryCommand.ExecutionTask);
            try
            {
                Assert.False(operation.IsCompleted);
                Assert.Equal(nameof(StandardCursorType.Wait), Assert.IsType<Cursor>(scope.Cursor).ToString());
                Assert.Null(independent.Cursor);
                await InvokeEnabledButtonAsync(independentId);
                Assert.Equal(1, independentCalls);
                Assert.False(operation.IsCompleted);

                switch (ending)
                {
                    case "failure":
                        handler.Reply.SetResult(new Outcome<BootstrapState>.DependencyFailure("database-unavailable", true));
                        break;
                    case "cancel":
                        viewModel.RetryCommand.Cancel();
                        break;
                    case "replace owner":
                        viewModel.Activate(Guid.NewGuid());
                        Assert.Null(scope.Cursor);
                        break;
                    default:
                        handler.Reply.SetResult(new Outcome<BootstrapState>.Success(new(1, BootstrapStatus.Ready, null, null)));
                        break;
                }
                await operation.WaitAsync(cancellationToken);
                Assert.Null(scope.Cursor);
            }
            finally
            {
                handler.Reply.TrySetResult(new Outcome<BootstrapState>.Cancelled());
            }

            async Task InvokeEnabledButtonAsync(string id)
            {
                var snapshot = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, cancellationToken);
                var button = Assert.Single(snapshot.Nodes, node => node.AutomationId == id);
                Assert.True(button.IsVisible);
                Assert.True(button.IsEnabled);
                var click = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = button.Id }, headers, deadline, cancellationToken);
                Assert.True(click.Succeeded, click.Message);
            }
        }, cancellationToken);
    }

    /// <summary>Runs the input-free action smoke check using the common RemoteControl test host.</summary>
    /// <remarks>2026-11-25: Reuse authenticated loopback setup in the TEST-DISPATCH-002 checks.</remarks>
    private static async Task RunFixtureAsync(CancellationToken cancellationToken)
    {
        const string buttonId = "Fixture.RunCommand";
        var calls = 0;
        var control = new Button { Content = "Run command" };
        AutomationProperties.SetAutomationId(control, buttonId);
        AutomationProperties.SetName(control, "Ready");
        control.Command = new RelayCommand(() =>
        {
            calls++;
            AutomationProperties.SetName(control, "Command ran");
        });
        var window = new Window { Content = control, Width = 320, Height = 180 };
        await WithRemoteWindowAsync(window, async (client, headers, deadline) =>
        {
            var rejected = await Assert.ThrowsAsync<RpcException>(async () =>
                await client.GetSnapshotAsync(new GetSnapshotRequest(), deadline: deadline, cancellationToken: cancellationToken));
            Assert.Equal(StatusCode.Unauthenticated, rejected.StatusCode);

            var capabilities = await client.GetCapabilitiesAsync(new GetCapabilitiesRequest(), headers, deadline, cancellationToken);
            Assert.True(capabilities.SupportsClickInvocation);
            Assert.False(capabilities.SupportsRemoteInput);

            var before = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, cancellationToken);
            var button = Assert.Single(before.Nodes, node => node.AutomationId == buttonId);
            Assert.Equal("Ready", button.AutomationName);
            Assert.True(button.IsVisible);
            Assert.True(button.IsEnabled);
            Assert.Equal(0, calls);

            var rawInput = new SendInputRequest();
            rawInput.Events.Add(new RemoteInputEvent { Text = "raw input is disabled" });
            var input = await client.SendInputAsync(rawInput, headers, deadline, cancellationToken);
            Assert.False(input.Succeeded);

            var click = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = button.Id }, headers, deadline, cancellationToken);
            Assert.True(click.Succeeded, click.Message);
            var after = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, cancellationToken);
            Assert.Equal("Command ran", Assert.Single(after.Nodes, node => node.AutomationId == buttonId).AutomationName);
            Assert.Equal(1, calls);
        }, cancellationToken);
    }

    /// <summary>Hosts a test window and authenticated, action-only listener on one Avalonia dispatcher frame.</summary>
    /// <remarks>2026-11-25: Keep the TEST-DISPATCH-002 fixture display-free and isolate the gRPC server to loopback.</remarks>
    /// <remarks>2026-11-27: Allow explicitly named test properties for TEST-LIBRARY-005 without remote input.</remarks>
    /// <remarks>2026-11-28: Allow a bounded receive size for the connected Settings tree under TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    internal static async Task WithRemoteWindowAsync(Window window,
        Func<RemoteControl.RemoteControlClient, Metadata, DateTime, Task> run, CancellationToken cancellationToken,
        IReadOnlyList<string>? allowedProperties = null, int? maxSnapshotBytes = null)
    {
        window.Show();
        try
        {
            var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
            var services = new ServiceCollection();
            services.AddAvaloniaRemoteControl(options =>
            {
                options.IsEnabled = true;
                options.Host = IPAddress.Loopback;
                options.Port = 0;
                options.AuthenticationToken = token;
                options.AuthenticatedClientIdentity = "beets-man-integration-test";
                options.AllowRemoteActions = true;
                options.AllowRemoteInput = false;
                if (allowedProperties is not null)
                    options.AllowedMutableProperties.UnionWith(allowedProperties);
            });
            services.AddSingleton<IRemoteControlRootProvider>(new TestRoot(window));
            await using var provider = services.BuildServiceProvider();
            var host = provider.GetRequiredService<AvaloniaRemoteControlServerHost>();
            await host.StartAsync(cancellationToken);
            var address = Assert.IsType<Uri>(host.BoundAddress);
            Assert.True(address.IsLoopback);
            Assert.True(address.Port > 0);

            var channelOptions = new GrpcChannelOptions();
            if (maxSnapshotBytes is { } maximum)
                channelOptions.MaxReceiveMessageSize = maximum;
            using var channel = GrpcChannel.ForAddress(address, channelOptions);
            var client = new RemoteControl.RemoteControlClient(channel);
            var deadline = DateTime.UtcNow.AddSeconds(15);
            var headers = new Metadata { { "authorization", $"Bearer {token}" } };
            await run(client, headers, deadline);
        }
        finally
        {
            window.Close();
        }
    }

    /// <summary>Retains a rendered frame from the actual controls during an evidence run.</summary>
    /// <remarks>2026-11-26: Capture SCR24 and SCR25 for FR-PLUGINS-001#ac-visualize and ac-recovery using the same RemoteControl workflow.</remarks>
    internal static void CaptureEvidence(Window window, string fileName)
    {
        if (Environment.GetEnvironmentVariable(RemoteControlTestApp.FramesDirectoryVariable) is not { Length: > 0 } directory)
            return;
        using var frame = CaptureEvidenceFrame(window);
        SaveEvidenceFrame(frame, directory, fileName);
    }

    /// <summary>Snapshots the current headless window on its dispatcher and transfers ownership of the bitmap.</summary>
    /// <remarks>2026-12-27: Preserve the actual TEST-SETTINGS-002#ac-fluent-settings-desktop frame without coupling encoding to UI observation.</remarks>
    internal static Avalonia.Media.Imaging.WriteableBitmap CaptureEvidenceFrame(Window window)
    {
        window.UpdateLayout();
        var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        return frame;
    }

    /// <summary>Encodes an owned headless frame and verifies the written PNG.</summary>
    /// <remarks>2026-12-27: Keep TEST-SETTINGS-002#ac-fluent-settings-desktop evidence failures visible independently of dispatcher observations.</remarks>
    internal static void SaveEvidenceFrame(Avalonia.Media.Imaging.WriteableBitmap frame, string directory, string fileName)
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, fileName);
        frame.Save(path, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        Assert.True(new FileInfo(path).Length > 0, $"Expected a rendered frame at {path}.");
    }

    /// <summary>Holds bootstrap until the fixture supplies the result or ends the command's lifetime.</summary>
    /// <remarks>2026-11-25: Control logical blocking deterministically for FR-DISPATCH-001#ac-wait-pointer.</remarks>
    private sealed class PendingBootstrap : ICommandHandler<RetryDesktopBootstrap, BootstrapState>
    {
        public TaskCompletionSource<Outcome<BootstrapState>> Reply { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<Outcome<BootstrapState>> HandleAsync(RetryDesktopBootstrap command, CommandContext context, CancellationToken token) =>
            Reply.Task.WaitAsync(token);
    }

    /// <summary>Exposes just the test window to the RemoteControl server.</summary>
    private sealed class TestRoot(Control window) : IRemoteControlRootProvider
    {
        public Control GetRootControl() => window;
    }
}

/// <summary>Serializes RemoteControl UI tests around the assembly's shared headless dispatcher.</summary>
/// <remarks>2026-11-26: Avoid resetting the process-wide dispatcher between isolated TEST-DISPATCH-002 windows.</remarks>
[CollectionDefinition(RemoteControlTestApp.CollectionName, DisableParallelization = true)]
public sealed class RemoteControlTestCollection;

/// <summary>2026-11-24: Supplies a display-free Avalonia application for the TEST-DISPATCH-002 driver check.</summary>
public sealed class RemoteControlTestApp : Avalonia.Application
{
    /// <summary>Serializes tests that initialize Avalonia's process-wide headless platform.</summary>
    public const string CollectionName = "Avalonia desktop controls";

    /// <summary>Identifies the optional visible-state evidence directory for FR-PLUGINS-001 screen verification.</summary>
    /// <remarks>2026-11-26: Enable actual Skia rendering for SCR24 and SCR25 evidence.</remarks>
    internal const string FramesDirectoryVariable = "BEETSMAN_TEST_UI_FRAMES";

    /// <summary>Uses production control styles in the TEST-DISPATCH-002 and TEST-LIBRARY-002 view host.</summary>
    /// <remarks>2026-11-26: Exercise the actual Fluent control templates without starting a native desktop process.</remarks>
    public override void Initialize() => DesktopTheme.Apply(this);

    /// <summary>Creates the headless application on Avalonia's test dispatcher thread.</summary>
    /// <remarks>2026-11-26: Enable rendering only for an opted-in FR-PLUGINS-001 evidence run.</remarks>
    public static AppBuilder BuildAvaloniaApp()
    {
        var builder = AppBuilder.Configure<RemoteControlTestApp>();
        var capture = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(FramesDirectoryVariable));
        if (capture)
            builder.UseSkia();
        return builder.UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = !capture });
    }
}
