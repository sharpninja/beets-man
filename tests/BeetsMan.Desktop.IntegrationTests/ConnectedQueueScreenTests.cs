using System.Collections.Immutable;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Adapters.Configuration;
using BeetsMan.Desktop.Adapters.Host;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using BeetsMan.Host.Adapters.Persistence;
using BeetsMan.Host.Adapters.Syncthing;
using BeetsMan.Host.Api;
using BeetsMan.Host.Application;
using BeetsMan.Host.Bootstrap;
using BeetsMan.Host.Contracts.V1;
using BeetsMan.Host.Tests;
using LiteDB;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;
using Xunit.Sdk;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Exercises the full Settings layout matrix in an authenticated operator workspace.</summary>
/// <remarks>2026-12-29: Give TEST-SETTINGS-002#ac-fluent-settings-desktop a standalone headless gate without replaying Queue workflows.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class ConnectedOperatorSettingsLayoutTests
{
    /// <summary>Verifies the operator-only Settings states across both themes and layout breakpoints.</summary>
    [Fact]
    [Trait("Category", "Integration")]
    public Task ConnectedOperatorSettingsLayoutMatchesContract() => ConnectedQueueScreenTests.VerifyOperatorSettingsLayoutAsync();
}

/// <summary>Exercises the queue-to-playlist flow through the actual desktop and authenticated HTTPS host.</summary>
/// <remarks>2026-11-27: Verify STB03-12 through STB03-14 and the backed queue changes in STB04 for FR-PLAYER-001#ac-queue-autosave, ac-transport and TEST-PLAYER-002.</remarks>
[Collection(RemoteControlTestApp.CollectionName)]
public sealed class ConnectedQueueScreenTests
{
    private const string ManualPlaylistName = "Harbor Set";
    private enum Workflow { Queue, ManualDraft, Batch, Appearance, SettingsLayout, OperatorSettingsLayout }

    /// <summary>Rejects changed occurrence identities between a reordered draft, the host, and the reopened catalog.</summary>
    /// <remarks>2026-11-27: Rehearse the STB03 inline save and reopen checks for FR-LIBRARY-001#ac-browse.</remarks>
    [Theory]
    [InlineData(null, null)]
    [InlineData("bad selection", "selected catalog order")]
    [InlineData("recreated entry", "same occurrences")]
    [InlineData("wrong host order", "publish the reordered draft")]
    [InlineData("wrong host name", "publish the reordered draft")]
    [InlineData("wrong host revision", "publish the reordered draft")]
    [InlineData("wrong reopened order", "reopen the same saved occurrences")]
    [InlineData("changed queue", "leave the queue untouched")]
    public void RecognizesThePublishedInlineDraft(string? defect, string? rejected)
    {
        var harbor = new PlaylistEntry(Guid.Parse("b9030000-0000-0000-0000-000000000001"), Guid.Parse("b9030000-0000-0000-0000-000000000003"));
        var night = new PlaylistEntry(Guid.Parse("b9030000-0000-0000-0000-000000000002"), Guid.Parse("b9030000-0000-0000-0000-000000000004"));
        ImmutableArray<PlaylistEntry> moved = [night, harbor];
        var observation = new ManualPlaylistObservation(
            defect == "bad selection" ? moved : [harbor, night],
            defect == "recreated entry" ? [night with { EntryId = Guid.Empty }, harbor] : moved,
            defect == "wrong host order" ? [harbor, night] : moved,
            defect == "wrong reopened order" ? [harbor, night] : moved,
            defect == "wrong host name" ? "Wrong playlist" : ManualPlaylistName,
            defect == "wrong host revision" ? 1 : 2, 2, defect != "changed queue");

        if (rejected is null)
            AssertManualPlaylist(observation, harbor.TrackId, night.TrackId);
        else
            Assert.Contains(rejected, Assert.ThrowsAny<XunitException>(() => AssertManualPlaylist(observation, harbor.TrackId, night.TrackId)).Message,
                StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Compares visible and authoritative playlist observations without substituting track identity for occurrence identity.</summary>
    /// <remarks>2026-11-27: Share the STB03 assertions between independent responses and real persisted rows for FR-LIBRARY-001#ac-browse.</remarks>
    private static void AssertManualPlaylist(ManualPlaylistObservation observation, Guid harbor, Guid night)
    {
        Assert.True(observation.Appended.Select(entry => entry.TrackId).SequenceEqual([harbor, night]),
            "The draft must start in selected catalog order.");
        Assert.True(observation.Appended[0].EntryId != observation.Appended[1].EntryId &&
            observation.Draft.SequenceEqual([observation.Appended[1], observation.Appended[0]]),
            "Reorder must move the same occurrences.");
        Assert.True(observation.HostName == ManualPlaylistName && observation.HostRevision == observation.ReceiptRevision &&
            observation.Host.SequenceEqual(observation.Draft), "Save must publish the reordered draft.");
        Assert.True(observation.Reopened.SequenceEqual(observation.Host), "The catalog must reopen the same saved occurrences.");
        Assert.True(observation.QueueUnchanged, "Building a playlist must leave the queue untouched.");
    }

    /// <summary>Records visible draft rows, the committed host result, and the reopened catalog for the same inline edit.</summary>
    /// <remarks>2026-11-27: Track identity and revision across the STB03 persistence boundary for FR-LIBRARY-001#ac-browse.</remarks>
    private sealed record ManualPlaylistObservation(ImmutableArray<PlaylistEntry> Appended, ImmutableArray<PlaylistEntry> Draft,
        ImmutableArray<PlaylistEntry> Host, ImmutableArray<PlaylistEntry> Reopened, string HostName, long HostRevision, long ReceiptRevision,
        bool QueueUnchanged);

    /// <summary>Proves the playlist readiness checks detect early actions and a disabled replicated playlist.</summary>
    /// <remarks>2026-11-27: Exercise the save-to-catalog boundary before binding FR-PLAYER-001#ac-queue-autosave to the UI.</remarks>
    [Theory]
    [InlineData(false, false, false, null)]
    [InlineData(true, true, true, null)]
    [InlineData(false, true, false, "Saved playlist actions must wait for its catalog revision")]
    [InlineData(false, false, true, "Saved playlist actions must wait for its catalog revision")]
    [InlineData(true, false, true, "Replicated playlists must reopen")]
    public void RecognizesCoherentPlaylistActions(bool replicated, bool browseEnabled, bool actionEnabled, string? rejected)
    {
        void Verify() => AssertReadiness(replicated, browseEnabled, actionEnabled);
        if (rejected is null)
            Verify();
        else
            Assert.Contains(rejected, Assert.ThrowsAny<XunitException>(Verify).Message, StringComparison.Ordinal);
    }

    /// <summary>Proves that the default-width check rejects a tight header at the target window size.</summary>
    /// <remarks>2026-11-27: Cover the unreadable track and queue headers reported under FR-LIBRARY-001#ac-browse.</remarks>
    [Theory]
    [InlineData(86, false)]
    [InlineData(58, true)]
    public void DetectsTightLengthColumns(double width, bool rejected)
    {
        void Verify() => AssertColumnWidth(width, 82, "Length");
        if (rejected)
            Assert.Contains("Length must have room", Assert.ThrowsAny<XunitException>(Verify).Message, StringComparison.Ordinal);
        else
            Verify();
    }

    /// <summary>Rejects either an unexpected host write or a changed occurrence order.</summary>
    /// <remarks>2026-11-27: Rehearse the seek and toggle isolation checks for FR-PLAYER-001#ac-queue-autosave and TEST-PLAYER-002.</remarks>
    [Theory]
    [InlineData(5, false, null)]
    [InlineData(6, false, "advance the saved revision")]
    [InlineData(5, true, "change the saved occurrences")]
    public void DetectsHostWritesOutsideAutoSaveEdits(long revision, bool reversed, string? rejection)
    {
        PlaylistEntryData[] expected = [new(Guid.NewGuid(), Guid.NewGuid()), new(Guid.NewGuid(), Guid.NewGuid())];
        void Verify() => AssertHostPlaylistUnchanged(5, expected, revision, reversed ? expected.Reverse() : expected);

        if (rejection is null)
            Verify();
        else
            Assert.Contains(rejection, Assert.ThrowsAny<XunitException>(Verify).Message, StringComparison.Ordinal);
    }

    /// <summary>Checks that a local-only action leaves both persisted order and revision intact.</summary>
    /// <remarks>2026-11-27: Use the same comparison for fixture and authenticated host observations under FR-PLAYER-001#ac-queue-autosave.</remarks>
    private static void AssertHostPlaylistUnchanged(long expectedRevision, IEnumerable<PlaylistEntryData> expectedOrder,
        long actualRevision, IEnumerable<PlaylistEntryData> actualOrder)
    {
        Assert.True(expectedRevision == actualRevision, "A local-only action must never advance the saved revision.");
        Assert.True(expectedOrder.SequenceEqual(actualOrder), "A local-only action must never change the saved occurrences.");
    }

    /// <summary>Saves a queue with repeated tracks, changes its order with auto-save, and verifies the host after a local-only edit.</summary>
    /// <remarks>2026-11-27: Include the typed save error in the cross-platform FR-PLAYER-001#ac-queue-autosave assertion.</remarks>
    /// <remarks>2026-11-27: Verify the seek and switch loop with the exact playlist revision and active occurrence for TEST-PLAYER-002.</remarks>
    [Fact]
    [Trait("Category", "Integration")]
    public Task QueueCopyAndAutoSaveRespectTheHostVersion() => WithConnectedWindowAsync(Workflow.Queue);

    /// <summary>Drags and reorders two tracks in the inline editor, saves to the authenticated host, and reopens the catalog rows.</summary>
    /// <remarks>2026-11-27: Bridge STB03-5 and STB03-7 through STB03-11 to the real storage and replica for FR-LIBRARY-001#ac-browse and FR-RECORDS-001#ac-replicate.</remarks>
    [Fact]
    [Trait("Category", "Integration")]
    public Task InlinePlaylistDragReorderSaveAndReopenPreserveEntries() => WithConnectedWindowAsync(Workflow.ManualDraft);

    /// <summary>Reverts and commits real staged playlist changes through the visible batch review and a separate peer catalog.</summary>
    /// <remarks>2026-11-27: Verify peer privacy, the exact approval and publication for FR-LIBRARY-002#ac-batch-local, ac-batch-review, ac-batch-commit, ac-batch-revert, and TEST-LIBRARY-004.</remarks>
    [Fact]
    [Trait("Category", "Integration")]
    public Task BatchReviewControlsPublishOnlyExplicitlyApprovedPlaylistsToThePeer() => WithConnectedWindowAsync(Workflow.Batch);

    /// <summary>Opens Appearance reset in both themes on a desktop connected to its authenticated library host.</summary>
    /// <remarks>2026-11-28: Bind narrow connected dialog observations for TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
    [Fact]
    [Trait("Category", "Integration")]
    public Task ConnectedAppearanceResetFitsInBothThemes() => WithConnectedWindowAsync(Workflow.Appearance);

    /// <summary>Checks the seven-category layout on a registered desktop with read-only host configuration access.</summary>
    /// <remarks>2026-11-28: Bind the shared Settings observations to the authenticated workspace for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    [Fact]
    [Trait("Category", "Integration")]
    public Task ConnectedSettingsLayoutMatchesContract() => WithConnectedWindowAsync(Workflow.SettingsLayout);

    /// <summary>Checks the full headless matrix with an authenticated operator.</summary>
    /// <remarks>2026-12-29: Preserve the operator-only Settings states in TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    internal static Task VerifyOperatorSettingsLayoutAsync() => WithConnectedWindowAsync(Workflow.OperatorSettingsLayout);

    /// <summary>Runs one workflow in its own headless window, authenticated host, and temporary data stores.</summary>
    /// <remarks>2026-11-27: Isolate the two STB03 save entry points without copying their connected workspace setup.</remarks>
    private static async Task WithConnectedWindowAsync(Workflow workflow)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch<bool>(async () =>
        {
            var root = Directory.CreateTempSubdirectory("beets-connected-queue-");
            try { await VerifyAsync(root, workflow, token); }
            finally
            {
                if (workflow is Workflow.Appearance or Workflow.SettingsLayout or Workflow.OperatorSettingsLayout)
                    DesktopSpacing.Apply(null);
                root.Delete(recursive: true);
            }
            return true;
        }, token);
    }

    /// <summary>Creates a live connected workspace and exercises the selected production entry point.</summary>
    /// <remarks>2026-11-27: Drive the inline draft and queue-copy paths through the same persisted environment for FR-LIBRARY-001#ac-browse and FR-PLAYER-001#ac-queue-autosave.</remarks>
    /// <remarks>2026-11-28: Supply isolated table data to the connected Settings workspace for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    private static async Task VerifyAsync(DirectoryInfo root, Workflow workflow, CancellationToken token)
    {
        const string name = "Evening Queue";
        var libraryId = Guid.NewGuid();
        var instance = Guid.NewGuid();
        var peer = workflow == Workflow.Batch ? Guid.NewGuid() : (Guid?)null;
        var harbor = Guid.NewGuid();
        var night = Guid.NewGuid();
        var music = root.CreateSubdirectory("music").FullName;
        string hostData = Path.Combine(root.FullName, "host.db");
        foreach (var file in new[] { "Harbor Lights.mp3", "Night Crossing.mp3" })
            await File.WriteAllBytesAsync(Path.Combine(music, file), [1], token);
        using (LiteDbHostPlaylistStore.Open(hostData, true)) { }
        using (var database = new LiteDatabase(hostData))
        {
            database.GetCollection<BsonDocument>("registered_instances").Insert(new BsonDocument
                { ["_id"] = instance, ["LibraryId"] = libraryId, ["Role"] = "Desktop", ["Status"] = "Active" });
            if (peer is Guid replica)
                database.GetCollection<BsonDocument>("registered_instances").Insert(new BsonDocument
                    { ["_id"] = replica, ["LibraryId"] = libraryId, ["Role"] = "Desktop", ["Status"] = "Active" });
            SeedCatalog(database);
        }

        using var certificate = LoopbackHttpsFixture.CreateCertificate();
        var settingsOperator = workflow == Workflow.OperatorSettingsLayout;
        var verifySettings = workflow is Workflow.SettingsLayout or Workflow.OperatorSettingsLayout;
        var credentials = new Credentials(libraryId, instance, peer, settingsOperator);
        var host = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        host.Logging.ClearProviders();
        host.WebHost.ConfigureKestrel(listener => listener.Listen(IPAddress.Loopback, 0, endpoint => endpoint.UseHttps(certificate)));
        var beets = settingsOperator ? new BeetsImportOptions(Path.Combine(root.FullName, "fixture-beet"),
            Path.Combine(root.FullName, "beets.db"), ConfigurationPath: Path.Combine(root.FullName, "beets.yaml")) : null;
        await using var application = LibraryHostStartup.Build(host, new(libraryId, hostData, music,
            Path.Combine(root.FullName, "private"), Path.Combine(root.FullName, "work"), [], Beets: beets), credentials, credentials, credentials);
        await application.StartAsync(token);
        var address = new Uri(application.Urls.Single());
        var feed = new HeldCatalogFeed(libraryId, LoopbackHttpsFixture.CreateClientHandler(certificate));
        var approval = workflow == Workflow.Batch ? new BatchApprovalBarrier(libraryId, feed) : null;
        using var client = new HttpClient((HttpMessageHandler?)approval ?? feed);
        var settings = JsonBootstrapFile.ResolveDefaults(root.CreateSubdirectory("desktop").FullName, music);
        await using var desktop = new DesktopStartup(settings, [], libraryId, instance, _ => new PluginWorkerIntegrationTests.TestPlaybackOutput(),
            host: new(address, client, credentials), presentationScheduler: new AvaloniaUiScheduler());
        Success(await desktop.StartAsync(token));
        Success(await desktop.StopAsync(token));
        using (var database = new LiteDatabase(settings.DatabasePath))
            SeedCatalog(database);
        var ready = Success(await desktop.StartAsync(token));
        var models = Assert.IsType<DesktopPresentation>(ready.Presentation);
        if (verifySettings)
            await FluentSettingsLayoutScreenTests.SeedTablesAsync(desktop, ready, root, token);
        var store = application.Services.GetRequiredService<LiteDbHostPlaylistStore>();
        var view = verifySettings
            ? DesktopApp.CreateWorkspace(models, ready.PluginPackages, ready.Bootstrap.Effective, address.Host)
            : DesktopApp.CreateWorkspace(models);
        var window = new Window { Content = view, Width = 1120, Height = 690 };
        // 2026-12-29: Permit only theme index staging in these fixtures for TEST-SETTINGS-002#ac-fluent-settings-desktop.
        string[]? mutableProperties = workflow is Workflow.Appearance or Workflow.SettingsLayout or Workflow.OperatorSettingsLayout
            ? ["SelectedIndex"] : null;
        await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (remote, headers, deadline) =>
        {
            T Find<T>(string id) where T : Control => Assert.Single(view.GetVisualDescendants().OfType<T>(),
                control => control.IsEffectivelyVisible && AutomationProperties.GetAutomationId(control) == id);

            async Task Click(string id)
            {
                window.UpdateLayout();
                var actionDeadline = DateTime.UtcNow.AddSeconds(15);
                var tree = await remote.GetSnapshotAsync(new GetSnapshotRequest(), headers, actionDeadline, token);
                var target = Assert.Single(tree.Nodes, node => node.AutomationId == id && node.IsVisible && node.IsEnabled);
                var reply = await remote.InvokeClickAsync(new InvokeClickRequest { NodeId = target.Id }, headers, actionDeadline, token);
                Assert.True(reply.Succeeded, reply.Message);
            }

            async Task Finish(Task? task)
            {
                await Assert.IsAssignableFrom<Task>(task).WaitAsync(token);
                await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
                window.UpdateLayout();
            }
            static double ColumnWidth(DataGrid grid, string label) => Assert.Single(grid.Columns,
                column => column.Header as string == label).ActualWidth;
            async Task Capture(string path)
            {
                await Dispatcher.UIThread.InvokeAsync(static () => { }, DispatcherPriority.ApplicationIdle);
                RemoteControlIntegrationTests.CaptureEvidence(window, path);
            }

            async Task<SavedHostPlaylist> Read(Guid id) => Assert.IsType<SavedHostPlaylist>(Assert.IsType<HostOutcome<SavedHostPlaylist?>.Success>(
                await store.ReadPlaylistAsync(libraryId, id, token)).Value);

            async Task<SavedPlaylistButton> WaitForSidebarAsync(string id)
            {
                var wait = Stopwatch.StartNew();
                while (!Find<SavedPlaylistButton>(id).IsEffectivelyEnabled)
                {
                    Assert.True(wait.Elapsed < TimeSpan.FromSeconds(8), "The exact saved playlist version did not become actionable.");
                    await Task.Delay(25, token);
                }
                return Find<SavedPlaylistButton>(id);
            }

            if (workflow == Workflow.Appearance)
            {
                await WhitespaceLayoutTests.VerifyNarrowResetDialogs(window, models, "connected", remote, headers, deadline, token);
                return;
            }
            if (verifySettings)
            {
                Assert.True(models.HasMediaHost);
                feed.Release();
                await FluentSettingsLayoutScreenTests.VerifyRoutes(window, models, settingsOperator, remote, headers, token);
                return;
            }

            await Click("Library.Tracks");
            await Finish(models.Library.NavigateLibraryTracksCommand.ExecutionTask);
            var catalog = Find<DataGrid>("Library.Details");
            AssertColumnWidth(ColumnWidth(catalog, "Length"), 82, "Length");
            AssertColumnWidth(ColumnWidth(catalog, "Contributing artist"), 146, "Contributing artist");
            AssertColumnWidth(ColumnWidth(catalog, "Genre"), 80, "Genre");
            AssertColumnWidth(ColumnWidth(catalog, "Title"), 124, "Title");
            if (workflow == Workflow.ManualDraft)
            {
                await VerifyManualDraftAsync();
                return;
            }

            foreach (var track in new[] { harbor, night, harbor })
            {
                catalog.SelectedItem = Assert.Single(catalog.ItemsSource!.Cast<LibraryView.LibraryDetail>(), row => row.Catalog.Id == track);
                await Click("Library.AddToQueue");
                await Finish(models.Library.AddToQueueCommand.ExecutionTask);
            }
            Assert.Equal([harbor, night, harbor], models.Queue.Queue!.Entries.Select(entry => entry.TrackId));
            if (approval is not null && peer is Guid otherDesktop)
            {
                feed.Release();
                await VerifyBatchAsync(otherDesktop, approval);
                return;
            }
            await Capture("stb03-12-tracks-queued.png");

            await Click("Library.Queue.SaveAsPlaylist");
            await Finish(models.PlaylistDraft.CreateFromQueueCommand.ExecutionTask);
            Find<TextBox>("Library.Playlist.Name").Text = name;
            Assert.Equal([harbor, night, harbor], models.PlaylistDraft.Draft!.Entries.Select(entry => entry.TrackId));
            await Capture("stb03-13-queue-copy-draft.png");
            await Click("SCR11.C01");
            await Finish(models.PlaylistDraft.SaveCommand.ExecutionTask);
            Assert.True(models.PlaylistDraft.Failure is null,
                models.PlaylistDraft.Failure?.Issues.FirstOrDefault()?.Code ?? models.PlaylistDraft.Failure?.Code);
            var saved = Assert.IsType<PlaylistSavedReceipt>(models.PlaylistDraft.Saved);
            var original = await Read(saved.PlaylistId);
            Assert.Equal(name, original.Name);
            Assert.Equal([harbor, night, harbor], original.Entries.Select(entry => entry.TrackId));
            Assert.Equal(3, original.Entries.Select(entry => entry.EntryId).Distinct().Count());
            await Capture("stb03-14-queue-copy-saved.png");

            var sidebarId = $"Library.SavedPlaylist.{saved.PlaylistId:N}";
            var pending = Find<SavedPlaylistButton>(sidebarId);
            AssertReadiness(replicated: false, pending.IsEffectivelyEnabled, pending.ContextMenu is not null);
            Assert.Equal("Playlist saved. Waiting for catalog sync.", Find<TextBlock>("Library.Playlist.Status").Text);
            await Capture("stb03-14-saved-awaiting-replication.png");
            feed.Release();
            var available = await WaitForSidebarAsync(sidebarId);
            AssertReadiness(replicated: true, available.IsEffectivelyEnabled, available.ContextMenu is not null);
            Assert.Equal("Playlist saved", Find<TextBlock>("Library.Playlist.Status").Text);
            await Click(sidebarId);
            await Finish(models.Library.OpenMusicGridCommand.ExecutionTask);
            await Click("Library.List.Queue");
            Assert.Single(view.GetVisualDescendants().OfType<QueueView>(), queueView => queueView.IsEffectivelyVisible);
            Assert.Null(models.Queue.Queue!.BackingPlaylist);
            Assert.DoesNotContain(view.GetVisualDescendants().OfType<ToggleSwitch>(), toggle => toggle.IsEffectivelyVisible &&
                AutomationProperties.GetAutomationId(toggle) is "SCR13.C03" or "Library.Queue.AutoSave");
            await Capture("stb04-unbacked-queue-before-loading.png");
            await Click("Library.Queue.LoadSaved");
            await Finish(models.Queue.LoadPlaylistCommand.ExecutionTask);
            Assert.True(models.Queue.Failure is null, models.Queue.Failure?.Issues.FirstOrDefault()?.Code ?? models.Queue.Failure?.Code);
            Assert.Equal(saved.PlaylistId, models.Queue.Queue!.BackingPlaylist?.PlaylistId);
            Assert.Contains(name, Find<TextBlock>("Queue.Caption").Text, StringComparison.Ordinal);
            Assert.False(Find<ToggleSwitch>("SCR13.C03").IsChecked);
            Assert.Equal(original.Entries.Select(entry => entry.EntryId), models.Queue.Queue!.Entries.Select(entry => entry.EntryId));
            await Capture("stb04-10-loaded-playlist.png");

            await Click("Player.PlayPause");
            await Finish(models.Player.PlayPauseCommand.ExecutionTask);
            var active = models.Playback.State!.ActiveQueueEntryId;
            Assert.Equal(original.Entries[0].EntryId, active);
            await Capture("stb04-playlist-playing-auto-save-off.png");
            await SeekAsync(TimeSpan.FromSeconds(12));
            await CheckHostUnchanged(original);
            await Capture("stb04-playlist-seek-auto-save-off.png");

            await ToggleAsync(true);
            await CheckHostUnchanged(original);
            await Capture("stb04-11-auto-save-on.png");
            await ToggleAsync(false);
            await CheckHostUnchanged(original);
            await Capture("stb04-playlist-seek-auto-save-off-again.png");
            await ToggleAsync(true);
            var queueView = Assert.Single(view.GetVisualDescendants().OfType<QueueView>(), control => control.IsEffectivelyVisible);
            var grid = Find<DataGrid>("Queue.Order");
            AssertColumnWidth(ColumnWidth(grid, "Move"), 70, "Move");
            AssertColumnWidth(ColumnWidth(grid, "Length"), 82, "Length");
            var rows = grid.ItemsSource!.Cast<QueueView.QueueRow>().ToArray();
            var target = Assert.Single(grid.GetVisualDescendants().OfType<DataGridRow>(), row => ReferenceEquals(row.DataContext, rows[0]));
            using (var transfer = Assert.IsAssignableFrom<Func<DataTransfer>>(queueView.CaptureEntry(rows[2]))())
            {
                var drop = new DragEventArgs(DragDrop.DropEvent, transfer, target, new Point(2, 1), KeyModifiers.None);
                target.RaiseEvent(drop);
                Assert.Equal(DragDropEffects.Move, drop.DragEffects);
            }
            await Finish(models.Queue.ReorderCommand.ExecutionTask);
            var published = await Read(saved.PlaylistId);
            Assert.Equal(original.Revision + 1, published.Revision);
            Assert.Equal([original.Entries[2], original.Entries[0], original.Entries[1]], published.Entries);
            Assert.Equal("Saved to playlist", Find<TextBlock>("Queue.SaveStatus").Text);
            await Capture("stb04-published-order-auto-save-on.png");

            await SeekAsync(TimeSpan.FromSeconds(16));
            await CheckHostUnchanged(published);
            Assert.True(Find<ToggleSwitch>("SCR13.C03").IsChecked);
            await Capture("stb04-09-seek-with-auto-save-on.png");

            await ToggleAsync(false);
            await CheckHostUnchanged(published);
            await Capture("stb04-published-order-auto-save-off.png");
            grid.SelectedItem = Assert.Single(grid.ItemsSource!.Cast<QueueView.QueueRow>(), row => row.Entry.EntryId == original.Entries[0].EntryId);
            await Click("SCR13.C02");
            await Finish(models.Queue.RemoveCommand.ExecutionTask);
            Assert.Equal([original.Entries[2].EntryId, original.Entries[1].EntryId], models.Queue.Queue!.Entries.Select(entry => entry.EntryId));
            await CheckHostUnchanged(published);
            await Capture("stb04-local-removal-auto-save-off.png");

            async Task ToggleAsync(bool enabled)
            {
                await Click("SCR13.C03");
                await Finish(models.Queue.SetAutoSaveCommand.ExecutionTask);
                Assert.Equal(enabled, Find<ToggleSwitch>("SCR13.C03").IsChecked);
                Assert.Equal(enabled, models.Queue.Queue!.AutoSave);
                Assert.Equal(active, models.Playback.State!.ActiveQueueEntryId);
                // The Fluent switch thumb animates after the accepted value changes. Capture the settled state.
                await Task.Delay(TimeSpan.FromMilliseconds(250), token);
            }

            async Task SeekAsync(TimeSpan position)
            {
                var bar = Assert.Single(view.GetVisualDescendants().OfType<PlaybackBar>());
                var slider = Find<Slider>("Player.Seek");
                Assert.True(slider.IsEffectivelyEnabled);
                bar.BeginSeek();
                slider.Value = position.TotalSeconds;
                await bar.EndSeekAsync();
                Assert.Equal((active, position), (models.Playback.State!.ActiveQueueEntryId, models.Playback.State.Position));
            }

            async Task CheckHostUnchanged(SavedHostPlaylist before)
            {
                var after = await Read(saved.PlaylistId);
                AssertHostPlaylistUnchanged(before.Revision, before.Entries, after.Revision, after.Entries);
            }

            // 2026-11-27: Read the real peer feed around Cancel, Revert, and explicit Commit for TEST-LIBRARY-004.
            async Task VerifyBatchAsync(Guid otherDesktop, BatchApprovalBarrier barrier)
            {
                var names = new[] { "Morning batch", "Evening batch" };
                var batch = models.LibraryBatch;
                var peerPath = Path.Combine(root.FullName, "peer.db");
                using var peerClient = new HttpClient(LoopbackHttpsFixture.CreateClientHandler(certificate));
                using var peerStore = LiteDbDesktopPlaylistStore.Open(peerPath, allowCreate: true);
                var peerContext = new RequestContext(Guid.NewGuid(), otherDesktop);
                var peerReplica = new CatalogReplicaHandlers(libraryId, otherDesktop,
                    new HttpCatalogReplicaHost(peerClient, address, libraryId, otherDesktop, credentials), peerStore);
                var peerCatalog = new LiteDbCatalogReader(peerStore, libraryId, music, () => false);
                var cursor = await ReadPeerAsync(0, []);
                if (batch.Mode is null)
                    await batch.LoadCommand.ExecuteAsync(null);
                Assert.False(batch.Mode?.IsEnabled);
                await Capture("stb22-connected-disabled.png");
                await Click("Library.Batch.Toggle");
                await Finish(batch.SetModeCommand.ExecutionTask);
                Assert.True(batch.Mode?.IsEnabled);
                await Capture("stb22-connected-enabled.png");

                await StageBothAsync();
                await Capture("stb22-connected-staged.png");
                await Click("Library.Batch.Review");
                await Finish(batch.OpenReviewCommand.ExecutionTask);
                ReadReview();
                await Capture("stb22-connected-review.png");
                await Click("Library.Batch.Cancel");
                Assert.Equal(2, batch.Mode?.ChangeCount);
                Assert.False(barrier.Submitted.Task.IsCompleted);
                Assert.Equal(cursor, await ReadPeerAsync(cursor, []));
                await Capture("stb22-connected-canceled.png");
                await Click("Library.Batch.Review");
                await Finish(batch.OpenReviewCommand.ExecutionTask);
                ReadReview();
                await Click("Library.Batch.Revert");
                await Finish(batch.RevertCommand.ExecutionTask);
                Assert.True(batch.Mode is { IsEnabled: true, ChangeCount: 0 });
                Assert.Null(models.PlaylistDraft.StagedSave);
                Assert.False(barrier.Submitted.Task.IsCompleted);
                Assert.Equal(cursor, await ReadPeerAsync(cursor, []));
                await Capture("stb22-connected-reverted.png");

                await StageBothAsync();
                await Click("Library.Batch.Toggle");
                await Finish(batch.OpenReviewCommand.ExecutionTask);
                var reviewed = ReadReview();
                await Capture("stb22-connected-review-before-off.png");
                try
                {
                    await Click("Library.Batch.Commit");
                    var submitted = await barrier.Submitted.Task.WaitAsync(TimeSpan.FromSeconds(12), token);
                    Assert.Equal((reviewed.Version.BatchId, reviewed.Version.Revision, reviewed.ReviewId),
                        (submitted.BatchId, submitted.BatchRevision, (Guid?)submitted.ReviewId));
                    Assert.Equal(reviewed.Entries.Select(entry => entry.OperationId), submitted.Entries.Select(entry => entry.OperationId));
                    Assert.Equal(names, submitted.Entries.Select(entry => Assert.IsType<ApprovedBatchChange.Playlist>(entry.Change).Name));
                    Assert.True(batch.IsInteractionBlocked);
                    Assert.Equal(nameof(StandardCursorType.Wait), Find<Border>("Library.Batch.Dialog").Cursor?.ToString());
                    Assert.False(Find<Button>("Library.Batch.Cancel").IsEffectivelyEnabled);
                    Assert.Equal(cursor, await ReadPeerAsync(cursor, []));
                    await Capture("stb22-connected-committing.png");
                }
                finally { barrier.Release.TrySetResult(); }
                await Finish(batch.CommitCommand.ExecutionTask);
                var committed = Assert.IsType<LibraryBatchCommitReceipt>(batch.LastCommit);
                Assert.True(batch.Mode is { IsEnabled: false, ChangeCount: 0 });
                Assert.Equal(2, committed.Playlists.Length);
                Assert.Equal("Batch committed", Find<TextBlock>("Library.Batch.Status").Text);
                Assert.Equal(committed.CatalogRevision, await ReadPeerAsync(cursor, names.Order(StringComparer.Ordinal).ToArray()));
                foreach (var entry in reviewed.Entries)
                {
                    var accepted = Assert.Single(committed.Playlists, item => item.EntryOperationId == entry.OperationId);
                    var proposed = Assert.IsType<LibraryBatchChange.Playlist>(entry.Change);
                    var published = Success(await peerCatalog.ReadAsync(accepted.Version.PlaylistId, token));
                    Assert.Equal(accepted.Version, published.Version);
                    Assert.Equal(proposed.Entries, published.Entries.AsEnumerable());
                }
                var sidebarIds = committed.Playlists.Select(item => $"Library.SavedPlaylist.{item.Version.PlaylistId:N}").ToArray();
                Assert.DoesNotContain(sidebarIds, HasVisiblePlaylist);
                await Capture("stb22-connected-committed.png");
                barrier.ReleaseOriginReplica.TrySetResult();
                var elapsed = Stopwatch.StartNew();
                while (!sidebarIds.All(HasVisiblePlaylist))
                {
                    Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(8), "Both committed playlists must become available in the desktop catalog.");
                    await Task.Delay(25, token);
                }
                await Capture("stb22-connected-catalog-synced.png");

                bool HasVisiblePlaylist(string id) => view.GetVisualDescendants().OfType<SavedPlaylistButton>().Any(button =>
                    AutomationProperties.GetAutomationId(button) == id && button.IsEffectivelyVisible && button.IsEffectivelyEnabled);

                async Task StageBothAsync()
                {
                    foreach (var title in names)
                    {
                        await Click("Library.List.Queue");
                        await Click("Library.Queue.SaveAsPlaylist");
                        await Finish(models.PlaylistDraft.CreateFromQueueCommand.ExecutionTask);
                        Find<TextBox>("Library.Playlist.Name").Text = title;
                        await Click("SCR11.C01");
                        await Finish(models.PlaylistDraft.SaveCommand.ExecutionTask);
                        Assert.NotNull(models.PlaylistDraft.StagedSave);
                        Assert.Null(models.PlaylistDraft.Saved);
                    }
                    Assert.Equal(2, batch.Mode?.ChangeCount);
                    Assert.Equal("2 local changes", Find<TextBlock>("Library.Batch.Status").Text);
                }

                LibraryBatchReview ReadReview()
                {
                    var review = Assert.IsType<LibraryBatchReview>(batch.Review);
                    Assert.Equal(names, review.Entries.Select(entry => Assert.IsType<LibraryBatchChange.Playlist>(entry.Change).Name));
                    for (var index = 0; index < names.Length; index++)
                        Assert.Contains($"Save {names[index]} (3 tracks)", Find<TextBlock>($"Library.Batch.Change.{index + 1}").Text, StringComparison.Ordinal);
                    return review;
                }

                async Task<long> ReadPeerAsync(long after, string[] expected)
                {
                    var status = Success(await peerReplica.HandleAsync(new ResumeReplication(libraryId, otherDesktop, ReplicaRecoveryMode.Incremental, after),
                        new(peerContext, Guid.NewGuid()), token));
                    var page = Success(await peerCatalog.HandleAsync(new BrowseCatalog(CatalogCategory.Playlists, new(), new(CatalogSortKey.Title)), peerContext, token));
                    Assert.Equal(expected, page.Rows.Select(row => row.Title));
                    return status.Cursor;
                }
            }

            async Task VerifyManualDraftAsync()
            {
                var libraryView = Assert.IsType<LibraryView>(view);
                var originalQueue = Assert.IsType<QueueSnapshot>(models.Playback.State?.Queue);
                var selected = catalog.ItemsSource!.Cast<LibraryView.LibraryDetail>().ToArray();
                Assert.Equal([harbor, night], selected.Select(row => row.Catalog.Id));
                foreach (var row in selected.Reverse())
                    catalog.SelectedItems.Add(row);
                await Capture("stb03-05-inline-selection.png");

                await Click("Library.List.Playlist");
                await Click("SCR10.C01");
                await Finish(models.PlaylistDraft.NewCommand.ExecutionTask);
                Find<TextBox>("Library.Playlist.Name").Text = ManualPlaylistName;
                var editor = Find<DataGrid>("Library.Playlist.Order");
                ImmutableArray<PlaylistEntry> VisibleEntries() =>
                    [.. editor.ItemsSource!.Cast<LibraryView.PlaylistLine>().Select(line => line.Entry)];
                Assert.Empty(VisibleEntries());
                Assert.Equal(2, catalog.SelectedItems.Count);
                await Capture("stb03-07-inline-ready.png");

                var append = Assert.IsAssignableFrom<Func<DataTransfer>>(libraryView.CaptureCatalogDrag(selected[1]));
                using (var transfer = append())
                {
                    var hover = new DragEventArgs(DragDrop.DragOverEvent, transfer, editor, new Point(2, 1), KeyModifiers.None);
                    editor.RaiseEvent(hover);
                    Assert.Equal(DragDropEffects.Copy, hover.DragEffects);
                    Assert.Empty(VisibleEntries());
                    await Capture("stb03-09-inline-hover.png");
                    Drop(editor, transfer, DragDropEffects.Copy);
                }
                await Finish(models.PlaylistDraft.DropTracksCommand.ExecutionTask);
                var appended = VisibleEntries();
                Assert.Equal(2, appended.Length);
                await Capture("stb03-08-inline-tracks.png");

                var displayed = editor.ItemsSource!.Cast<LibraryView.PlaylistLine>().ToArray();
                Assert.Equal(appended.AsEnumerable(), displayed.Select(line => line.Entry));
                var reorder = Assert.IsAssignableFrom<Func<DataTransfer>>(libraryView.CaptureDraftEntryDrag(displayed[1]));
                window.UpdateLayout();
                var first = Assert.Single(editor.GetVisualDescendants().OfType<DataGridRow>(),
                    row => row.Index == 0 && row.IsEffectivelyVisible && ReferenceEquals(row.DataContext, displayed[0]));
                using (var transfer = reorder())
                    Drop(first, transfer, DragDropEffects.Move);
                await Finish(models.PlaylistDraft.ReorderCommand.ExecutionTask);
                var reordered = VisibleEntries();
                await Capture("stb03-10-inline-reordered.png");

                await Click("SCR11.C01");
                await Finish(models.PlaylistDraft.SaveCommand.ExecutionTask);
                Assert.Null(models.PlaylistDraft.Failure);
                var publishedReceipt = Assert.IsType<PlaylistSavedReceipt>(models.PlaylistDraft.Saved);
                var hostVersion = await Read(publishedReceipt.PlaylistId);
                var id = $"Library.SavedPlaylist.{publishedReceipt.PlaylistId:N}";
                Assert.False(Find<SavedPlaylistButton>(id).IsEffectivelyEnabled);
                feed.Release();
                await WaitForSidebarAsync(id);
                Assert.Equal(reordered.AsEnumerable(), VisibleEntries());
                await Capture("stb03-11-inline-saved.png");

                await Click(id);
                await Finish(models.Library.OpenMusicGridCommand.ExecutionTask);
                Assert.Equal(publishedReceipt.PlaylistId, models.Library.Page?.Filter.PlaylistId);
                ImmutableArray<PlaylistEntry> reopened = [.. catalog.ItemsSource!.Cast<LibraryView.LibraryDetail>()
                    .Select(row => new PlaylistEntry(Assert.IsType<Guid>(row.Catalog.PlaylistEntryId), row.Catalog.Id))];
                ImmutableArray<PlaylistEntry> committed = [.. hostVersion.Entries.Select(entry => new PlaylistEntry(entry.EntryId, entry.TrackId))];
                AssertManualPlaylist(new(appended, reordered, committed, reopened, hostVersion.Name,
                    hostVersion.Revision, publishedReceipt.Revision, Equals(originalQueue, models.Playback.State?.Queue)), harbor, night);
                await Capture("stb03-inline-reopened.png");
            }

            static void Drop(Control target, DataTransfer transfer, DragDropEffects expected)
            {
                var drop = new DragEventArgs(DragDrop.DropEvent, transfer, target, new Point(2, 1), KeyModifiers.None);
                target.RaiseEvent(drop);
                Assert.Equal(expected, drop.DragEffects);
            }
        }, token, mutableProperties,
            maxSnapshotBytes: 16 * 1024 * 1024);

        void SeedCatalog(LiteDatabase database)
        {
            var tracks = database.GetCollection<BsonDocument>("catalog_tracks");
            foreach (var (id, title, number) in new[] { (harbor, "Harbor Lights", 1), (night, "Night Crossing", 2) })
                tracks.Insert(new BsonDocument { ["_id"] = id, ["LibraryId"] = libraryId, ["Revision"] = 1L, ["Title"] = title,
                    ["TrackNumber"] = number, ["RelativePath"] = title + ".mp3" });
        }
    }

    private static T Success<T>(Outcome<T> result) => Assert.IsType<Outcome<T>.Success>(result).Value;

    /// <summary>Checks the same readiness outcome in the rehearsal and the real controls.</summary>
    private static void AssertReadiness(bool replicated, bool browseEnabled, bool actionEnabled) => Assert.True(
        replicated ? browseEnabled && actionEnabled : !browseEnabled && !actionEnabled,
        replicated ? "Replicated playlists must reopen and expose their actions." : "Saved playlist actions must wait for its catalog revision.");

    /// <summary>Checks the width reserved for the label, padding and sortable header indicator.</summary>
    private static void AssertColumnWidth(double actual, double minimum, string column) => Assert.True(actual >= minimum,
        $"{column} must have room for its column heading at the default width, but measured {actual:0.##} of {minimum:0.##} pixels.");

    /// <summary>Pauses only the fixture's catalog changes endpoint to control visibility of a confirmed save.</summary>
    /// <remarks>2026-11-27: Keep the host write live while delaying the replica for FR-PLAYER-001#ac-queue-autosave.</remarks>
    private sealed class HeldCatalogFeed(Guid library, HttpMessageHandler transport) : DelegatingHandler(transport)
    {
        private readonly string endpoint = "/" + CatalogReplicationRoutes.ChangesPath(library, 0, null, 1).Split('?')[0];
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal void Release() => released.TrySetResult();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri?.AbsolutePath == endpoint)
                await released.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Holds the authentic batch submission at the transport boundary for a pending-screen observation.</summary>
    /// <remarks>2026-11-27: Keep the actual review request and check peer privacy before publication for FR-LIBRARY-002#ac-batch-commit and TEST-LIBRARY-004.</remarks>
    private sealed class BatchApprovalBarrier(Guid library, HttpMessageHandler transport) : DelegatingHandler(transport)
    {
        private readonly string endpoint = "/" + ApprovedLibraryBatchRoutes.ApprovePath(library);
        private readonly string catalogEndpoint = "/" + CatalogReplicationRoutes.ChangesPath(library, 0, null, 1).Split('?')[0];
        internal TaskCompletionSource<ApproveLibraryBatchRequest> Submitted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource ReleaseOriginReplica { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <inheritdoc />
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == endpoint)
            {
                var submitted = await request.Content!.ReadFromJsonAsync<ApproveLibraryBatchRequest>(cancellationToken).ConfigureAwait(false);
                Submitted.TrySetResult(Assert.IsType<ApproveLibraryBatchRequest>(submitted));
                await Release.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            if (Submitted.Task.IsCompletedSuccessfully && request.RequestUri?.AbsolutePath == catalogEndpoint)
                await ReleaseOriginReplica.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
            return await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Issues an isolated desktop token and leaves all Syncthing credentials unavailable.</summary>
    /// <remarks>2026-11-27: Exercise the registered HTTPS playlist write boundary for TEST-PLAYER-002.</remarks>
    /// <remarks>2026-11-27: Authenticate the independent batch observer separately for FR-LIBRARY-002#ac-batch-commit and TEST-LIBRARY-004.</remarks>
    /// <summary>Authorizes the headless Settings operator with the same permission as the native session.</summary>
    /// <remarks>2026-12-29: Run the full Settings interaction matrix headlessly for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
    private sealed class Credentials(Guid library, Guid instance, Guid? peer, bool settingsOperator) : IHostAccessTokenVerifier, IRegisteredHostTokenProvider,
        IRegisteredSyncthingTokenProvider, IHostSenderTokenProvider
    {
        private readonly string secret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        private readonly string peerSecret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));

        public ValueTask<AuthenticatedHostInstance?> VerifyAsync(string bearerToken, CancellationToken cancellationToken) =>
            ValueTask.FromResult<AuthenticatedHostInstance?>(bearerToken == secret ? new(library, instance, CanManageRegistrations: settingsOperator) :
                peer is Guid other && bearerToken == peerSecret ? new(library, other) : null);

        ValueTask<string?> IRegisteredHostTokenProvider.GetTokenAsync(Guid libraryId, Guid instanceId, CancellationToken cancellationToken) =>
            ValueTask.FromResult(libraryId == library && instanceId == instance ? secret : libraryId == library && instanceId == peer ? peerSecret : null);

        ValueTask<string?> IRegisteredSyncthingTokenProvider.GetTokenAsync(Guid libraryId, Guid deviceId, CancellationToken cancellationToken) =>
            ValueTask.FromResult<string?>(null);

        ValueTask<string?> IHostSenderTokenProvider.GetTokenAsync(Guid libraryId, string deviceId, CancellationToken cancellationToken) =>
            ValueTask.FromResult<string?>(null);
    }
}
