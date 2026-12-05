using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Interactivity;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Tests;
using BeetsMan.Desktop.Views;
using Grpc.Core;
using Xunit;
using static BeetsMan.Desktop.Tests.MusicGridBehaviorMockTests;
using static BeetsMan.Desktop.Tests.TrackRatingAssertions;
using ObservedFavorite = BeetsMan.Desktop.Tests.MusicGridBehaviorMockTests.FavoriteState;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Runs the pinned rating recovery case against two real catalog occurrences and a competing writer.</summary>
/// <remarks>2026-12-04: Observe actual pointer, keyboard, clear and reload commands for FR-MUSICGRID-001#ac-rating.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
[Trait("Category", "Integration")]
public sealed partial class MusicGridRatingBindingTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MusicGridRatingRecoveryKeepsTheOtherOccurrenceAndFiles(bool fullQueue)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            using var fixture = new TrackRatingIntegrationTests.RatingCatalog(initialRating: null);
            var second = Guid.NewGuid();
            var playlist = fixture.SeedRepeatedPlaylist(second, 3, 6);
            var window = new Window { Width = 1360, Height = 710 };
            using var driver = new RatingBinding(window, fixture, playlist, second, fullQueue, token);
            await driver.OpenAsync();
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
            {
                driver.Click = async id =>
                {
                    var snapshot = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, DateTime.UtcNow.AddSeconds(8), token);
                    var node = Assert.Single(snapshot.Nodes, item => item.IsVisible && item.IsEnabled && item.AutomationId == id);
                    var result = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, DateTime.UtcNow.AddSeconds(8), token);
                    Assert.True(result.Succeeded, result.Message);
                };
                await driver.ShowQueueAsync();
                await Task.Run(() => VerifyRatingRecovery(driver), token);
            }, token);
            return true;
        }, token);
    }

    private sealed class RatingBinding(Window window, TrackRatingIntegrationTests.RatingCatalog fixture, Guid playlist, Guid other,
        bool fullQueue, CancellationToken token, ITrackRatingWriter? connectedWriter = null) : IRatingObservation, IDisposable
    {
        private readonly List<RatingWrite> writes = [];
        private readonly List<ObservedFavorite> favoriteWrites = [];
        private readonly List<int> audioWrites = [];
        private readonly List<Guid> ratingReads = [];
        private readonly DateTime audioWriteTime = File.GetLastWriteTimeUtc(fixture.TrackPath);
        private LiteDbDesktopPlaylistStore store = null!;
        private RequestDispatcher routes = null!;
        private LibraryViewModel library = null!;
        private PlaylistDraftViewModel draft = null!;
        private QueueViewModel queue = null!;
        private string input = "";
        private bool initialized;

        internal Func<string, Task> Click { get; set; } = null!;
        internal List<RatingRetryContractTests.RatingAttempt> Attempts { get; } = [];
        public IReadOnlyList<RatingWrite> Writes => writes;
        public IReadOnlyList<ObservedFavorite> FavoriteWrites => favoriteWrites;
        public IReadOnlyList<int> AudioWriteLengths => audioWrites;

        internal async Task OpenAsync()
        {
            store = fixture.Open();
            routes = fixture.Compose(store, connectedWriter);
            if (!initialized)
            {
                Success(await ((ILibraryListenerRecords)store).StageFavoriteAsync(RecordScope, Guid.NewGuid(), new(other, true, 0), token));
                initialized = true;
            }
            var services = new PresentationServices(new RequestObserver(routes, Observe, ObserveWrite), new AvaloniaUiScheduler(),
                fixture.Scope.OriginInstanceId);
            var playback = new PlaybackPresentation(Guid.NewGuid());
            playback.Apply(new PlaybackState(playback.SessionId, 1, new QueueSnapshot(1,
                [new(Occurrences[0], Track), new(Occurrences[1], other), new(Occurrences[2], Track)], false),
                PlaybackCapabilities.Transport, TransportStatus.Paused));
            library = new(services, Guid.NewGuid(), playback);
            draft = new(services, Guid.NewGuid(), playback);
            queue = new(services, playback);
            window.Content = new LibraryView(library, draft, queue: fullQueue ? queue : null);
            await library.OpenMusicGridCommand.ExecuteAsync(new(BeetsMan.Desktop.Application.Library.CatalogCategory.Tracks,
                new(PlaylistId: playlist), new(CatalogSortKey.PlaylistOrder)));
            await Settle();
        }

        internal async Task ShowQueueAsync()
        {
            if (fullQueue)
            {
                await Click("Library.OpenQueue");
                await Settle();
            }
        }

        internal async Task CompleteRetryAsync()
        {
            await Assert.IsAssignableFrom<Task>(library.RetryRatingCommand.ExecutionTask).WaitAsync(token);
            await Settle();
        }

        public RatingState Read() => OnUi(async () =>
        {
            await Settle();
            var stale = library.Failure?.Code == "stale-track-rating";
            var reload = window.GetVisualDescendants().OfType<Button>().Where(button => button.IsEffectivelyVisible &&
                AutomationProperties.GetAutomationId(button) == $"{RatingSurface}.Rating.Reload");
            if (stale)
            {
                var action = Assert.Single(reload);
                Assert.True(action.IsEffectivelyEnabled);
                Assert.Equal(Track, Assert.IsType<Guid>(action.CommandParameter));
                Assert.Contains(window.GetVisualDescendants().OfType<TextBlock>(), text => text.IsEffectivelyVisible &&
                    text.Text == "The track changed. Reload track to try again.");
            }
            else
                Assert.Empty(reload);
            var visible = Enumerable.Range(0, 3).Select(index =>
            {
                var stars = FindStars(index);
                var rating = stars.Count(star => Equals(star.Content, "★"));
                var parameter = Assert.IsType<SetTrackRating>(stars[0].CommandParameter);
                Assert.Equal(Occurrences[index], parameter.SourceOccurrenceId);
                return new VisibleRating(index + 11, TrackNumber(parameter.TrackId), rating == 0 ? null : rating, parameter.ExpectedTrackRevision);
            }).ToArray();
            return new RatingState(visible, library.Failure?.Code);
        });

        public OtherTrackRating ReadUnrelatedTrack() => OnUi(async () =>
        {
            var accepted = Success(await routes.QueryAsync(new GetTrackRating(other), fixture.Origin, token));
            return new OtherTrackRating(TrackNumber(accepted.TrackId), accepted.Rating, accepted.TrackRevision);
        });

        public ObservedFavorite[] ReadFavorites() => OnUi(async () =>
        {
            var records = (ILibraryListenerRecords)store;
            var first = Success(await records.ReadFavoriteAsync(RecordScope, Track, token));
            var second = Success(await records.ReadFavoriteAsync(RecordScope, other, token));
            return new[] { new ObservedFavorite(TrackNumber(first.TrackId), first.IsFavorite),
                new ObservedFavorite(TrackNumber(second.TrackId), second.IsFavorite) };
        });

        public byte[] ReadAudioBytes()
        {
            var bytes = File.ReadAllBytes(fixture.TrackPath);
            if (File.GetLastWriteTimeUtc(fixture.TrackPath) != audioWriteTime)
                audioWrites.Add(bytes.Length);
            return bytes;
        }

        public void StageCompetingRating(int rating) => OnUi(async () =>
        {
            var last = Success(await routes.QueryAsync(new GetTrackRating(Track), fixture.Origin, token));
            Success(await routes.SendAsync(new SetTrackRating(Track, last.TrackRevision, rating), fixture.Command(), token));
        });

        public void Write(string gesture, int occurrence, int? value, long revision) => OnUi(async () =>
        {
            input = gesture;
            var stars = FindStars(occurrence - 11);
            var button = stars[value.GetValueOrDefault(1) - 1];
            Assert.Equal(revision, Assert.IsType<SetTrackRating>(button.CommandParameter).ExpectedTrackRevision);
            if (gesture == "Pointer")
                await Click(AutomationProperties.GetAutomationId(button)!);
            else if (gesture == "Keyboard")
            {
                Assert.True(button.Focus());
                window.KeyPress(Key.D2, RawInputModifiers.None, PhysicalKey.Digit2, "2");
                window.KeyRelease(Key.D2, RawInputModifiers.None, PhysicalKey.Digit2, "2");
            }
            else
            {
                var clear = Assert.IsType<MenuItem>(Assert.Single(Assert.IsType<ContextMenu>(button.ContextMenu).Items));
                clear.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            }
            await Assert.IsAssignableFrom<Task>(library.SetRatingCommand.ExecutionTask).WaitAsync(token);
            await Settle();
        });

        public void Reload() => OnUi(async () =>
        {
            var before = ratingReads.Count;
            await Click($"{RatingSurface}.Rating.Reload");
            await Assert.IsAssignableFrom<Task>(library.ReloadRatingCommand.ExecutionTask).WaitAsync(token);
            Assert.Equal(new[] { Track }, ratingReads.Skip(before));
            await Settle();
        });

        public void Reopen() => OnUi(async () =>
        {
            Dispose();
            await OpenAsync();
            await ShowQueueAsync();
        });

        public void Dispose()
        {
            window.Content = null;
            queue?.Dispose();
            draft?.Dispose();
            library?.Dispose();
            store?.Dispose();
        }

        private LibraryRecordScope RecordScope => new(fixture.Scope.LibraryId, fixture.Scope.OriginInstanceId);
        private int TrackNumber(Guid track) => track == Track ? 8 : track == other ? 9 : -1;

        private void Observe(object command)
        {
            if (command is SetTrackRating set)
                writes.Add(new(input, 11 + Array.IndexOf(Occurrences, set.SourceOccurrenceId.GetValueOrDefault()), TrackNumber(set.TrackId),
                    set.Rating, set.ExpectedTrackRevision));
            if (command is SetFavorite favorite)
                favoriteWrites.Add(new(TrackNumber(favorite.TrackId), favorite.IsFavorite));
            if (command is GetTrackRating rating)
                ratingReads.Add(rating.TrackId);
        }

        private void ObserveWrite(object command, CommandContext context)
        {
            Observe(command);
            if (command is SetTrackRating rating)
                Attempts.Add(new(rating.TrackId, rating.SourceOccurrenceId ?? Guid.Empty, rating.ExpectedTrackRevision, rating.Rating, context.OperationId));
        }

        private string RatingSurface => fullQueue ? "Queue" : "Library";

        private Button[] FindStars(int index)
        {
            var prefix = $"{RatingSurface}.Rating.{Occurrences[index]:N}.";
            var buttons = window.GetVisualDescendants().OfType<Button>().Where(button => button.IsEffectivelyVisible &&
                AutomationProperties.GetAutomationId(button)?.StartsWith(prefix, StringComparison.Ordinal) == true)
                .OrderBy(AutomationProperties.GetAutomationId, StringComparer.Ordinal).ToArray();
            Assert.Equal(5, buttons.Length);
            return buttons;
        }

        private async Task Settle()
        {
            await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
            window.UpdateLayout();
        }

        private void OnUi(Func<Task> action) => Dispatcher.UIThread.InvokeAsync(action).WaitAsync(TimeSpan.FromSeconds(15), token).GetAwaiter().GetResult();
        private T OnUi<T>(Func<Task<T>> action) => Dispatcher.UIThread.InvokeAsync(action).WaitAsync(TimeSpan.FromSeconds(15), token).GetAwaiter().GetResult();
    }

    private sealed class RequestObserver(IRequestDispatcher inner, Action<object> observe, Action<object, CommandContext> observeWrite) : IRequestDispatcher
    {
        public Task<Outcome<TResult>> QueryAsync<TResult>(IQuery<TResult> query, RequestContext context, CancellationToken cancellationToken)
        {
            observe(query);
            return inner.QueryAsync(query, context, cancellationToken);
        }

        public Task<Outcome<TResult>> SendAsync<TResult>(ICommand<TResult> command, CommandContext context, CancellationToken cancellationToken)
        {
            observeWrite(command, context);
            return inner.SendAsync(command, context, cancellationToken);
        }
    }

    private static T Success<T>(Outcome<T> result) => Assert.IsType<Outcome<T>.Success>(result).Value;
}
