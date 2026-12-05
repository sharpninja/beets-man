using System.Collections.Immutable;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using CommunityToolkit.Mvvm.Input;
using Grpc.Core;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Exercises the Library Details grid and inline playlist workflow using its real command contracts.</summary>
/// <remarks>2026-11-26: Cover STB03 browse, selected tracks, and draft save for FR-LIBRARY-001#ac-browse and FR-DISPATCH-001#ac-routing.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class LibraryScreenIntegrationTests
{
    private static readonly string[] Columns = ["#", "Title", "Length", "Rating", "Contributing artist", "Album", "Genre"];

    /// <summary>Checks that resize leaves the query alone and preserves width across sort and scrolling.</summary>
    /// <remarks>2026-12-04: Replace the frozen Phase 0 page action with a continuous offset for FR-MUSICGRID-001.</remarks>
    /// <remarks>2026-11-27: Verify a real manual resize and reject an immovable column for FR-LIBRARY-001#ac-browse and TEST-LIBRARY-002.</remarks>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "Integration")]
    public async Task ColumnGesturesPreserveTheFilterAndWidthAcrossRanges(bool allowResize)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch<bool>(async () =>
        {
            var port = new ScriptedLibrary(continuousCatalog: true);
            var services = new PresentationServices(
                ContinuousTestCatalog.Register(new RequestDispatcher.Builder(), port).Build(), new AvaloniaUiScheduler());
            var playback = new PlaybackPresentation(Guid.NewGuid());
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            var root = new LibraryView(library, draft);
            var window = new Window { Width = 1320, Height = 650, Content = root };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
            {
                var filter = new CatalogFilter(Text: "crossing");
                await library.OpenMusicGridCommand.ExecuteAsync(new(CatalogCategory.Tracks, filter, new(CatalogSortKey.TrackNumber)));
                window.UpdateLayout();
                var grid = Assert.Single(root.GetVisualDescendants().OfType<DataGrid>(), item => AutomationProperties.GetAutomationId(item) == "Library.Details");
                var number = Assert.Single(grid.Columns, column => Equals(column.Header, "# ↑"));
                var numberHeader = Assert.Single(grid.GetVisualDescendants().OfType<DataGridColumnHeader>(), item => Equals(item.Content, "# ↑"));
                var initialWidth = number.ActualWidth;

                async Task ResizeAsync()
                {
                    var edge = numberHeader.TranslatePoint(new Point(numberHeader.Bounds.Width - 1, numberHeader.Bounds.Height / 2), window)!.Value;
                    var moved = new Point(edge.X + 36, edge.Y);
                    window.MouseDown(edge, MouseButton.Left);
                    window.MouseMove(moved, RawInputModifiers.LeftMouseButton);
                    window.MouseUp(moved, MouseButton.Left);
                    await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
                    window.UpdateLayout();
                    Assert.True(number.ActualWidth > initialWidth + 20, "Dragging the Details divider must resize the selected column.");
                }

                if (!allowResize)
                {
                    number.CanUserResize = false;
                    var rejected = await Assert.ThrowsAnyAsync<XunitException>(ResizeAsync);
                    Assert.Contains("must resize the selected column", rejected.Message, StringComparison.Ordinal);
                    return;
                }

                RemoteControlIntegrationTests.CaptureEvidence(window, "stb03-details-before-resize.png");
                await ResizeAsync();
                Assert.Single(port.Reads);
                var resizedWidth = number.ActualWidth;
                RemoteControlIntegrationTests.CaptureEvidence(window, "stb03-details-after-resize.png");
                var ratingId = $"Library.Rating.{port.Tracks[0].Id:N}.";
                AssertRatingStarsReachable(window, RatingStars());
                var title = Assert.Single(grid.GetVisualDescendants().OfType<DataGridColumnHeader>(), item => Equals(item.Content, "Title"));
                var point = title.TranslatePoint(new Point(title.Bounds.Width / 2, title.Bounds.Height / 2), window)!.Value;
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
                await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
                await Assert.IsAssignableFrom<Task>(library.SortMusicGridCommand.ExecutionTask).WaitAsync(token);
                var sort = new CatalogSort(CatalogSortKey.Title);
                Assert.Equal(new BrowseCatalog(CatalogCategory.Tracks, filter, sort), port.Reads.Last());
                Assert.Contains(grid.Columns, column => Equals(column.Header, "Title ↑"));
                Assert.InRange(number.ActualWidth, resizedWidth - 0.5, resizedWidth + 0.5);
                var snapshot = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                Assert.DoesNotContain(snapshot.Nodes, item => item.AutomationId is "Library.NextPage" or "Library.PreviousPage" && item.IsVisible);
                var result = Assert.IsType<MusicGridResult>(library.MusicResult);
                Assert.Equal(137, result.Count);
                await library.ShowMusicGridRangeCommand.ExecuteAsync(new(result.ResultId, 119, 12)).WaitAsync(token);
                var later = Assert.IsType<MusicGridRange>(library.MusicRange);
                Assert.Equal(result.ResultId, later.ResultId);
                Assert.Equal(119, later.Start);
                grid.ScrollIntoView(grid.ItemsSource!.Cast<LibraryView.LibraryDetail>().ElementAt(119), number);
                window.UpdateLayout();
                Assert.Equal(2, port.Reads.Count);
                Assert.Contains(grid.Columns, column => Equals(column.Header, "Title ↑"));
                Assert.InRange(number.ActualWidth, resizedWidth - 0.5, resizedWidth + 0.5);
                RemoteControlIntegrationTests.CaptureEvidence(window, "stb03-details-sorted-later-range.png");
                grid.ScrollIntoView(grid.ItemsSource!.Cast<LibraryView.LibraryDetail>().First(), number);
                AssertRatingStarsReachable(window, RatingStars());
                window.Width = 1080;
                await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
                AssertRatingStarsReachable(window, RatingStars());
                foreach (var header in grid.GetVisualDescendants().OfType<DataGridColumnHeader>()
                             .Where(item => item.Content is "#" or "Length"))
                    AssertHeadingFits(header);
                var scroll = Assert.Single(grid.GetVisualDescendants().OfType<ScrollBar>(), item => item.Name == "PART_HorizontalScrollbar");
                Assert.True(scroll.Maximum > 0, "The narrow grid must expose the remaining columns through horizontal scrolling.");
                Assert.Equal(2, port.Reads.Count);
                RemoteControlIntegrationTests.CaptureEvidence(window, "stb03-details-narrow-rating.png");

                Button[] RatingStars() => grid.GetVisualDescendants().OfType<Button>()
                    .Where(button => AutomationProperties.GetAutomationId(button)?.StartsWith(ratingId, StringComparison.Ordinal) == true)
                    .OrderBy(AutomationProperties.GetAutomationId, StringComparer.Ordinal).ToArray();
            }, token);
            return true;
        }, token);
    }

    /// <summary>Proves the rating pointer probe detects a star clipped by its container.</summary>
    /// <remarks>2026-11-27: Establish the independent hit-test control for FR-LIBRARY-003#ac-track-rating and TEST-LIBRARY-005.</remarks>
    [Theory]
    [InlineData(80, true)]
    [InlineData(26, false)]
    [Trait("Category", "Integration")]
    public async Task RatingPointerProbeDetectsClippedButtons(int width, bool reachable)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch<bool>(async () =>
        {
            var stars = Enumerable.Range(1, 5).Select(value => new Button { Content = value.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Width = 15, MinWidth = 0, Height = 22, Padding = new(0), Background = Avalonia.Media.Brushes.Transparent }).ToArray();
            var row = new StackPanel { Orientation = Avalonia.Layout.Orientation.Horizontal };
            row.Children.AddRange(stars);
            var window = new Window { Width = 240, Height = 100, Content = new Border { Width = width,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left, ClipToBounds = true, Child = row } };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, (_, _, _) =>
            {
                if (reachable)
                    AssertRatingStarsReachable(window, stars);
                else
                    Assert.Contains("must let the pointer reach star",
                        Assert.ThrowsAny<XunitException>(() => AssertRatingStarsReachable(window, stars)).Message, StringComparison.Ordinal);
                return Task.CompletedTask;
            }, token);
            return true;
        }, token);
    }

    /// <summary>Checks that the visible hit target for each star reaches the actual rating button.</summary>
    /// <remarks>2026-11-27: Check pointer accessibility against physical clipping for FR-LIBRARY-003#ac-track-rating.</remarks>
    private static void AssertRatingStarsReachable(Window window, IReadOnlyList<Button> stars)
    {
        window.UpdateLayout();
        Assert.Equal(5, stars.Count);
        for (var index = 0; index < stars.Count; index++)
        {
            var star = stars[index];
            var center = Assert.IsType<Point>(star.TranslatePoint(new Point(star.Bounds.Width / 2, star.Bounds.Height / 2), window));
            window.MouseMove(center);
            Assert.True(star.IsPointerOver, $"The rating cell must let the pointer reach star {index + 1}.");
        }
    }

    /// <summary>Proves the header-space check accepts a readable heading and detects clipping at the column minimum.</summary>
    /// <remarks>2026-11-27: Verify the typography-based minimum for FR-LIBRARY-001#ac-browse.</remarks>
    [Theory]
    [InlineData(310, true)]
    [InlineData(50, false)]
    [Trait("Category", "Integration")]
    public async Task HeaderSpaceProbeDetectsClippedLabel(int minimum, bool fits)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch<bool>(async () =>
        {
            var grid = new DataGrid { AutoGenerateColumns = false, ItemsSource = new[] { "Fixture row" } };
            grid.Columns.Add(new DataGridTextColumn { Header = "Contributing artist", Width = new(minimum), MinWidth = minimum });
            var window = new Window { Width = 500, Height = 160, Content = grid };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, (_, _, _) =>
            {
                window.UpdateLayout();
                var header = Assert.Single(grid.GetVisualDescendants().OfType<DataGridColumnHeader>(),
                    item => Equals(item.Content, "Contributing artist"));
                if (fits)
                    AssertHeadingFits(header);
                else
                    Assert.Contains("needs its full label width", Assert.ThrowsAny<XunitException>(() => AssertHeadingFits(header)).Message,
                        StringComparison.Ordinal);
                return Task.CompletedTask;
            }, token);
            return true;
        }, token);
    }

    /// <summary>Compares the actual themed content area with an independently measured full heading.</summary>
    /// <remarks>2026-11-27: Check that the minimum leaves both label space and themed whitespace for FR-LIBRARY-001#ac-browse.</remarks>
    private static void AssertHeadingFits(DataGridColumnHeader header)
    {
        var presenter = Assert.Single(header.GetVisualDescendants().OfType<ContentPresenter>(), item => item.Name == "PART_ContentPresenter");
        var label = new TextBlock
        {
            Text = Assert.IsType<string>(header.Content), FontSize = header.FontSize, FontFamily = header.FontFamily,
            FontWeight = header.FontWeight, FontStyle = header.FontStyle, FontStretch = header.FontStretch
        };
        label.Measure(Size.Infinity);
        Assert.True(presenter.Bounds.Width + 0.5 >= label.DesiredSize.Width,
            $"The {label.Text} heading needs its full label width ({presenter.Bounds.Width:F1} available, {label.DesiredSize.Width:F1} needed).");
    }

    /// <summary>Measures each category's column at its minimum and verifies that font size and padding raise every track column's floor.</summary>
    /// <remarks>2026-11-27: Bind minimum sizing for all Details categories to FR-LIBRARY-001#ac-browse.</remarks>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task DetailsColumnMinimumsFollowTheActualHeaderFontAndPadding()
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch<bool>(async () =>
        {
            var port = new ScriptedLibrary();
            var services = new PresentationServices(new RequestDispatcher.Builder().RegisterQuery<BrowseCatalog, CatalogPage>(port).Build(),
                new AvaloniaUiScheduler());
            var playback = new PlaybackPresentation(Guid.NewGuid());
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            var root = new LibraryView(library, draft);
            var window = new Window { Width = 1320, Height = 650, Content = root };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (_, _, _) =>
            {
                var grid = Assert.Single(root.GetVisualDescendants().OfType<DataGrid>(), item => AutomationProperties.GetAutomationId(item) == "Library.Details");
                async Task RefreshLayoutAsync()
                {
                    await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
                    window.UpdateLayout();
                }

                foreach (var category in new[] { CatalogCategory.Artists, CatalogCategory.Albums, CatalogCategory.Playlists, CatalogCategory.Tracks })
                {
                    await library.BrowseCommand.ExecuteAsync(new CatalogBrowseInput(category, new(), new(CatalogSortKey.Title)));
                    await RefreshLayoutAsync();
                    foreach (var column in grid.Columns)
                        column.Width = new DataGridLength(0);
                    await RefreshLayoutAsync();
                    var headers = grid.Columns.Select(column => Assert.Single(grid.GetVisualDescendants().OfType<DataGridColumnHeader>(),
                        item => Equals(item.Content, column.Header))).ToArray();
                    Assert.All(headers, AssertHeadingFits);
                    Assert.All(grid.Columns, column => Assert.InRange(column.ActualWidth, column.MinWidth - 0.5, column.MinWidth + 0.5));
                    if (category != CatalogCategory.Tracks)
                        continue;

                    var minima = grid.Columns.Select(column => column.MinWidth).ToArray();
                    foreach (var header in headers)
                        header.FontSize += 9;
                    await RefreshLayoutAsync();
                    for (var index = 0; index < headers.Length; index++)
                        Assert.True(grid.Columns[index].MinWidth > minima[index], $"A larger font must increase the {headers[index].Content} minimum.");

                    minima = grid.Columns.Select(column => column.MinWidth).ToArray();
                    foreach (var header in headers)
                        header.Padding = new Thickness(header.Padding.Left + 7, header.Padding.Top, header.Padding.Right + 4, header.Padding.Bottom);
                    await RefreshLayoutAsync();
                    for (var index = 0; index < headers.Length; index++)
                        Assert.True(grid.Columns[index].MinWidth >= minima[index] + 10, $"The {headers[index].Content} minimum must include the new padding.");
                    Assert.All(headers, AssertHeadingFits);
                    RemoteControlIntegrationTests.CaptureEvidence(window, "stb03-details-scaled-headings.png");
                }
            }, token);
            return true;
        }, token);
    }

    /// <summary>Proves the expected columns, selection, saved result, and negative controls with independent fixtures.</summary>
    /// <remarks>2026-11-26: Establish the mock gate for the TEST-LIBRARY-002 view binding.</remarks>
    [Theory]
    [InlineData("correct", null)]
    [InlineData("wrong columns", "Details columns")]
    [InlineData("lost selection", "every selected track in grid order")]
    [InlineData("ignored save", "the reviewed playlist name and revision")]
    [InlineData("production", null)]
    [Trait("Category", "Integration")]
    public async Task DetailsAndInlinePlaylistMatchContract(string fixture, string? rejection)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var ports = new ScriptedLibrary();
            var router = ContinuousTestCatalog.Register(new RequestDispatcher.Builder(), ports)
                .RegisterCommand<CreatePlaylistDraft, PlaylistDraft>(ports)
                .RegisterCommand<EditPlaylistDraft, PlaylistDraft>(ports)
                .RegisterCommand<SavePlaylist, PlaylistSavedReceipt>(ports).Build();
            var services = new PresentationServices(router, new AvaloniaUiScheduler());
            var playback = new PlaybackPresentation(Guid.NewGuid());
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            var view = fixture == "production" ? BindProductionView(library, draft) : BuildScriptedView(fixture, library, draft);
            var window = new Window { Width = 1080, Height = 650, Content = view.Root };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
            {
                Task Verify() => VerifyDetailsAndPlaylistAsync(view, library, draft, ports, client, headers, deadline, token);
                if (rejection is null)
                    await Verify();
                else
                {
                    var rejected = await Assert.ThrowsAnyAsync<XunitException>(Verify);
                    Assert.Contains(rejection, rejected.Message, StringComparison.Ordinal);
                }
            }, token);
            return true;
        }, token);
    }

    /// <summary>Observes the visible details, typed requests, and resulting in-place playlist from either view.</summary>
    /// <remarks>2026-11-26: Share the observable behavior checks when rebinding STB03 to production.</remarks>
    private static async Task VerifyDetailsAndPlaylistAsync(LibraryFixture view, LibraryViewModel library, PlaylistDraftViewModel draft,
        ScriptedLibrary ports, RemoteControl.RemoteControlClient client, Metadata headers, DateTime deadline, CancellationToken token)
    {
        async Task Click(string id)
        {
            var tree = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
            var control = Assert.Single(tree.Nodes, node => node.AutomationId == id && node.IsVisible && node.IsEnabled);
            var result = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = control.Id }, headers, deadline, token);
            Assert.True(result.Succeeded, result.Message);
        }
        await Click("Library.Tracks");
        await Assert.IsAssignableFrom<Task>(view.Root is LibraryView ? library.NavigateLibraryTracksCommand.ExecutionTask :
            library.BrowseCommand.ExecutionTask).WaitAsync(token);
        Assert.True(view.ReadColumns().SequenceEqual(Columns), "Default Details columns must be in the approved order.");
        Assert.Equal(new BrowseCatalog(CatalogCategory.Tracks, new(), new(CatalogSortKey.TrackNumber)), Assert.Single(ports.Reads));
        Assert.Equal(["Harbor Lights", "Night Crossing"], view.ReadTracks());
        await Click("SCR10.C01");
        await draft.NewCommand.ExecutionTask!.WaitAsync(token);
        Assert.IsType<PlaylistDraftSource.Empty>(ports.Created?.Source);
        view.SelectTracks(ports.Tracks.Select(row => row.Id).ToImmutableArray());
        await Click("Library.Playlist.AddSelected");
        await draft.AddSelectedCommand.ExecutionTask!.WaitAsync(token);
        Assert.True(ports.Edit is { ExpectedRevision: 1, Operation: PlaylistDraftEdit.Append added } &&
            added.OrderedTrackIds.SequenceEqual(ports.Tracks.Select(row => row.Id)),
            "Add selected must send every selected track in grid order.");
        Assert.Equal(["Harbor Lights", "Night Crossing"], view.ReadDraft());
        view.SetName("Harbor Set");
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        await Click("SCR11.C01");
        if (draft.SaveCommand.ExecutionTask is { } save)
            await save.WaitAsync(token);
        Assert.True(ports.Saved is { Name: "Harbor Set", ExpectedDraftRevision: 2, ExpectedPlaylistRevision: null },
            "Save must send the reviewed playlist name and revision.");
        Assert.Equal(ports.Playlist, draft.Saved?.PlaylistId);
        Assert.Equal("Harbor Set", draft.Draft?.Name);
        Assert.Equal(["Harbor Lights", "Night Crossing"], view.ReadDraft());
    }

    /// <summary>Observes the production controls for the same STB03 assertions as the mock gate.</summary>
    /// <remarks>2026-11-26: Use the actual Avalonia grid and playlist fields for FR-LIBRARY-001#ac-browse.</remarks>
    private static LibraryFixture BindProductionView(LibraryViewModel library, PlaylistDraftViewModel draft)
    {
        var view = new LibraryView(library, draft);
        T Find<T>(string id) where T : Control => Assert.Single(view.GetVisualDescendants().OfType<T>(),
            control => AutomationProperties.GetAutomationId(control) == id);
        DataGrid Details() => Find<DataGrid>("Library.Details");
        return new(view,
            () => Details().Columns.Select(column => Assert.IsType<string>(column.Header).TrimEnd(' ', '↑', '↓')),
            () => Details().ItemsSource!.Cast<LibraryView.LibraryDetail>().Select(row => row.Title),
            () => Find<DataGrid>("Library.Playlist.Order").ItemsSource!.Cast<LibraryView.PlaylistLine>().Select(row => row.Title),
            selected =>
            {
                var grid = Details();
                foreach (var id in selected.Reverse())
                    grid.SelectedItems.Add(grid.ItemsSource!.Cast<LibraryView.LibraryDetail>().Single(row => row.Catalog.Id == id));
            },
            name => Find<TextBox>("Library.Playlist.Name").Text = name);
    }

    /// <summary>Builds a small driver fixture independent of any production layout.</summary>
    /// <remarks>2026-11-26: Deliberately alter columns, selection or save binding for TEST-LIBRARY-002 negative controls.</remarks>
    private static LibraryFixture BuildScriptedView(string fixture, LibraryViewModel library, PlaylistDraftViewModel draft)
    {
        Button Action(string automationId, IRelayCommand command, object? parameter = null)
        {
            var button = new Button { Content = automationId, Command = command, CommandParameter = parameter };
            AutomationProperties.SetAutomationId(button, automationId);
            return button;
        }
        var tracks = Action("Library.Tracks", library.BrowseCommand, new CatalogBrowseInput(CatalogCategory.Tracks, new(), new(CatalogSortKey.TrackNumber)));
        var create = Action("SCR10.C01", draft.NewCommand);
        var add = Action("Library.Playlist.AddSelected", draft.AddSelectedCommand, ImmutableArray<Guid>.Empty);
        var save = Action("SCR11.C01", fixture == "ignored save" ? new RelayCommand(() => { }) : draft.SaveCommand);
        return new(new StackPanel { Children = { tracks, create, add, save } },
            () => fixture == "wrong columns" ? ["Title"] : Columns,
            () => library.Page?.Rows.Select(row => row.Title) ?? [],
            () => draft.Draft?.Entries.Select(entry => library.Page!.Rows.Single(row => row.Id == entry.TrackId).Title) ?? [],
            selected => add.CommandParameter = fixture == "lost selection" ? selected[..1] : selected,
            name => draft.Name = name);
    }

    /// <summary>Supplies the visible state probes without requiring keyboard or mouse input.</summary>
    private sealed record LibraryFixture(Control Root, Func<IEnumerable<string>> ReadColumns, Func<IEnumerable<string>> ReadTracks,
        Func<IEnumerable<string>> ReadDraft, Action<ImmutableArray<Guid>> SelectTracks, Action<string> SetName);

    /// <summary>Provides known catalog rows and independent typed playlist outcomes.</summary>
    /// <remarks>2026-11-26: Pin the playlist draft, order and saved version independently of the view for FR-LIBRARY-001#ac-browse.</remarks>
    private sealed class ScriptedLibrary(bool continuousCatalog = false) : IQueryHandler<BrowseCatalog, CatalogPage>,
        ICommandHandler<CreatePlaylistDraft, PlaylistDraft>, ICommandHandler<EditPlaylistDraft, PlaylistDraft>,
        ICommandHandler<SavePlaylist, PlaylistSavedReceipt>
    {
        private static readonly Guid First = Guid.Parse("8b010000-0000-0000-0000-000000000001");
        private static readonly Guid Second = Guid.Parse("8b010000-0000-0000-0000-000000000002");
        private static readonly Guid Draft = Guid.Parse("8b020000-0000-0000-0000-000000000001");
        public Guid Playlist { get; } = Guid.Parse("8b030000-0000-0000-0000-000000000001");
        public ImmutableArray<CatalogRow> Tracks { get; } =
        [
            new(First, "Harbor Lights", [First], "Lena Vale", "Northern Lines", "Jazz", 1, 2, TimeSpan.FromSeconds(266), TrackAvailability.Downloaded) { TrackRevision = 1 },
            new(Second, "Night Crossing", [Second], "Lena Vale", "Northern Lines", "Jazz", 2, 3, TimeSpan.FromSeconds(238), TrackAvailability.Downloaded) { TrackRevision = 1 }
        ];
        public List<BrowseCatalog> Reads { get; } = [];
        public CreatePlaylistDraft? Created { get; private set; }
        public EditPlaylistDraft? Edit { get; private set; }
        public SavePlaylist? Saved { get; private set; }

        public Task<Outcome<CatalogPage>> HandleAsync(BrowseCatalog query, RequestContext context, CancellationToken token)
        {
            Reads.Add(query);
            var rows = continuousCatalog ? Tracks.AddRange(Enumerable.Range(3, 135).Select(number =>
            {
                var id = new Guid(number, 0, 0, new byte[8]);
                return new CatalogRow(id, $"Track {number:D3}", [id], "Lena Vale", TrackNumber: number,
                    Availability: TrackAvailability.Downloaded) { TrackRevision = 1 };
            })) : Tracks;
            return Success(new CatalogPage(query.Category, query.Filter, query.Sort, 1, rows));
        }

        public Task<Outcome<PlaylistDraft>> HandleAsync(CreatePlaylistDraft command, CommandContext context, CancellationToken token)
        {
            Created = command;
            return Success(new PlaylistDraft(Draft, 1, "", [], null));
        }

        public Task<Outcome<PlaylistDraft>> HandleAsync(EditPlaylistDraft command, CommandContext context, CancellationToken token)
        {
            Edit = command;
            var added = Assert.IsType<PlaylistDraftEdit.Append>(command.Operation);
            return Success(new PlaylistDraft(Draft, 2, "", [.. added.OrderedTrackIds.Select(id => new PlaylistEntry(Guid.NewGuid(), id))], null));
        }

        public Task<Outcome<PlaylistSavedReceipt>> HandleAsync(SavePlaylist command, CommandContext context, CancellationToken token)
        {
            Saved = command;
            return Success(new PlaylistSavedReceipt(command.DraftId, Playlist, 3, DraftRevision: 3));
        }

        private static Task<Outcome<T>> Success<T>(T value) => Task.FromResult<Outcome<T>>(new Outcome<T>.Success(value));
    }
}
