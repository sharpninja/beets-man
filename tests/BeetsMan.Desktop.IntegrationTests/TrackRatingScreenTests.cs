using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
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
using Xunit;
using static BeetsMan.Desktop.Tests.TrackRatingAssertions;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Uses the real rating cell, Toolkit commands and local catalog through Avalonia.</summary>
/// <remarks>2026-11-27: Exercise the approved STB03 set, keyboard activation, clear and stale recovery for TEST-LIBRARY-005.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class TrackRatingScreenTests
{
    /// <summary>Rates a track, handles a concurrent change, clears the rating and reviews a local stage.</summary>
    /// <remarks>2026-12-13: FR-LIBRARY-003#ac-rating-batch verifies retained selection when the asynchronous catalog refresh settles.</remarks>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task StarsSetClearAndReloadTheExactVisibleTrack()
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            using var fixture = new TrackRatingIntegrationTests.RatingCatalog();
            var playlist = fixture.SeedRepeatedPlaylist();
            using var store = fixture.Open();
            var routes = fixture.Compose(store);
            var services = new PresentationServices(routes, new AvaloniaUiScheduler(), fixture.Scope.OriginInstanceId);
            var playback = new PlaybackPresentation(Guid.NewGuid());
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            using var batch = new LibraryBatchViewModel(services, Guid.NewGuid(), fixture.Scope.LibraryId);
            services.BatchModeChanged += library.ReceiveRatingBatchMode;
            services.BatchStageAccepted += batch.ReceiveStage;
            batch.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(LibraryBatchViewModel.LastCommit) && batch.LastCommit is { } receipt)
                    library.ReceiveRatingBatchCommit(receipt, batch.Review);
            };
            var view = new LibraryView(library, draft, batch: batch);
            var window = new Window { Content = view, Width = 1120, Height = 690 };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (remote, headers, _) =>
            {
                async Task ClickAsync(string id)
                {
                    window.UpdateLayout();
                    var deadline = DateTime.UtcNow.AddSeconds(12);
                    var tree = await remote.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                    var control = Assert.Single(tree.Nodes, node => node.AutomationId == id && node.IsVisible && node.IsEnabled);
                    var result = await remote.InvokeClickAsync(new InvokeClickRequest { NodeId = control.Id }, headers, deadline, token);
                    Assert.True(result.Succeeded, result.Message);
                }
                async Task FinishAsync(Task? task)
                {
                    await Assert.IsAssignableFrom<Task>(task).WaitAsync(token);
                    await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
                    window.UpdateLayout();
                }
                T Control<T>(string id) where T : Control => Assert.Single(view.GetVisualDescendants().OfType<T>(),
                    control => AutomationProperties.GetAutomationId(control) == id);
                Button Star(int value) => Control<Button>($"Library.Rating.{Track:N}.{value}");
                async Task<int?> ReadRatingAsync() => Assert.IsType<Outcome<TrackRatingState>.Success>(
                    await routes.QueryAsync(new GetTrackRating(Track), fixture.Origin, token)).Value.Rating;
                await ClickAsync("Library.Tracks");
                await FinishAsync(library.NavigateLibraryTracksCommand.ExecutionTask);
                await batch.LoadCommand.ExecuteAsync(null);
                var grid = Control<DataGrid>("Library.Details");
                grid.SelectedItem = Assert.Single(grid.ItemsSource!.Cast<LibraryView.LibraryDetail>(), row => row.Catalog.Id == Track);
                Assert.True(Star(4).Focusable);
                Assert.Equal("☆", Star(4).Content);
                await ClickAsync($"Library.Rating.{Track:N}.4");
                await FinishAsync(library.SetRatingCommand.ExecutionTask);
                Assert.Equal(4, await ReadRatingAsync());
                Assert.Equal("★", Star(4).Content);
                Assert.Equal("☆", Star(5).Content);
                RemoteControlIntegrationTests.CaptureEvidence(window, "stb03-runtime-rating-set.png");

                Assert.True(Star(5).Focus());
                window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
                window.KeyRelease(Key.Space, RawInputModifiers.None, PhysicalKey.Space, " ");
                await FinishAsync(library.SetRatingCommand.ExecutionTask);
                Assert.Equal(5, await ReadRatingAsync());
                Assert.Equal([Track], library.SelectedIds);
                Assert.Null(playback.State);

                Assert.IsType<Outcome<TrackRatingState>.Success>(await routes.SendAsync(new SetTrackRating(Track, 14, 3), fixture.Command(), token));
                await ClickAsync($"Library.Rating.{Track:N}.2");
                await FinishAsync(library.SetRatingCommand.ExecutionTask);
                Assert.Equal("★", Star(5).Content);
                Assert.Equal(Track, library.StaleRatingTrack);
                RemoteControlIntegrationTests.CaptureEvidence(window, "stb03-runtime-rating-stale.png");
                await ClickAsync("Library.Rating.Reload");
                await FinishAsync(library.ReloadRatingCommand.ExecutionTask);
                Assert.Null(library.Failure);
                Assert.Equal("★", Star(3).Content);
                Assert.Equal("☆", Star(4).Content);

                var star = Star(3);
                Assert.True(star.Focus());
                window.KeyPress(Key.F10, RawInputModifiers.Shift, PhysicalKey.F10, null);
                window.KeyRelease(Key.F10, RawInputModifiers.Shift, PhysicalKey.F10, null);
                var menu = Assert.IsType<ContextMenu>(star.ContextMenu);
                Assert.True(menu.IsOpen);
                var clear = Assert.IsType<MenuItem>(Assert.Single(menu.Items));
                Assert.Equal("Clear rating", clear.Header);
                await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
                var starPosition = star.PointToScreen(default);
                var clearPosition = clear.PointToScreen(default);
                Assert.InRange(clearPosition.X, starPosition.X - 50, starPosition.X + 30);
                Assert.InRange(clearPosition.Y, starPosition.Y, starPosition.Y + 45);
                RemoteControlIntegrationTests.CaptureEvidence(window, "stb03-runtime-rating-clear-menu.png");
                clear.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
                await FinishAsync(library.SetRatingCommand.ExecutionTask);
                Assert.Null(await ReadRatingAsync());
                Assert.Equal("☆", Star(1).Content);
                Assert.Equal([Track], library.SelectedIds);

                await library.OpenMusicGridCommand.ExecuteAsync(new(CatalogCategory.Tracks, new(PlaylistId: playlist), new(CatalogSortKey.PlaylistOrder)));
                window.UpdateLayout();
                Assert.Equal(Occurrences, library.Page!.Rows.Select(row => row.PlaylistEntryId!.Value));
                await ClickAsync($"Library.Rating.{Occurrences[0]:N}.4");
                await FinishAsync(library.SetRatingCommand.ExecutionTask);
                Assert.Equal("★", Control<Button>($"Library.Rating.{Occurrences[2]:N}.4").Content);
                Assert.Equal("☆", Control<Button>($"Library.Rating.{Occurrences[1]:N}.1").Content);
                Assert.Equal(Occurrences, library.Page.Rows.Select(row => row.PlaylistEntryId!.Value));
                RemoteControlIntegrationTests.CaptureEvidence(window, "stb03-runtime-rating-repeated.png");
                await ClickAsync("Library.Tracks");
                await FinishAsync(library.NavigateLibraryTracksCommand.ExecutionTask);
                grid.SelectedItem = Assert.Single(grid.ItemsSource!.Cast<LibraryView.LibraryDetail>(), row => row.Catalog.Id == Track);

                await ClickAsync("Library.Batch.Toggle");
                await FinishAsync(batch.SetModeCommand.ExecutionTask);
                await ClickAsync($"Library.Rating.{Track:N}.1");
                await FinishAsync(library.SetRatingCommand.ExecutionTask);
                Assert.Equal(1, batch.Mode?.ChangeCount);
                await ClickAsync("Library.Batch.Review");
                await FinishAsync(batch.OpenReviewCommand.ExecutionTask);
                Assert.Contains("Rating: 4 stars → 1 star", Control<TextBlock>("Library.Batch.Change.1").Text, StringComparison.Ordinal);
                RemoteControlIntegrationTests.CaptureEvidence(window, "stb03-runtime-rating-batch-review.png");
                var previousResult = Assert.IsType<MusicGridResult>(library.MusicResult).ResultId;
                var restoredResult = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
                void ObserveRestoredResult(object? sender, PropertyChangedEventArgs args)
                {
                    if (args.PropertyName == nameof(LibraryViewModel.Page) && library.HasActionableMusicResult &&
                        library.MusicResult is { Category: CatalogCategory.Tracks, ResultId: var result } && result != previousResult)
                        restoredResult.TrySetResult(result);
                }
                library.PropertyChanged += ObserveRestoredResult;
                try
                {
                    await ClickAsync("Library.Batch.Revert");
                    await FinishAsync(batch.RevertCommand.ExecutionTask);
                    Assert.Equal(4, await ReadRatingAsync());
                    Assert.Equal(await restoredResult.Task.WaitAsync(TimeSpan.FromSeconds(12), token), library.MusicResult?.ResultId);
                }
                finally
                {
                    library.PropertyChanged -= ObserveRestoredResult;
                }
                window.UpdateLayout();
                Assert.Equal("★", Star(4).Content);
                Assert.Equal([Track], library.SelectedIds);
                await ClickAsync($"Library.Rating.{Track:N}.5");
                await FinishAsync(library.SetRatingCommand.ExecutionTask);
                await ClickAsync("Library.Batch.Review");
                await FinishAsync(batch.OpenReviewCommand.ExecutionTask);
                await ClickAsync("Library.Batch.Commit");
                await FinishAsync(batch.CommitCommand.ExecutionTask);
                Assert.Equal(5, await ReadRatingAsync());
                // The catalog can replace its rows while the independent rating read is in flight.
                window.UpdateLayout();
                Assert.Equal("★", Star(5).Content);
                Assert.Equal(0, batch.Mode?.ChangeCount);
                RemoteControlIntegrationTests.CaptureEvidence(window, "stb03-runtime-rating-committed.png");
                Assert.Null(playback.State);
            }, token);
            return true;
        }, token);
    }
}
