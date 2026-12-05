using System.Collections.Immutable;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using CommunityToolkit.Mvvm.Input;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Verifies typed save validation, exact replay, and restoration of the inline playlist draft.</summary>
/// <remarks>2026-11-27: Exercise STB02-3 through STB02-5 and STB02-9 for FR-DISPATCH-001#ac-routing, ac-update and TEST-DISPATCH-002.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class PlaylistValidationScreenTests
{
    private const string RequiredName = "A playlist name is required.";
    private const string CorrectedName = "Harbor Mix";
    private static readonly Guid DraftId = new("8b080000-0000-0000-0000-000000000001");
    private static readonly Guid PlaylistId = new("8b080000-0000-0000-0000-000000000006");
    private static readonly ImmutableArray<PlaylistEntry> Entries =
    [
        new(new("8b080000-0000-0000-0000-000000000002"), new("8b080000-0000-0000-0000-000000000004")),
        new(new("8b080000-0000-0000-0000-000000000003"), new("8b080000-0000-0000-0000-000000000005"))
    ];
    private static readonly ImmutableArray<CatalogRow> Tracks =
    [
        new(Entries[0].TrackId, "Harbor Lights", [Entries[0].TrackId]),
        new(Entries[1].TrackId, "Night Crossing", [Entries[1].TrackId])
    ];

    /// <summary>Checks the approved error screen through real Avalonia controls and a controlled save result.</summary>
    /// <remarks>2026-11-27: Verify the visible song titles and a corrected save under FR-DISPATCH-001#ac-update.</remarks>
    [Theory]
    [InlineData("correct", null)]
    [InlineData("wrong validation text", "The required name message")]
    [InlineData("fresh replay", "Retry must keep the original operation")]
    [InlineData("lost focus", "Dismiss must restore focus to the playlist name")]
    [InlineData("production", null)]
    [Trait("Category", "Integration")]
    public async Task SaveReportsValidationAndKeepsTheOrderedDraft(string fixture, string? rejection)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch<bool>(async () =>
        {
            var initial = new ShellState(Guid.NewGuid(), 0, new(Workspace.Library),
                PresentationMode.Normal, PresentationMode.Normal, Guid.NewGuid(), []);
            var ports = new ValidationPorts(initial);
            var dispatcher = ContinuousTestCatalog.Register(new RequestDispatcher.Builder(), ports)
                .RegisterCommand<CreatePlaylistDraft, PlaylistDraft>(ports)
                .RegisterCommand<SavePlaylist, PlaylistSavedReceipt>(ports)
                .RegisterCommand<OpenOverlay, ShellState>(ports)
                .RegisterCommand<CloseOverlay, ShellState>(ports).Build();
            var services = new PresentationServices(dispatcher, new AvaloniaUiScheduler());
            using var shell = new ShellViewModel(services, initial.WindowId, initial);
            using var error = new ActionErrorViewModel(services, shell);
            var playback = new PlaybackPresentation(initial.PlaybackSessionId);
            using var library = new LibraryViewModel(services, Guid.NewGuid(), playback);
            using var draft = new PlaylistDraftViewModel(services, Guid.NewGuid(), playback);
            var root = fixture == "production" ? new LibraryView(library, draft, shell: shell, actionError: error)
                : ScriptedView(library, draft, shell, ports, fixture);
            var window = new Window { Content = root, Width = 1140, Height = 710 };
            await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
            {
                T Find<T>(string id) where T : Control => Assert.Single(root.GetVisualDescendants().OfType<T>(),
                    control => AutomationProperties.GetAutomationId(control) == id);
                async Task Click(string id)
                {
                    window.UpdateLayout();
                    var snapshot = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                    var node = Assert.Single(snapshot.Nodes, control => control.AutomationId == id && control.IsVisible && control.IsEnabled);
                    var result = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, deadline, token);
                    Assert.True(result.Succeeded, result.Message);
                }
                async Task Settle(Func<bool> ready)
                {
                    for (var count = 0; count < 160 && !ready(); count++)
                    {
                        await Task.Delay(15, token);
                        window.UpdateLayout();
                    }
                    Assert.True(ready(), "The playlist view did not reach the requested state.");
                }
                System.Collections.IEnumerable? EditorRows() => fixture == "production"
                    ? Find<DataGrid>("Library.Playlist.Order").ItemsSource : Find<ListBox>("Library.Playlist.Order").ItemsSource;
                IEnumerable<(Guid EntryId, string Title)> DisplayedOrder() => EditorRows()!
                    .Cast<LibraryView.PlaylistLine>().Select(row => (row.Entry.EntryId, row.Title));
                var expectedOrder = Entries.Zip(Tracks, (entry, track) => (entry.EntryId, track.Title)).ToArray();

                async Task Check()
                {
                    await Click("Library.Tracks");
                    IAsyncRelayCommand tracks = fixture == "production" ? library.NavigateLibraryTracksCommand : library.BrowseCommand;
                    await Settle(() => library.Page?.Category == CatalogCategory.Tracks && !tracks.IsRunning);
                    await Click("Library.Playlists");
                    IAsyncRelayCommand playlists = fixture == "production" ? library.OpenMusicGridCommand : library.BrowseCommand;
                    await Settle(() => library.Page?.Category == CatalogCategory.Playlists && !playlists.IsRunning);
                    await Click("SCR10.C01");
                    await Settle(() => draft.Draft is not null && EditorRows() is not null);
                    var name = Find<TextBox>("Library.Playlist.Name");
                    var save = Find<Button>("SCR11.C01");
                    var dialog = Find<Control>("SCR04");
                    Assert.Equal(string.Empty, name.Text);
                    Assert.Equal(expectedOrder, DisplayedOrder());
                    await Click("SCR11.C01");
                    await ports.Started.Task.WaitAsync(token);
                    Assert.False(save.IsEffectivelyEnabled);
                    Assert.False(dialog.IsEffectivelyVisible);
                    Assert.Equal("Saving playlist", Find<TextBlock>("Library.Playlist.Status").Text);
                    Assert.Equal(new SavePlaylist(DraftId, "", 2, null), Assert.Single(ports.Saves).Request);
                    if (fixture == "production")
                        RemoteControlIntegrationTests.CaptureEvidence(window, "playlist-validation-pending.png");
                    ports.Release.TrySetResult();
                    await Settle(() => dialog.IsEffectivelyVisible && Find<Button>("SCR04.C01").IsEffectivelyEnabled);
                    Assert.False(save.IsEffectivelyEnabled);
                    Assert.True(Find<TextBlock>("SCR04.Message").Text == RequiredName,
                        "The required name message must be visible in Action Error.");
                    Assert.Equal(ports.Saves[0].CorrelationId.ToString(), Find<TextBlock>("SCR04.Correlation").Text);
                    var opened = Assert.Single(shell.State!.Overlays);
                    Assert.Equal(draft.Scope.OwnerId, opened.OwnerId);
                    Assert.Single(ports.Opened);
                    if (fixture == "production")
                        RemoteControlIntegrationTests.CaptureEvidence(window, "playlist-validation-error.png");

                    await Click("SCR04.C02");
                    await Settle(() => ports.Saves.Count == 2 &&
                        Find<TextBlock>("SCR04.Correlation").Text == ports.Saves[1].CorrelationId.ToString() &&
                        Find<Button>("SCR04.C01").IsEffectivelyEnabled);
                    Assert.Equal(ports.Saves[0].Request, ports.Saves[1].Request);
                    Assert.True(ports.Saves[0].OperationId == ports.Saves[1].OperationId,
                        "Retry must keep the original operation identity.");
                    Assert.NotEqual(ports.Saves[0].CorrelationId, ports.Saves[1].CorrelationId);
                    Assert.Equal(opened, Assert.Single(shell.State!.Overlays));

                    await Click("SCR04.C01");
                    await Settle(() => !dialog.IsEffectivelyVisible);
                    Assert.Equal(new CloseOverlay(initial.WindowId, opened.OverlayId, OverlayCloseReason.Dismiss), Assert.Single(ports.Closed));
                    Assert.Empty(shell.State!.Overlays);
                    Assert.True(name.IsFocused, "Dismiss must restore focus to the playlist name.");
                    Assert.Equal(string.Empty, name.Text);
                    Assert.Equal(expectedOrder, DisplayedOrder());
                    Assert.Equal(Entries, draft.Draft!.Entries);
                    Assert.Null(draft.Saved);
                    Assert.Equal(2, ports.Saves.Count);
                    if (fixture == "production")
                        RemoteControlIntegrationTests.CaptureEvidence(window, "playlist-validation-restored.png");
                    name.Text = CorrectedName;
                    await Settle(() => draft.Name == CorrectedName);
                    await Click("SCR11.C01");
                    await Settle(() => draft.Saved?.PlaylistId == PlaylistId && !draft.SaveCommand.IsRunning);
                    Assert.Equal(new SavePlaylist(DraftId, CorrectedName, 2, null), ports.Saves[2].Request);
                    Assert.NotEqual(ports.Saves[0].OperationId, ports.Saves[2].OperationId);
                    Assert.Single(ports.Opened);
                    Assert.False(dialog.IsEffectivelyVisible);
                }

                try
                {
                    if (rejection is null)
                        await Check();
                    else
                        Assert.Contains(rejection, (await Assert.ThrowsAnyAsync<XunitException>(Check)).Message, StringComparison.Ordinal);
                }
                finally { ports.Release.TrySetResult(); }
            }, token);
            return true;
        }, token);
    }

    /// <summary>Builds the independent Jobs-free fixture for the approved inline error path.</summary>
    /// <remarks>2026-11-27: Supply explicit broken validation, replay, and focus paths for TEST-DISPATCH-002.</remarks>
    private static Control ScriptedView(LibraryViewModel library, PlaylistDraftViewModel draft, ShellViewModel shell,
        ValidationPorts ports, string fixture)
    {
        var name = Named(new TextBox { Text = "" }, "Library.Playlist.Name");
        var order = Named(new ListBox(), "Library.Playlist.Order");
        var status = Named(new TextBlock(), "Library.Playlist.Status");
        var save = Named(new Button { Content = "Save" }, "SCR11.C01");
        var dismiss = Named(new Button { Content = "Dismiss" }, "SCR04.C01");
        var retry = Named(new Button { Content = "Retry" }, "SCR04.C02");
        var create = Named(new Button { Content = "New playlist" }, "SCR10.C01");
        var message = Named(new TextBlock(), "SCR04.Message");
        var correlation = Named(new TextBlock(), "SCR04.Correlation");
        var dialog = Named(new StackPanel { IsVisible = false, Children = { message, correlation, dismiss, retry } }, "SCR04");
        var layout = new StackPanel { Children = { Category(CatalogCategory.Tracks), Category(CatalogCategory.Playlists),
            create, name, order, status, save } };
        name.TextChanged += (_, _) => draft.Name = name.Text ?? string.Empty;
        create.Click += async (_, _) =>
        {
            await draft.NewCommand.ExecuteAsync(null);
            order.ItemsSource = Entries.Zip(Tracks, (entry, track) => new LibraryView.PlaylistLine(entry, track.Title)).ToArray();
        };
        save.Click += async (_, _) =>
        {
            save.IsEnabled = false;
            status.Text = "Saving playlist";
            await draft.SaveCommand.ExecuteAsync(null);
            status.Text = string.Empty;
            if (draft.Failure is null)
            {
                save.IsEnabled = true;
                return;
            }
            await shell.OpenOverlayAsync(draft.Scope.OwnerId, new OverlayIntent.ChoosePresentation(), CancellationToken.None);
            ProjectError();
            dialog.IsVisible = true;
            retry.Focus();
        };
        retry.Click += async (_, _) =>
        {
            if (fixture == "fresh replay")
            {
                var last = ports.Saves[0];
                var fresh = last with { OperationId = Guid.NewGuid(), CorrelationId = Guid.NewGuid() };
                ports.Saves.Add(fresh);
                correlation.Text = fresh.CorrelationId.ToString();
                return;
            }
            await draft.Failure!.Retry!(CancellationToken.None);
            ProjectError();
        };
        dismiss.Click += async (_, _) =>
        {
            await shell.CloseAsync(shell.State!.Overlays[^1].OverlayId, OverlayCloseReason.Dismiss, CancellationToken.None);
            dialog.IsVisible = false;
            save.IsEnabled = true;
            if (fixture == "lost focus")
                save.Focus();
            else
                name.Focus();
        };
        return new StackPanel { Children = { layout, dialog } };

        Button Category(CatalogCategory category) => Named(new Button
        {
            Content = category.ToString(), Command = library.BrowseCommand, CommandParameter = new CatalogBrowseInput(category, new(), new(CatalogSortKey.Title))
        }, "Library." + category);

        void ProjectError()
        {
            message.Text = fixture == "wrong validation text" ? "Invalid." : RequiredName;
            correlation.Text = draft.Failure!.Stamp.CorrelationId.ToString();
        }
    }

    private static T Named<T>(T control, string id) where T : Control
    {
        AutomationProperties.SetAutomationId(control, id);
        return control;
    }

    /// <summary>Records the typed requests and holds the first save until the test permits validation.</summary>
    /// <remarks>2026-11-27: Provide an independent invalid result and exact replay evidence for FR-DISPATCH-001#ac-routing.</remarks>
    private sealed class ValidationPorts(ShellState initial) : IQueryHandler<BrowseCatalog, CatalogPage>,
        ICommandHandler<CreatePlaylistDraft, PlaylistDraft>, ICommandHandler<SavePlaylist, PlaylistSavedReceipt>,
        ICommandHandler<OpenOverlay, ShellState>, ICommandHandler<CloseOverlay, ShellState>
    {
        private readonly ShellHandlers shell = new(initial, null);
        internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal List<SaveAttempt> Saves { get; } = [];
        internal List<OpenOverlay> Opened { get; } = [];
        internal List<CloseOverlay> Closed { get; } = [];

        public Task<Outcome<CatalogPage>> HandleAsync(BrowseCatalog query, RequestContext context, CancellationToken token) =>
            Task.FromResult<Outcome<CatalogPage>>(new Outcome<CatalogPage>.Success(new(query.Category, query.Filter, query.Sort, 1,
                query.Category == CatalogCategory.Tracks ? Tracks : [])));

        public Task<Outcome<PlaylistDraft>> HandleAsync(CreatePlaylistDraft command, CommandContext context, CancellationToken token) =>
            Task.FromResult<Outcome<PlaylistDraft>>(new Outcome<PlaylistDraft>.Success(new(DraftId, 2, "", Entries, null)));

        public async Task<Outcome<PlaylistSavedReceipt>> HandleAsync(SavePlaylist command, CommandContext context, CancellationToken token)
        {
            Saves.Add(new(command, context.OperationId, context.Request.CorrelationId));
            Started.TrySetResult();
            await Release.Task.WaitAsync(token);
            return command.Name == CorrectedName
                ? new Outcome<PlaylistSavedReceipt>.Success(new(DraftId, PlaylistId, 3, DraftRevision: 3))
                : new Outcome<PlaylistSavedReceipt>.Invalid([new("required-playlist-name", nameof(SavePlaylist.Name))]);
        }

        public Task<Outcome<ShellState>> HandleAsync(OpenOverlay command, CommandContext context, CancellationToken token)
        {
            Opened.Add(command);
            return shell.HandleAsync(command, context, token);
        }

        public Task<Outcome<ShellState>> HandleAsync(CloseOverlay command, CommandContext context, CancellationToken token)
        {
            Closed.Add(command);
            return shell.HandleAsync(command, context, token);
        }
    }

    private sealed record SaveAttempt(SavePlaylist Request, Guid OperationId, Guid CorrelationId);
}
