using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using BeetsMan.Host.Contracts.V1;
using Xunit;
using Contract = BeetsMan.Desktop.Tests.FluentSettingsLayoutAssertions;
using Driver = BeetsMan.Desktop.Tests.FluentSettingsInteractionDriver;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Measures the actual Settings text and path controls after layout.</summary>
/// <remarks>2026-12-29: Bind the independent width and browse visibility checks to TEST-SETTINGS-002#ac-settings-field-layout-regression.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class SettingsFieldLayoutScreenTests
{
    /// <summary>Verifies the production theme on actual grid, list and custom row presenters.</summary>
    /// <remarks>2026-12-29: Bind row brushes and a live theme change for TEST-DESKTOPSTYLE-001#ac-native-row-coverage.</remarks>
    [Fact]
    public async Task ThemeChangeKeepsGridAndListRowsAlternating()
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            string[] rows = ["Alpha", "Bravo", "Charlie", "Delta"];
            var grid = new DataGrid { Height = 200, AutoGenerateColumns = false, ItemsSource = rows };
            grid.Columns.Add(new DataGridTextColumn { Header = "Name", Binding = new Avalonia.Data.Binding(".") });
            var list = new ListBox { Height = 150, ItemsSource = rows };
            var custom = DesktopTheme.StyleDataList(new StackPanel());
            custom.Children.AddRange(rows.Select(row => new Border { Child = new TextBlock { Text = row } }));
            var window = new Window { Width = 640, Height = 560, Content = new StackPanel { Children = { grid, list, custom } } };
            window.Show();
            try
            {
                await Verify(ThemeVariant.Light, "#FAFBFE", "#EEF2F9");
                await Verify(ThemeVariant.Dark, "#272D3B", "#31394A");
                var hidden = custom.Children[1];
                hidden.IsVisible = false;
                await Verify(ThemeVariant.Dark, "#272D3B", "#31394A");
                hidden.IsVisible = true;
                custom.Children.Move(3, 0);
                await Verify(ThemeVariant.Light, "#FAFBFE", "#EEF2F9");

                // 2026-12-29: Exercise the displayed index after a viewport move for TEST-DESKTOPSTYLE-001#ac-layout-and-recycling.
                var longList = Enumerable.Range(0, 40).Select(index => index.ToString("D2", System.Globalization.CultureInfo.InvariantCulture)).ToArray();
                grid.ItemsSource = longList;
                await Layout();
                grid.ScrollIntoView(longList[25], column: null);
                await Layout();
                var recycled = grid.GetVisualDescendants().OfType<DataGridRow>()
                    .Where(row => row.Index >= 0 && row.IsEffectivelyVisible)
                    .OrderBy(row => row.Index).ToArray();
                Assert.Contains(recycled, row => row.Index == 25);
                Assert.True(recycled[0].Index > 0);
                Contract.VerifyAlternatingRows(recycled.Select(row => Surface(row.Background)).ToArray(),
                    Color.Parse("#FAFBFE"), Color.Parse("#EEF2F9"), recycled[0].Index);
            }
            finally { window.Close(); }
            return true;

            async Task Verify(ThemeVariant theme, string normal, string alternate)
            {
                window.RequestedThemeVariant = theme;
                await Layout();
                var even = Color.Parse(normal);
                var odd = Color.Parse(alternate);
                Contract.VerifyAlternatingRows(grid.GetVisualDescendants().OfType<DataGridRow>().Select(row => Surface(row.Background)).ToArray(), even, odd);
                Contract.VerifyAlternatingRows(list.GetVisualDescendants().OfType<ListBoxItem>().Select(row => Surface(row.Background)).ToArray(), even, odd);
                Contract.VerifyAlternatingRows(custom.Children.OfType<Border>().Where(row => row.IsVisible)
                    .Select(row => Surface(row.Background)).ToArray(), even, odd);
            }

            async Task Layout()
            {
                await Avalonia.Threading.Dispatcher.UIThread.InvokeAsync(static () => { }, Avalonia.Threading.DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
            }

            static Color Surface(IBrush? brush) => Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color;
        }, token);
    }

    /// <summary>Verifies the editable path rows and wide or compact text fields on the real Settings panels.</summary>
    [Theory]
    [InlineData(440, true)]
    [InlineData(1080, false)]
    public async Task SettingsFieldsFillTheRowAndKeepBrowseActionsVisible(int width, bool compact)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var dispatcher = new RequestDispatcher.Builder()
                .RegisterQuery<GetNativeLibraryBinding, NativeLibraryBinding?>(new UnboundLibrary()).Build();
            var services = new PresentationServices(dispatcher, new AvaloniaUiScheduler());
            using var model = new SettingsViewModel(services, Guid.NewGuid(), setupProfileId: Guid.NewGuid());
            var setup = new NativeCatalogSetupPanel(model, "Music");
            var playback = new NativePlaybackSettingsPanel(model);
            using var diagnostics = new DiagnosticsViewModel(services, Guid.NewGuid());
            var minimumWidthToggle = new ToggleSwitch { MinWidth = 182, OnContent = "On", OffContent = "Off" };
            var toggleCard = WorkspaceChrome.SettingsPageCard("Sample notification toggle", "Test.Settings.ToggleCard", minimumWidthToggle);
            var body = new StackPanel { Children = { setup.Card, playback.Pane, new DiagnosticsView(diagnostics), toggleCard } };
            var window = new Window { Content = new ScrollViewer { Content = body }, Width = width, Height = 900 };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (_, _, _) =>
            {
                setup.SetActive(true);
                await model.LoadNativeCatalogSetupCommand.ExecutionTask!.WaitAsync(token);
                Assert.True(model.NativeSetupOwnerLoaded);
                window.UpdateLayout();
                VerifyPath("Configuration", "ChooseConfiguration");
                VerifyPath("Catalog", "ChooseCatalog");
                VerifyPath("Music", "ChooseMusic");
                VerifySetupAction(Find<Button>("Settings.Library.NativeSetup.Selection.Preview"));

                var toggle = Find<ToggleSwitch>("Settings.Playback.LevelingEnabled");
                var toggleRow = Assert.IsType<Grid>(toggle.Parent);
                Assert.Equal(compact ? 1 : 0, Grid.GetRow(toggle));
                Contract.VerifyRightAligned(toggleRow.Bounds.Width, toggle.Bounds.Left, toggle.Bounds.Right, "Loudness leveling");
                Driver.VerifyVisibleSwitchRightEdge(minimumWidthToggle, Assert.IsType<Grid>(toggleCard.Child), "Notification toggle");

                var target = Find<TextBox>("Settings.Playback.LoudnessTarget");
                var targetRow = Assert.IsType<Grid>(target.Parent);
                Assert.Equal(compact ? 1 : 0, Grid.GetRow(target));
                var targetLabel = Assert.Single(targetRow.GetVisualDescendants().OfType<TextBlock>(),
                    label => label.Text == "Loudness target (LUFS)");
                var labelLeft = Assert.IsType<Point>(targetLabel.TranslatePoint(default, targetRow)).X;
                Contract.VerifyEditorBetweenEdges(targetRow.Bounds.Width, labelLeft + targetLabel.DesiredSize.Width,
                    target.Bounds.Left, target.Bounds.Right, compact);
                Driver.VerifyControlRightEdge(Find<Button>("Settings.Playback.ReloadPolicy"), targetRow, "Reload playback settings");

                var genre = Find<TextBox>("Settings.Playback.Genre");
                var mappingRow = Assert.IsType<Grid>(genre.Parent);
                var assign = Find<Button>("Settings.Playback.AssignGenre");
                Assert.Same(mappingRow, assign.Parent);
                Assert.True(genre.Bounds.Width > 0);
                Contract.VerifyInputRow(mappingRow.Bounds.Width, assign.Bounds.Right, pathInput: false, browseVisible: false);

                var correlation = Find<TextBox>("Diagnostics.Correlation");
                var filterRow = Assert.IsType<Grid>(correlation.Parent);
                var openLogs = Find<Button>("SCR03.C01");
                Assert.Same(filterRow, openLogs.Parent);
                Assert.True(correlation.Bounds.Width >= filterRow.Bounds.Width * (compact ? 0.3 : 0.6));
                Contract.VerifyInputRow(filterRow.Bounds.Width, openLogs.Bounds.Right, pathInput: false, browseVisible: false);
                RemoteControlIntegrationTests.CaptureEvidence(window, $"settings-editable-fields-{width}.png");

                void VerifyPath(string field, string action)
                {
                    var input = Find<TextBox>($"Settings.Library.NativeSetup.{field}");
                    var browse = Find<Button>($"Settings.Library.NativeSetup.{action}");
                    var row = Assert.IsType<Grid>(input.Parent);
                    Assert.Same(row, browse.Parent);
                    Assert.True(input.Bounds.Width >= 120,
                        $"{field} editor {input.Bounds}; picker {browse.Bounds}; row {row.Bounds}; card {setup.Card.Bounds}; visible {input.IsEffectivelyVisible}.");
                    Assert.InRange(browse.Bounds.Left - input.Bounds.Right, 0, 16);
                    Contract.VerifyRightAligned(row.Bounds.Width, browse.Bounds.Left, browse.Bounds.Right, action);
                    VerifySetupAction(browse);
                    Contract.VerifyInputRow(row.Bounds.Width, browse.Bounds.Right - input.Bounds.Left, pathInput: true,
                        browseVisible: browse.IsEffectivelyVisible);
                }

                void VerifySetupAction(Button button)
                {
                    var start = Assert.IsType<Point>(button.TranslatePoint(default, setup.Card)).X;
                    var right = setup.Card.Bounds.Width - setup.Card.Padding.Right - setup.Card.BorderThickness.Right;
                    Contract.VerifyRightAligned(right, start, start + button.Bounds.Width,
                        AutomationProperties.GetAutomationId(button) ?? "Native library setup action");
                }

                T Find<T>(string id) where T : Control => Assert.Single(body.GetVisualDescendants().OfType<T>(),
                    control => AutomationProperties.GetAutomationId(control) == id);
            }, token);
            return true;
        }, token);
    }

    /// <summary>Provides the unbound owner state in the mounted path editor fixture.</summary>
    /// <remarks>2026-12-29: Exercise the normal setup load for TEST-SETTINGS-002#ac-settings-field-layout-regression.</remarks>
    private sealed class UnboundLibrary : IQueryHandler<GetNativeLibraryBinding, NativeLibraryBinding?>
    {
        /// <inheritdoc />
        public Task<Outcome<NativeLibraryBinding?>> HandleAsync(
            GetNativeLibraryBinding query, RequestContext context, CancellationToken cancellationToken) =>
            Task.FromResult<Outcome<NativeLibraryBinding?>>(new Outcome<NativeLibraryBinding?>.Success(null));
    }
}
