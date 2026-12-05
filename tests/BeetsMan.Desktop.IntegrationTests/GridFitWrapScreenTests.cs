using System.Collections.Immutable;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Tests;
using BeetsMan.Desktop.Views;
using Xunit;
using static BeetsMan.Desktop.Tests.GridFitWrapAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Verifies fit and wrapping in the real Library and both Queue layouts.</summary>
/// <remarks>2026-11-27: Bind STB03, STB04, TEST-LIBRARY-005, and FR-LIBRARY-003#ac-fit-and-wrap without physical input.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
[Trait("Category", "Integration")]
public sealed class GridFitWrapScreenTests
{
    private const string WrapTitle = "The Long Way Home Across the Water";
    private const string LongestTitle = "The railway out of town ended where the river finally crossed the bay after midnight";
    private static readonly ImmutableArray<CatalogRow> Tracks = [.. Enumerable.Range(1, 76).Select(index =>
    {
        var id = new Guid(index, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        var title = index switch { 2 => WrapTitle, 76 => LongestTitle, _ => $"Track {index}" };
        return new CatalogRow(id, title, [id], "Lena Vale", "Northern Lines", "Rock", index, Duration: TimeSpan.FromMinutes(3));
    })];

    /// <summary>Fits a real divider to offscreen values, then uses the existing drag to wrap a real row.</summary>
    /// <remarks>2026-11-27: Assert exact fitted width, real multiline layout, and no unrelated catalog or playback action for TEST-LIBRARY-005.</remarks>
    /// <remarks>2026-11-27: Verify live font-relative minimums and wrapping at both whitespace extremes for TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
    /// <remarks>2026-11-28: Execute the Library's fit, drag and sort at the narrow large-font layout for TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
    [Theory]
    [InlineData("library", false)]
    [InlineData("queue", false)]
    [InlineData("compact", false)]
    [InlineData("library", true)]
    [InlineData("search", false)]
    [InlineData("search", true)]
    [InlineData("saved", false)]
    [InlineData("saved", true)]
    [InlineData("editor", false)]
    [InlineData("editor", true)]
    [InlineData("queue", true)]
    [InlineData("compact", true)]
    public async Task GridFitAndWrap_MatchesContract(string area, bool limitWidth)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var port = new GridPorts(Guid.NewGuid());
            var bus = ContinuousTestCatalog.Register(new RequestDispatcher.Builder(), port)
                .RegisterCommand<CreatePlaylistDraft, PlaylistDraft>(port)
                .RegisterCommand<EnqueueTracks, PlaybackState>(port).RegisterCommand<PlayQueueEntry, PlaybackState>(port).Build();
            var services = new PresentationServices(bus, new AvaloniaUiScheduler());
            var playback = new PlaybackPresentation(port.State.SessionId);
            playback.Apply(port.State);
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var queue = new QueueViewModel(services, playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            var isLibrary = area is "library" or "search" or "saved" or "editor";
            var isEditor = area == "editor";
            var metadata = Tracks.ToDictionary(track => track.Id);
            Control view = isLibrary ? new LibraryView(library, draft) : new QueueView(queue, draft, metadata.GetValueOrDefault,
                compact: area == "compact", () => { });
            var gridId = isEditor ? "Library.Playlist.Order" : isLibrary ? "Library.Details" : "Queue.Order";
            var headerTitle = isLibrary ? "Title" : "Track";
            var window = new Window { Width = 1920, Height = 530, Content = view };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (remote, headers, deadline) =>
            {
                if (isLibrary)
                {
                    var category = area == "search" ? CatalogCategory.Search : CatalogCategory.Tracks;
                    var filter = new CatalogFilter("track", PlaylistId: area == "saved" ? Guid.NewGuid() : null);
                    await library.OpenMusicGridCommand.ExecuteAsync(new(category, filter, new(CatalogSortKey.TrackNumber)));
                    if (isEditor)
                    {
                        var result = Assert.IsType<MusicGridResult>(library.MusicResult);
                        await library.ShowMusicGridRangeCommand.ExecuteAsync(new(result.ResultId, 64, 12));
                        await draft.NewCommand.ExecuteAsync(null);
                    }
                }
                window.UpdateLayout();

                var snapshot = await remote.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                Assert.Single(snapshot.Nodes, node => node.AutomationId == gridId && node.IsVisible);
                var grid = Assert.Single(view.GetVisualDescendants().OfType<DataGrid>(), item => AutomationProperties.GetAutomationId(item) == gridId);
                var title = Assert.Single(grid.Columns, column => Equals(column.Header, headerTitle));
                Assert.All(grid.Columns, column => Assert.True(column.MinWidth > 0));
                if (limitWidth)
                {
                    // Avalonia applies a maximum during attachment without resizing from the old infinite limit.
                    var index = grid.Columns.IndexOf(title);
                    grid.Columns.RemoveAt(index);
                    title.MaxWidth = Math.Max(title.MinWidth + 90, 280);
                    grid.Columns.Insert(index, title);
                }
                window.UpdateLayout();

                var sorter = 0;
                grid.Sorting += (_, _) => sorter++;
                var initialReadCount = port.Reads;
                var offscreen = !grid.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == LongestTitle && text.IsEffectivelyVisible);
                var sample = RequireTitle(WrapTitle);
                var natural = MeasureUnwrapped(sample, LongestTitle);
                var maximum = title.MaxWidth;
                Assert.True(natural > title.MinWidth + 38);
                if (limitWidth)
                    Assert.True(natural > maximum);
                else
                    Assert.True(double.IsPositiveInfinity(maximum));
                var neighbors = NeighborWidths();
                if (!limitWidth)
                    RemoteControlIntegrationTests.CaptureEvidence(window, $"{area}-column-ready.png");

                // RemoteControl locates the real grid. The headless pointer supplies Avalonia's native click count.
                var edge = Divider();
                await FitAsync(edge, Math.Clamp(natural, title.MinWidth, maximum));

                VerifyFit(new(title.ActualWidth, title.MinWidth, maximum, title.MinWidth, natural, offscreen, neighbors,
                    NeighborWidths(), sorter, port.Activations));
                Assert.Equal(initialReadCount, port.Reads);
                Assert.Same(port.State, playback.State);
                if (!limitWidth)
                    RemoteControlIntegrationTests.CaptureEvidence(window, $"{area}-column-fitted.png");

                var shortHeight = GetRow(RequireTitle("Track 1")).Bounds.Height;
                edge = Divider();
                var headerRegion = Assert.Single(grid.GetVisualDescendants().OfType<DataGridColumnHeadersPresenter>());
                if (window.TranslatePoint(edge, headerRegion) is { } local &&
                    local.X >= Math.Min(headerRegion.Bounds.Width, grid.Bounds.Width) - 8)
                {
                    var neighbor = grid.Columns.Single(column => column.DisplayIndex == title.DisplayIndex + 1);
                    grid.ScrollIntoView(grid.ItemsSource!.Cast<object>().First(), neighbor);
                    await ObserveLayoutAsync();
                    edge = Divider();
                }
                Tap(new Point(4, window.ClientSize.Height - 4));
                window.MouseMove(edge);
                Assert.True(Header().IsPointerOver, $"The {area} divider at {edge} must be pointer-accessible.");
                var intended = new Point(edge.X - (title.ActualWidth - title.MinWidth + 30), edge.Y);
                window.MouseDown(edge, MouseButton.Left);
                window.MouseMove(intended, RawInputModifiers.LeftMouseButton);
                window.MouseUp(intended, MouseButton.Left);
                await ObserveLayoutAsync();

                Assert.InRange(title.ActualWidth, title.MinWidth - 0.5, title.MinWidth + 1);
                var wrapped = RequireTitle(WrapTitle);
                VerifyWrap(new(shortHeight, GetRow(wrapped).Bounds.Height, wrapped.TextLayout.TextLines.Count,
                    wrapped.Text == WrapTitle && wrapped.TextWrapping == TextWrapping.Wrap && wrapped.TextTrimming == TextTrimming.None));
                Assert.Equal(initialReadCount, port.Reads);
                Assert.Equal(0, sorter);
                Assert.Equal(0, port.Activations);
                if (!limitWidth)
                    RemoteControlIntegrationTests.CaptureEvidence(window, $"{area}-column-wrapped.png");

                if (!limitWidth)
                    await VerifyWhitespaceAsync();

                async Task VerifyWhitespaceAsync()
                {
                    var normalMinimum = title.MinWidth;
                    var titleHeader = Header();
                    var normalHeader = titleHeader.Padding;
                    var originalFontSize = titleHeader.FontSize;
                    var requiredRating = MeasureRatingTarget();
                    try
                    {
                        DesktopSpacing.Apply(AppearancePreferences.Minimal);
                        await ObserveLayoutAsync();
                        Assert.Equal(originalFontSize, Header().FontSize);
                        Assert.Equal(normalHeader.Left * 0.75, Header().Padding.Left);
                        var minimalMinimum = title.MinWidth;
                        var minimalRating = MeasureRatingTarget();
                        DesktopSpacing.Apply(AppearancePreferences.Spacious);
                        await ObserveLayoutAsync();
                        Assert.Equal(originalFontSize, Header().FontSize);
                        Assert.Equal(normalHeader.Left * 1.25, Header().Padding.Left);
                        var spaciousMinimum = title.MinWidth;
                        var spaciousRating = MeasureRatingTarget();
                        Assert.True(title.ActualWidth >= title.MinWidth);
                        window.Width = 760;
                        titleHeader.FontSize = originalFontSize + 6;
                        await ObserveLayoutAsync();
                        await ObserveLayoutAsync();
                        var text = RequireTitle(WrapTitle);
                        Assert.Equal(TextWrapping.Wrap, text.TextWrapping);
                        Assert.Equal(TextTrimming.None, text.TextTrimming);
                        Assert.True(text.Bounds.Height + 0.5 >= text.TextLayout.Height && GetRow(text).Bounds.Height + 0.5 >= text.TextLayout.Height,
                            $"Wrapped text requires {text.TextLayout.Height} DIP. Cell text has {text.Bounds.Height} and row has {GetRow(text).Bounds.Height}.");
                        WhitespaceAssertions.VerifyGridLayout(new(normalMinimum, minimalMinimum, spaciousMinimum, title.MinWidth,
                            grid.Bounds.Width, window.Bounds.Width, Math.Min(minimalRating, spaciousRating), requiredRating,
                            text.TextLayout.TextLines.Count, grid.CanUserSortColumns && title.CanUserSort,
                            grid.CanUserResizeColumns && title.CanUserResize));
                        if (area == "library")
                            await VerifyNarrowLibraryAsync(originalFontSize);
                    }
                    finally
                    {
                        titleHeader.ClearValue(TemplatedControl.FontSizeProperty);
                        DesktopSpacing.Apply(AppearancePreferences.Normal);
                    }

                    double MeasureRatingTarget()
                    {
                        if (!isLibrary || isEditor)
                            return 0;
                        var stars = RatingStars();
                        Assert.Equal(5, stars.Length);
                        Assert.All(stars, star => Assert.NotNull(star.Command));
                        return stars.Min(star => star.Bounds.Width);
                    }
                }

                async Task VerifyNarrowLibraryAsync(double baseFont)
                {
                    // The fit-to-offscreen case above already checks the longest row. Use the wrapping
                    // title here so a single drag can reach the minimum inside the narrow window.
                    port.UseNarrowRows = true;
                    await library.OpenMusicGridCommand.ExecuteAsync(new(CatalogCategory.Tracks, new("track"), new(CatalogSortKey.TrackNumber)));
                    await ObserveLayoutAsync();
                    var fittedReference = MeasureUnwrapped(RequireTitle(WrapTitle), WrapTitle);
                    var edge = Divider();
                    await FitAsync(edge, Math.Max(title.MinWidth, fittedReference));
                    var fitted = title.ActualWidth;
                    var row = grid.ItemsSource!.Cast<LibraryView.LibraryDetail>().First();
                    var length = Assert.Single(grid.Columns, column => Equals(column.Header, "Length"));
                    grid.ScrollIntoView(row, length);
                    await ObserveLayoutAsync();
                    edge = Divider();
                    var headerRegion = Assert.Single(grid.GetVisualDescendants().OfType<DataGridColumnHeadersPresenter>());
                    var localEdge = window.TranslatePoint(edge, headerRegion)!.Value;
                    Assert.InRange(localEdge.X, 2, headerRegion.Bounds.Width - 2);
                    var intended = new Point(edge.X - (fitted - title.MinWidth + 30), edge.Y);
                    window.MouseDown(edge, MouseButton.Left);
                    window.MouseMove(intended, RawInputModifiers.LeftMouseButton);
                    window.MouseUp(intended, MouseButton.Left);
                    await ObserveLayoutAsync();
                    var dragged = title.ActualWidth;
                    Assert.InRange(dragged, title.MinWidth - 0.5, title.MinWidth + 1);
                    grid.ScrollIntoView(row, title);
                    await ObserveLayoutAsync();
                    var wrappedLines = RequireTitle(WrapTitle).TextLayout.TextLines.Count;
                    var font = Header().FontSize;
                    var ratingColumn = Assert.Single(grid.Columns, column => Equals(column.Header, "Rating"));
                    grid.ScrollIntoView(row, ratingColumn);
                    await ObserveLayoutAsync();
                    var scroll = Assert.Single(grid.GetVisualDescendants().OfType<ScrollBar>(),
                        bar => bar.Orientation == Orientation.Horizontal && bar.IsEffectivelyVisible);
                    var cells = Assert.Single(grid.GetVisualDescendants().OfType<DataGridRowsPresenter>());
                    var stars = RatingStars().Select(star => WhitespaceGeometry.Observe(star, cells)).ToArray();
                    RemoteControlIntegrationTests.CaptureEvidence(window, "library-whitespace-narrow-large-font.png");

                    grid.ScrollIntoView(row, title);
                    await ObserveLayoutAsync();
                    var header = Header();
                    var beforeSort = port.Reads;
                    var middle = new Point(header.Bounds.Width / 2, header.Bounds.Height / 2);
                    var localMiddle = header.TranslatePoint(middle, headerRegion)!.Value;
                    Assert.InRange(localMiddle.X, 2, headerRegion.Bounds.Width - 2);
                    Tap(header.TranslatePoint(middle, window)!.Value);
                    await Assert.IsAssignableFrom<Task>(library.SortMusicGridCommand.ExecutionTask).WaitAsync(token);
                    Assert.Equal(CatalogSortKey.Title, library.Page!.Sort.Key);
                    WhitespaceAssertions.VerifyNarrowGrid(new(scroll.ViewportSize, window.ClientSize.Width, font, baseFont,
                        scroll.Maximum, fitted, fittedReference, dragged, title.MinWidth, port.Reads - beforeSort, port.Activations,
                        wrappedLines, stars));
                }

                Button[] RatingStars()
                {
                    var prefix = $"Library.Rating.{Tracks[0].Id:N}.";
                    return [.. grid.GetVisualDescendants().OfType<Button>()
                        .Where(button => AutomationProperties.GetAutomationId(button)?.StartsWith(prefix, StringComparison.Ordinal) == true)];
                }

                TextBlock RequireTitle(string value) => Assert.Single(grid.GetVisualDescendants().OfType<TextBlock>(),
                    text => text.Text == value && text.IsEffectivelyVisible);
                double[] NeighborWidths() => [.. grid.Columns.Where(column => column != title).Select(column => column.ActualWidth)];
                Point Divider()
                {
                    var header = Header();
                    return header.TranslatePoint(new Point(header.Bounds.Width - 1, header.Bounds.Height / 2), window)!.Value;
                }
                DataGridColumnHeader Header() => Assert.Single(grid.GetVisualDescendants().OfType<DataGridColumnHeader>(), item => Equals(item.Content, headerTitle));
                void Tap(Point point)
                {
                    window.MouseDown(point, MouseButton.Left);
                    window.MouseUp(point, MouseButton.Left);
                }
                async Task FitAsync(Point edge, double expected)
                {
                    // Reset the headless pointer's click count between windows and between drags.
                    Tap(new Point(window.ClientSize.Width - 3, window.ClientSize.Height - 3));
                    Tap(edge);
                    Tap(edge);
                    var stop = System.Diagnostics.Stopwatch.StartNew();
                    do
                    {
                        await ObserveLayoutAsync();
                        if (Math.Abs(title.ActualWidth - expected) <= 2)
                            return;
                        await Task.Delay(16, token);
                    }
                    while (stop.Elapsed < TimeSpan.FromSeconds(4));
                }
                async Task ObserveLayoutAsync()
                {
                    await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
                    window.UpdateLayout();
                }
            }, token);
            return true;
        }, token);
    }

    /// <summary>Measures the independent unwrapped fixture using the realized text style and its margin.</summary>
    private static double MeasureUnwrapped(TextBlock sample, string title)
    {
        var reference = new TextBlock
        {
            Text = title, TextWrapping = TextWrapping.NoWrap, FontFamily = sample.FontFamily, FontSize = sample.FontSize,
            FontStretch = sample.FontStretch, FontWeight = sample.FontWeight, FontStyle = sample.FontStyle,
            Padding = sample.Padding, Margin = sample.Margin, FlowDirection = sample.FlowDirection
        };
        reference.Measure(Size.Infinity);
        return reference.DesiredSize.Width;
    }

    /// <summary>Finds the actual row that measured the displayed text.</summary>
    private static DataGridRow GetRow(TextBlock text) => Assert.IsType<DataGridRow>(text.FindAncestorOfType<DataGridRow>());

    /// <summary>Supplies catalog and ordered queue rows while counting all attempted activation commands.</summary>
    private sealed class GridPorts(Guid sessionId) : IQueryHandler<BrowseCatalog, CatalogPage>, ICommandHandler<EnqueueTracks, PlaybackState>,
        ICommandHandler<PlayQueueEntry, PlaybackState>, ICommandHandler<CreatePlaylistDraft, PlaylistDraft>
    {
        internal int Reads { get; private set; }
        internal int Activations { get; private set; }
        internal bool UseNarrowRows { get; set; }
        internal PlaybackState State { get; } = new(sessionId, 1,
            new QueueSnapshot(1, [.. Tracks.Select(row => new QueueEntry(row.Id, row.Id))], false),
            PlaybackCapabilities.Transport, TransportStatus.Stopped);

        public Task<Outcome<CatalogPage>> HandleAsync(BrowseCatalog query, RequestContext context, CancellationToken token)
        {
            Reads++;
            var rows = query.Category == CatalogCategory.Playlists ? [] : UseNarrowRows ? Tracks[..^1] : Tracks;
            if (query.Filter.PlaylistId is not null)
                rows = rows.Select(row => row with { PlaylistEntryId = row.Id }).ToImmutableArray();
            return Task.FromResult<Outcome<CatalogPage>>(new Outcome<CatalogPage>.Success(new(query.Category, query.Filter, query.Sort, 1, rows)));
        }

        public Task<Outcome<PlaybackState>> HandleAsync(EnqueueTracks command, CommandContext context, CancellationToken token) => Activate();

        public Task<Outcome<PlaybackState>> HandleAsync(PlayQueueEntry command, CommandContext context, CancellationToken token) => Activate();

        public Task<Outcome<PlaylistDraft>> HandleAsync(CreatePlaylistDraft command, CommandContext context, CancellationToken token) =>
            Task.FromResult<Outcome<PlaylistDraft>>(new Outcome<PlaylistDraft>.Success(new(Guid.NewGuid(), 1, "Geometry draft",
                [.. Tracks.Select(track => new PlaylistEntry(Guid.NewGuid(), track.Id))], null)));

        private Task<Outcome<PlaybackState>> Activate()
        {
            Activations++;
            return Task.FromResult<Outcome<PlaybackState>>(new Outcome<PlaybackState>.Success(State));
        }
    }
}
