using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Views;
using Xunit;
using static BeetsMan.Desktop.Tests.MusicGridBehaviorMockTests;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Binds the unchanged fit and wrap cases to the shared Avalonia control's own divider handling.</summary>
/// <remarks>2026-12-04: Observe the real measurements and rendered text for TEST-MUSICGRID-001.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
[Trait("Category", "Integration")]
public sealed class MusicGridGeometryBindingTests
{
    [Theory]
    [InlineData("LongestValue")]
    [InlineData("WiderHeading")]
    [InlineData("MaximumWidth")]
    public async Task MusicGridSharedBehaviorsFitAndWrap(string scenario)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var window = new Window { Width = 725, Height = 350 };
            window.Show();
            try
            {
                await Task.Run(() => VerifyColumnGeometry(new GeometryBinding(window, token), scenario), token);
            }
            finally { window.Close(); }
            return true;
        }, token);
    }

    private sealed class GeometryBinding(Window window, CancellationToken token) : IColumnGeometryObservation
    {
        private MusicGridControl<GeometryRow> grid = null!;
        private DataGridColumn title = null!;
        private string heading = "";
        private readonly List<string> measured = [];
        private int fits;
        private int resizes;
        private int sorts;
        private int activations;

        public IReadOnlyList<int> VisibleOffsets => OnUi(() => (IReadOnlyList<int>)[..
            grid.GetVisualDescendants().OfType<DataGridRow>().Where(row => row.IsEffectivelyVisible)
                .Select(row => Assert.IsType<GeometryRow>(row.DataContext).Offset)]);

        public IReadOnlyList<string> MeasuredForFit => OnUi(() => measured.ToArray());

        public void Open(string host, string header, string[] titles) => OnUi(async () =>
        {
            heading = header;
            fits = resizes = sorts = activations = 0;
            measured.Clear();
            grid = new MusicGridControl<GeometryRow> { Name = host + "MusicGrid", FontSize = 18 };
            grid.AddTextColumn("A", nameof(GeometryRow.Offset), row => row.Offset.ToString(CultureInfo.InvariantCulture), 56, fixedWidth: true);
            title = grid.AddTextColumn(header, nameof(GeometryRow.Title), row => row.Title, 98, fixedWidth: true,
                textEms: header.Length > 5 ? 14 : 7);
            // Avalonia accepts a finite limit before the column is attached to the grid.
            grid.Columns.Remove(title);
            title.MaxWidth = 180;
            grid.Columns.Add(title);
            grid.AddTextColumn("B", nameof(GeometryRow.Offset), row => row.Offset.ToString(CultureInfo.InvariantCulture), 80, fixedWidth: true);
            grid.ColumnLayout.FitMeasured += sample =>
            {
                if (string.Equals(sample, heading, StringComparison.Ordinal))
                    fits++;
                measured.Add(sample);
            };
            grid.Sorting += (_, _) => sorts++;
            grid.BindActivation(_ =>
            {
                activations++;
                return Task.CompletedTask;
            });
            grid.ItemsSource = titles.Select((text, index) => new GeometryRow(index, text)).ToArray();
            window.Content = grid;
            await Settle();
            // Exercise different effective heading and cell fonts on the real control so the visible title can wrap at the minimum.
            Header().FontSize = header.Length > 5 ? 4 : 8;
            await Settle();
        });

        public double MeasureNaturalWidth(string text) => OnUi(() =>
        {
            if (text == heading)
            {
                var header = Header();
                var reserved = header.TryFindResource("DataGridSortIconMinWidth", out var value) && value is double width ? width : 0;
                return Measure(text, header.FontFamily, header.FontStyle, header.FontWeight, header.FontStretch, header.FontSize, header.FlowDirection) +
                    Insets(header.Padding) + Insets(header.BorderThickness) + reserved + header.FontSize / 3;
            }

            var sample = Cell(0);
            var cell = Assert.IsAssignableFrom<DataGridCell>(sample.FindAncestorOfType<DataGridCell>());
            return Measure(text, sample.FontFamily, sample.FontStyle, sample.FontWeight, sample.FontStretch, sample.FontSize, sample.FlowDirection) +
                Insets(sample.Margin) + Insets(sample.Padding) + Insets(cell.Padding) + Insets(cell.BorderThickness);
        });

        public ColumnGeometry ReadTitleGeometry() => OnUi(() => new ColumnGeometry(title.ActualWidth, title.MinWidth, title.MaxWidth,
            [.. grid.Columns.Where(column => column != title).Select(column => column.ActualWidth)]));

        public GridActions ReadActions() => OnUi(() => new GridActions(sorts, activations, fits, resizes));

        public void DoubleClickTitleDivider() => OnUi(async () =>
        {
            var margin = new Point(window.ClientSize.Width - 6, window.ClientSize.Height - 6);
            window.MouseDown(margin, MouseButton.Left);
            window.MouseUp(margin, MouseButton.Left);
            var edge = Divider();
            window.MouseDown(edge, MouseButton.Left);
            window.MouseUp(edge, MouseButton.Left);
            window.MouseDown(edge, MouseButton.Left);
            window.MouseUp(edge, MouseButton.Left);
            await Settle();
        });

        public void DragTitleDivider(double width) => OnUi(async () =>
        {
            var edge = Divider();
            var before = title.ActualWidth;
            var target = new Point(edge.X + width - before - 2, edge.Y);
            window.MouseDown(edge, MouseButton.Left);
            window.MouseMove(target, RawInputModifiers.LeftMouseButton);
            window.MouseUp(target, MouseButton.Left);
            await Settle();
            if (before != title.ActualWidth)
                resizes++;
        });

        public TitleCell ReadTitleCell(int offset) => OnUi(() =>
        {
            var item = grid.ItemsSource!.Cast<GeometryRow>().ElementAt(offset);
            grid.ScrollIntoView(item, title);
            window.UpdateLayout();
            var cell = Cell(offset);
            var displayed = Assert.IsType<string>(cell.Text);
            var lines = cell.TextLayout.TextLines.Select(line =>
                displayed.Substring(line.FirstTextSourceIndex, Math.Min(line.Length, displayed.Length - line.FirstTextSourceIndex))).ToArray();
            var row = Assert.IsAssignableFrom<DataGridRow>(cell.FindAncestorOfType<DataGridRow>());
            return new TitleCell(lines, row.Bounds.Height);
        });

        private DataGridColumnHeader Header() => Assert.Single(grid.GetVisualDescendants().OfType<DataGridColumnHeader>(),
            item => Equals(item.Content, heading));

        private Point Divider()
        {
            var header = Header();
            return Assert.IsType<Point>(header.TranslatePoint(new Point(header.Bounds.Width - 1, header.Bounds.Height / 2), window));
        }

        private TextBlock Cell(int offset) => Assert.Single(grid.GetVisualDescendants().OfType<TextBlock>(), element =>
            ReferenceEquals(element.Tag, title) && element.DataContext is GeometryRow row && row.Offset == offset && element.IsEffectivelyVisible);

        private async Task Settle()
        {
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
        }

        private void OnUi(Func<Task> action) => Dispatcher.UIThread.InvokeAsync(action).WaitAsync(TimeSpan.FromSeconds(10), token).GetAwaiter().GetResult();
        private T OnUi<T>(Func<T> action) => Dispatcher.UIThread.InvokeAsync(async () =>
        {
            await Settle();
            return action();
        }).WaitAsync(TimeSpan.FromSeconds(10), token).GetAwaiter().GetResult();

        private static double Measure(string text, FontFamily family, FontStyle style, FontWeight weight, FontStretch stretch, double size,
            FlowDirection direction) => new FormattedText(text, CultureInfo.CurrentUICulture, direction, new(family, style, weight, stretch), size,
                Brushes.Transparent).WidthIncludingTrailingWhitespace;

        private static double Insets(Thickness padding) => padding.Left + padding.Right;
    }

    private sealed record GeometryRow(int Offset, string Title);
}
