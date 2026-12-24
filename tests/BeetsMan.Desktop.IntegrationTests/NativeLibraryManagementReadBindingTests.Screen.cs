using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Styling;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using BeetsMan.Host.Contracts.V1;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

[Collection(RemoteControlTestApp.CollectionName)]
public sealed partial class NativeLibraryManagementReadBindingTests
{
    /// <summary>Drives the approved native query and information surfaces through action-only RemoteControl.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query and ac-inspection exercise stock filtering, exact full selection and observed files through the real owner.</remarks>
    [Theory]
    [InlineData(false, 1120)]
    [InlineData(true, 700)]
    [Trait("Category", "NativeDesktop")]
    public async Task NativeQueryAndInformationUseSharedGridAndVerifiedMedia(bool dark, int width)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new StockFixture();
        await fixture.SeedAsync(enableRefresh: true);
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            await DriveNativePanelAsync(fixture, dark, width, token);
            return true;
        }, token);
    }

    private static async Task DriveNativePanelAsync(StockFixture fixture, bool dark, int width, CancellationToken token)
    {
        var services = new PresentationServices(fixture.Routes, new AvaloniaUiScheduler(), fixture.Context.OriginInstanceId);
        var owner = Guid.NewGuid();
        using var library = new LibraryViewModel(services, owner, new PlaybackPresentation(Guid.NewGuid()));
        using var native = new NativeLibraryViewModel(services, owner, library);
        library.Activate(owner);
        native.SelectCatalog(fixture.Scope, null);

        bool? reviewEntire = null;
        var panel = new NativeLibraryQueryPanel(native, library, NullLogger.Instance, openReviewEdits: entire =>
        {
            reviewEntire = entire;
            return Task.CompletedTask;
        });
        var grid = new MusicGridControl<QueryScreenRow>();
        AutomationProperties.SetAutomationId(grid, "Library.Native.TestGrid");
        grid.AddTextColumn("Album", nameof(QueryScreenRow.Title), row => row.Title, width: 2);
        panel.FilteredSelectionResolved += grid.SelectResolvedRows;
        library.PropertyChanged += (_, _) =>
        {
            if (library.MusicResult is not { } result || library.MusicRange is not { } range)
                return;
            grid.ShowVirtual(result, range, (_, _) => new QueryScreenRow(), (row, item) => row.Title = item.Record.Title,
                async (input, ct, _) =>
                {
                    var read = await fixture.Routes.QueryAsync(new ReadMusicGridRange(result.SurfaceId, input.ResultId, input.Start,
                        input.Count), fixture.Context, ct);
                    return read is Outcome<MusicGridRange>.Success { Value: var available } ? available : null;
                }, NullLogger.Instance);
        };
        var layout = new Grid { RowDefinitions = new("Auto,*"), Children = { panel.Toolbar, grid, panel.Dialog } };
        Grid.SetRow(grid, 1);
        Grid.SetRowSpan(panel.Dialog, 2);
        var window = new Window
        {
            Width = width, Height = 680, RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light, Content = layout
        };

        await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, _) =>
        {
            var prefix = NativeLibraryQueryPanel.Prefix;
            DateTime Deadline() => DateTime.UtcNow.AddSeconds(8);
            async Task<TreeNode> VisibleAsync(string id)
            {
                var tree = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, Deadline(), token);
                return Assert.Single(tree.Nodes, node => node.AutomationId == $"{prefix}.{id}" && node.IsVisible);
            }
            string? Text(string id) => Assert.Single(window.GetVisualDescendants().OfType<TextBlock>(),
                value => AutomationProperties.GetAutomationId(value) == $"{prefix}.{id}" && value.IsEffectivelyVisible).Text;
            async Task ClickAsync(string id)
            {
                var node = await VisibleAsync(id);
                Assert.True(node.IsEnabled);
                var response = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, Deadline(), token);
                Assert.True(response.Succeeded, response.Message);
            }
            async Task SetAsync(string id, string property, string value)
            {
                var node = await VisibleAsync(id);
                var response = await client.SetPropertyAsync(new SetPropertyRequest
                {
                    NodeId = node.Id, PropertyName = property, Value = value
                }, headers, Deadline(), token);
                Assert.True(response.Succeeded, response.Message);
            }

            await ClickAsync("OpenQuery");
            await SetAsync("Query.Kind", "SelectedIndex", "1");
            await SetAsync("Query.Terms", "Text", "album:\"Cedar Passage\" , \"Juniper Passage\" year-");
            await ClickAsync("Query.Submit");
            await WaitAsync(() => library.MusicResult is { NativeQuery.Kind: NativeEntityKind.Album, Count: 2 }, window, token);
            Assert.Equal(new[] { "album:Cedar Passage", ",", "Juniper Passage", "year-" }, library.MusicResult!.NativeQuery!.Terms);
            Assert.Equal(new[] { "Juniper Passage", "Cedar Passage" }, library.MusicResult.Initial.Rows.Select(row => row.Record.Title));
            Assert.Equal(library.MusicResult.ResultId, grid.ResultId);
            await ClickAsync("Query.SelectFiltered");
            await WaitAsync(() => grid.SelectedItems.Count == 2, window, token);
            Assert.Equal(4, library.MusicSelection!.Rows.SelectMany(row => row.Record.TrackIds).Distinct().Count());
            Assert.Equal("2 albums and all 4 tracks selected", Text("Query.Selection"));
            await ClickAsync("Query.ReviewEdits");
            Assert.True(reviewEntire);
            RemoteControlIntegrationTests.CaptureEvidence(window, $"task3-native-query-{width}-{dark}.png");

            var count = fixture.Calls.Count;
            await ClickAsync("OpenQuery");
            await SetAsync("Query.Terms", "Text", "album:\"unclosed");
            await ClickAsync("Query.Submit");
            Assert.Contains("quoted", Text("Query.Error"), StringComparison.Ordinal);
            Assert.Equal(count, fixture.Calls.Count);
            Assert.Equal(library.MusicResult.ResultId, grid.ResultId);

            await ClickAsync("OpenInspection");
            await WaitAsync(() => native.Inspection?.Media is { Available: 1, Missing: 5 }, window, token);
            Assert.Contains("5 missing files", Text("Inspection.Availability"), StringComparison.Ordinal);
            RemoteControlIntegrationTests.CaptureEvidence(window, $"task3-native-inspection-{width}-{dark}.png");

            await File.WriteAllBytesAsync(Path.Combine(fixture.Locations.MusicRoot, "Cedar", "Atlantic.flac"), [5, 6, 1], token);
            await ClickAsync("Inspection.Refresh");
            await WaitAsync(() => native.Inspection?.Media is { Available: 2, Missing: 4 }, window, token);
            Assert.Contains("4 missing files", Text("Inspection.Availability"), StringComparison.Ordinal);
            await ClickAsync("Inspection.Return");
            Assert.False(panel.Dialog.IsVisible);
            Assert.Equal(2, library.MusicResult!.Count);
        }, token, allowedProperties: ["Text", "SelectedIndex"]);
    }

    private static async Task WaitAsync(Func<bool> ready, Window window, CancellationToken token)
    {
        var deadline = DateTime.UtcNow.AddSeconds(12);
        while (!ready())
        {
            Assert.True(DateTime.UtcNow < deadline, "The native Library screen did not settle.");
            await Task.Delay(35, token);
            window.UpdateLayout();
        }
    }

    private sealed class QueryScreenRow
    {
        public string Title { get; internal set; } = string.Empty;
    }
}
