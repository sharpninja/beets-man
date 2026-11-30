using System.Collections.Immutable;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.HostLibrary;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Presentation;
using Xunit;

namespace BeetsMan.Desktop.Tests;

/// <summary>Checks the normal tag, playlist, batch, and queue commands against their catalog scopes.</summary>
/// <remarks>2026-11-30: Bind TEST-PEERSYNC-001 to the scoped Toolkit command results for FR-PEERSYNC-001#ac-committed-records.</remarks>
public sealed class DirectCatalogEditingViewModelTests
{
    [Fact]
    public async Task OrdinaryEditorCommandsKeepTheirCatalogOwner()
    {
        var app = new EditingDispatcher();
        var shared = app.Shared;
        var services = new PresentationServices(app, new InlineScheduler());
        var playback = new PlaybackPresentation(app.Session);
        using var tags = new TagEditViewModel(services, Guid.NewGuid(), app.Private);
        using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback, app.Private);
        using var batch = new LibraryBatchViewModel(services, Guid.NewGuid(), app.Private);
        using var queue = new QueueViewModel(services, playback);

        tags.SelectCatalog(shared);
        await tags.OpenCommand.ExecuteAsync(app.Track);
        tags.Changes = tags.Changes.Add("title", "Updated title");
        await tags.SaveCommand.ExecuteAsync(null);
        Assert.Equal(shared.LocalCatalogId, tags.AcceptedJob?.LibraryId);

        await draft.NewCommand.ExecuteAsync(null);
        draft.Name = "Unsaved private draft name";
        draft.SelectCatalog(shared);
        Assert.Null(draft.Draft);
        await draft.NewCommand.ExecuteAsync(null);
        await draft.AddSelectedCommand.ExecuteAsync(ImmutableArray.Create(app.Track));
        draft.Name = "Shared playlist";
        await draft.SaveCommand.ExecuteAsync(null);
        Assert.Equal(app.Playlist, draft.Saved?.PlaylistId);
        draft.SelectCatalog(null);
        Assert.Equal("Unsaved private draft name", draft.Name);
        draft.SelectCatalog(shared);
        Assert.Equal(app.Playlist, draft.Saved?.PlaylistId);

        batch.SelectCatalog(shared);
        await batch.LoadCommand.ExecuteAsync(null);
        var scope = batch.Mode?.LibraryId;
        await batch.OpenReviewCommand.ExecuteAsync(null);
        var reviewed = Assert.IsType<LibraryBatchReview>(batch.Review);
        await batch.CommitCommand.ExecuteAsync(true);
        Assert.Equal(reviewed.Version, batch.LastCommit?.Version);

        queue.SelectLibraryCatalog(shared);
        await queue.LoadPlaylistCommand.ExecuteAsync(new PlaylistVersion(app.Playlist, 4));
        Assert.Equal(shared, queue.Queue?.DirectCatalog);
        queue.SelectLibraryCatalog(new(Guid.NewGuid(), Guid.NewGuid()));
        await queue.ReorderCommand.ExecuteAsync(ImmutableArray.Create(app.Entry));
        Assert.Equal(shared, queue.Queue?.DirectCatalog);
        draft.SelectCatalog(null);
        await draft.CreateFromQueueCommand.ExecuteAsync(null);
        Assert.False(draft.AddSelectedCommand.CanExecute(ImmutableArray.Create(app.Track)));
        Assert.Equal(shared, app.Seen[typeof(CreatePlaylistDraft)]);

        DirectCatalogEditingAssertions.Verify(shared, new(app.Seen[typeof(GetTrackTags)], app.Seen[typeof(EditTrackTags)],
            app.SharedDraftCreated, app.Seen[typeof(EditPlaylistDraft)], app.Seen[typeof(SavePlaylist)], app.Seen[typeof(GetLibraryBatchMode)],
            scope, app.Seen[typeof(CommitLibraryBatch)], app.Seen[typeof(LoadPlaylistQueue)], app.Seen[typeof(EditQueue)]));
    }

    private sealed class InlineScheduler : IUiScheduler
    {
        public Task PostAsync(Action action, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            action();
            return Task.CompletedTask;
        }
    }

    private sealed class EditingDispatcher : IRequestDispatcher
    {
        private readonly Guid draftId = Guid.NewGuid();
        private readonly Guid batchId = Guid.NewGuid();
        private readonly Guid reviewId = Guid.NewGuid();
        private bool committed;

        internal DirectPeerCatalogTarget Shared { get; } = new(Guid.NewGuid(), Guid.NewGuid());
        internal Guid Private { get; } = Guid.NewGuid();
        internal Guid Track { get; } = Guid.NewGuid();
        internal Guid Session { get; } = Guid.NewGuid();
        internal Guid Playlist { get; } = Guid.NewGuid();
        internal Guid Entry { get; } = Guid.NewGuid();
        internal Dictionary<Type, DirectPeerCatalogTarget?> Seen { get; } = [];
        internal DirectPeerCatalogTarget? SharedDraftCreated { get; private set; }

        public Task<Outcome<TResult>> QueryAsync<TResult>(IQuery<TResult> request, RequestContext context, CancellationToken token)
        {
            Seen[request.GetType()] = context.DirectCatalog;
            object result = request switch
            {
                GetTrackTags => new TrackTagSnapshot(Track, 3, ImmutableDictionary<string, string>.Empty.Add("title", "Shared title")),
                GetLibraryBatchMode => new LibraryBatchMode(context.DirectCatalog?.AgreementId ?? Private, batchId, committed ? 4 : 3, committed ? 0 : 1, false),
                GetLibraryBatchReview => new LibraryBatchReview(new(batchId, 3), reviewId,
                    [new(Guid.NewGuid(), 1, new LibraryBatchChange.TrackRating(Track, 1, null, 4))]),
                _ => throw new InvalidOperationException($"Unexpected query {request.GetType().Name}.")
            };
            return Task.FromResult<Outcome<TResult>>(new Outcome<TResult>.Success((TResult)result));
        }

        public Task<Outcome<TResult>> SendAsync<TResult>(ICommand<TResult> request, CommandContext context, CancellationToken token)
        {
            var target = context.Request.DirectCatalog;
            Seen[request.GetType()] = target;
            object result = request switch
            {
                EditTrackTags => new LibraryJobReceipt(Guid.NewGuid(), target?.LocalCatalogId ?? Private, 1),
                CreatePlaylistDraft create => CreateDraft(create, target),
                EditPlaylistDraft => new PlaylistDraft(draftId, 2, string.Empty, [new(Entry, Track)], null),
                SavePlaylist => new PlaylistSavedReceipt(draftId, Playlist, 4, 3),
                CommitLibraryBatch => Commit(context),
                LoadPlaylistQueue => QueueState(1, target),
                EditQueue => QueueState(2, target),
                _ => throw new InvalidOperationException($"Unexpected command {request.GetType().Name}.")
            };
            return Task.FromResult<Outcome<TResult>>(new Outcome<TResult>.Success((TResult)result));
        }

        private PlaylistDraft CreateDraft(CreatePlaylistDraft create, DirectPeerCatalogTarget? target)
        {
            if (target is not null && create.Source is PlaylistDraftSource.Empty)
                SharedDraftCreated = target;
            var copied = create.Source is PlaylistDraftSource.QueueSnapshot;
            return new(copied ? Guid.NewGuid() : draftId, 1, string.Empty, copied ? [new(Entry, Track)] : [], null);
        }

        private LibraryBatchCommitReceipt Commit(CommandContext context)
        {
            committed = true;
            return new(context.Request.DirectCatalog?.AgreementId ?? Private, new(batchId, 3), context.OperationId, 7);
        }

        private PlaybackState QueueState(long revision, DirectPeerCatalogTarget? target) => new(Session, revision,
            new QueueSnapshot(revision, [new(Entry, Track)], false, new(Playlist, 4)) { DirectCatalog = target },
            PlaybackCapabilities.Transport, TransportStatus.Stopped);
    }
}
