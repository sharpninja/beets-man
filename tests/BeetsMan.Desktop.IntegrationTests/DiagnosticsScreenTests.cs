using System.Collections.Immutable;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Exercises the visible Diagnostics events and typed filter and folder actions.</summary>
/// <remarks>2026-11-26: Verify SCR03 and STB01 event and configuration readback for FR-CONFIG-001#ac-overrides and ac-logs.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class DiagnosticsScreenTests
{
    private const string MusicRoot = "/fixture/restarted/Music";
    private static readonly Guid Correlation = Guid.Parse("d3000000-0000-0000-0000-000000000003");
    private static readonly DateTimeOffset Time = new(2026, 11, 26, 17, 0, 0, TimeSpan.FromHours(-6));
    private static readonly DiagnosticEntry Resolved = new(Time, "Information", "Desktop", "1002", Correlation, null);
    private static readonly DiagnosticEntry Cache = new(Time.AddSeconds(1), "Information", "Catalog", "1003", Correlation, null);
    private static readonly DiagnosticEntry Worker = new(Time.AddSeconds(2), "Error", "Desktop.Worker", "5601",
        Guid.Parse("d3000000-0000-0000-0000-000000000004"), "visualizer", "2.0");

    /// <summary>Checks the acknowledged fields, scoped filters, and OS folder handoff without synthetic input.</summary>
    [Theory]
    [InlineData("correct", null)]
    [InlineData("wrong root", "resolved Music Root")]
    [InlineData("wrong filter", "category and correlation")]
    [InlineData("omitted event", "display the cache-open event")]
    [InlineData("production", null)]
    [Trait("Category", "Integration")]
    public async Task FiltersRedactedEventsAndOpensTheActiveLogFolder(string fixture, string? rejection)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch<bool>(async () =>
        {
            var port = new DiagnosticPort();
            var windowId = Guid.NewGuid();
            var shellState = new ShellState(windowId, 0, new(Workspace.Settings), PresentationMode.Normal,
                PresentationMode.Normal, Guid.NewGuid(), []);
            var dispatcher = new ShellHandlers(shellState, null).Register(new RequestDispatcher.Builder())
                .RegisterQuery<GetDiagnostics, DiagnosticsPage>(port)
                .RegisterQuery<GetBootstrapState, BootstrapState>(port)
                .RegisterCommand<OpenLogFolder, FolderOpenReceipt>(port).Build();
            var services = new PresentationServices(dispatcher, new AvaloniaUiScheduler());
            using var model = new DiagnosticsViewModel(services, Guid.NewGuid());
            using var settings = new SettingsViewModel(services, Guid.NewGuid());
            using var shell = new ShellViewModel(services, windowId, shellState);
            var production = fixture == "production";
            if (!production)
                await model.LoadCommand.ExecuteAsync(null);
            var root = production ? new SettingsView(settings, shell, diagnostics: model) : MockControls(model, fixture);
            var window = new Window { Width = 1110, Height = 720, Content = root };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
            {
                T Find<T>(string id) where T : Control => Assert.Single(root.GetVisualDescendants().OfType<T>(),
                    control => AutomationProperties.GetAutomationId(control) == id);
                IEnumerable<DiagnosticEntry> Rows() => Assert.IsAssignableFrom<IEnumerable<DiagnosticEntry>>(Find<DataGrid>("Diagnostics.Events").ItemsSource);

                async Task Click(string id)
                {
                    var tree = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                    var button = Assert.Single(tree.Nodes, item => item.AutomationId == id && item.IsVisible && item.IsEnabled);
                    var response = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = button.Id }, headers, deadline, token);
                    Assert.True(response.Succeeded, response.Message);
                }

                async Task Check()
                {
                    if (production)
                    {
                        await Click("Settings.Diagnostics");
                        await shell.NavigateCommand.ExecutionTask!.WaitAsync(token);
                        await model.LoadCommand.ExecutionTask!.WaitAsync(token);
                        await model.LoadResolvedSettingsCommand.ExecutionTask!.WaitAsync(token);
                        Assert.Equal(Workspace.Diagnostics, shell.State?.Route.Workspace);
                        var card = Find<Border>("Diagnostics.EventsCard");
                        var grid = Find<DataGrid>("Diagnostics.Events");
                        Assert.Contains(grid, card.GetVisualDescendants());
                        Assert.True(grid.CanUserSortColumns);
                        Assert.True(grid.CanUserResizeColumns);
                        Assert.Contains(Find<TextBlock>("Diagnostics.MusicRoot"),
                            Find<Border>("Diagnostics.ActiveConfigurationCard").GetVisualDescendants());
                    }
                    Assert.True(Find<TextBlock>("Diagnostics.MusicRoot").Text == MusicRoot, "Show the resolved Music Root for this launch.");
                    Assert.True(Rows().Contains(Cache), "Diagnostics must display the cache-open event.");
                    Assert.Contains(Resolved, Rows());
                    Assert.Contains(Worker, Rows());
                    Find<ComboBox>("Diagnostics.Category").SelectedItem = "Catalog";
                    await model.LoadCommand.ExecutionTask!.WaitAsync(token);
                    Find<TextBox>("Diagnostics.Correlation").Text = Correlation.ToString();
                    // 2026-11-26: Let Avalonia deliver TextChanged before awaiting the SCR03 filter for FR-CONFIG-001#ac-logs.
                    await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
                    await model.LoadCommand.ExecutionTask!.WaitAsync(token);
                    Assert.True(port.Queries.Last() == new GetDiagnostics(new("Catalog", Correlation)),
                        "The filter must retain both the category and correlation.");
                    Assert.Equal(Cache, Assert.Single(Rows()));
                    await Click("SCR03.C02");
                    await model.ClearFilterCommand.ExecutionTask!.WaitAsync(token);
                    Assert.Equal(new GetDiagnostics(new()), port.Queries.Last());
                    Assert.Equal(3, Rows().Count());
                    await Click("SCR03.C01");
                    await model.OpenLogFolderCommand.ExecutionTask!.WaitAsync(token);
                    Assert.IsType<OpenLogFolder>(Assert.Single(port.FolderRequests));
                    Assert.Equal("/fixture/logs", model.LogFolder?.FolderPath);
                }

                if (rejection is null)
                    await Check();
                else
                    Assert.Contains(rejection, (await Assert.ThrowsAnyAsync<XunitException>(Check)).Message, StringComparison.Ordinal);
            }, token);
            return true;
        }, token);
    }

    private static Control MockControls(DiagnosticsViewModel model, string fixture)
    {
        var root = Named(new TextBlock { Text = fixture == "wrong root" ? "/fixture/old/Music" : MusicRoot }, "Diagnostics.MusicRoot");
        var category = Named(new ComboBox { SelectedIndex = 0, ItemsSource = new[] { "All categories", "Catalog", "Desktop" } }, "Diagnostics.Category");
        var correlation = Named(new TextBox(), "Diagnostics.Correlation");
        var grid = Named(new DataGrid { Height = 250 }, "Diagnostics.Events");
        void ShowRows() => grid.ItemsSource = fixture == "omitted event" ? Array.Empty<DiagnosticEntry>() : model.Page?.Entries;
        category.SelectionChanged += (_, _) =>
        {
            if (category.SelectedItem is "Catalog")
            {
                model.Filter = new(fixture == "wrong filter" ? null : "Catalog");
                model.LoadCommand.Execute(null);
            }
        };
        correlation.TextChanged += (_, _) =>
        {
            if (Guid.TryParse(correlation.Text, out var id))
            {
                model.Filter = model.Filter with { CorrelationId = id };
                model.LoadCommand.Execute(null);
            }
        };
        model.PropertyChanged += (_, args) => { if (args.PropertyName == nameof(DiagnosticsViewModel.Page)) ShowRows(); };
        ShowRows();
        var clear = Named(new Button { Content = "Clear", Command = model.ClearFilterCommand }, "SCR03.C02");
        var open = Named(new Button { Content = "Open log folder", Command = model.OpenLogFolderCommand }, "SCR03.C01");
        return new StackPanel { Children = { root, category, correlation, grid, clear, open } };
    }

    private static T Named<T>(T control, string id) where T : Control
    {
        AutomationProperties.SetAutomationId(control, id);
        return control;
    }

    private sealed class DiagnosticPort : IQueryHandler<GetDiagnostics, DiagnosticsPage>, IQueryHandler<GetBootstrapState, BootstrapState>,
        ICommandHandler<OpenLogFolder, FolderOpenReceipt>
    {
        public List<GetDiagnostics> Queries { get; } = [];
        public List<OpenLogFolder> FolderRequests { get; } = [];

        public Task<Outcome<DiagnosticsPage>> HandleAsync(GetDiagnostics request, RequestContext context, CancellationToken token)
        {
            Queries.Add(request);
            var filter = request.Filter;
            DiagnosticEntry[] entries = [Worker, Cache, Resolved];
            return Result(new DiagnosticsPage(filter, [.. entries.Where(entry =>
                (filter.Category is null || filter.Category == entry.Category) && (filter.CorrelationId is null || filter.CorrelationId == entry.CorrelationId))], null));
        }

        public Task<Outcome<BootstrapState>> HandleAsync(GetBootstrapState request, RequestContext context, CancellationToken token) =>
            Result(new BootstrapState(2, BootstrapStatus.Ready, new("/fixture/appsettings.json", "/fixture/data/catalog.db", MusicRoot,
                ImmutableDictionary<string, string>.Empty.Add("Default", "Information")), null));

        public Task<Outcome<FolderOpenReceipt>> HandleAsync(OpenLogFolder request, CommandContext context, CancellationToken token)
        {
            FolderRequests.Add(request);
            return Result(new FolderOpenReceipt("/fixture/logs"));
        }

        private static Task<Outcome<T>> Result<T>(T value) => Task.FromResult<Outcome<T>>(new Outcome<T>.Success(value));
    }
}
