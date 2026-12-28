using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Views;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class NativeTrackDetailsBindingTests
{
    /// <summary>Verifies the mounted Versions list only stores explicit confirmation and survives a Tags-first reopen.</summary>
    /// <remarks>2026-12-28: Bind listener confirmation, closing unconfirmed edits, and scope to FR-TRACKVERSION-001#ac-confirmed-versions and TEST-TRACKVERSION-001#ac-mock-then-bind.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task VersionsTabConfirmsOnlyTheExactLinkAndCancelsUnsubmittedChoices(bool direct)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var folder = Directory.CreateTempSubdirectory("beets-versions-confirmation-");
            try
            {
                var transport = new VersionsTransportProbe();
                var fixture = await OpenAsync(folder, token, withAlternate: true, direct: direct, versionsTransport: transport);
                using var database = fixture.Database;
                using var model = fixture.Model;
                var alternate = Assert.IsType<Guid>(fixture.Alternate);
                var decoy = Guid.NewGuid();
                var dialog = new NativeTrackDetailsDialog(model, () =>
                [
                    new CatalogRow(alternate, "Night Drive (Live)", [alternate]) { NativeEntityRevision = 1 },
                    new CatalogRow(decoy, "Night Drive (Unverified)", [decoy])
                ]);
                var window = new Window { Width = 1120, Height = 700, Content = dialog.Dialog };
                await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
                {
                    var paused = Assert.IsType<PlaybackState>(fixture.Playback.State);
                    Assert.Equal(TransportStatus.Paused, paused.Status);
                    var opened = await OpenFromTagsAsync();
                    Assert.Equal(fixture.Track, opened.File.Identity.StableEntityId);
                    var owner = new RecordingCatalogScope(opened.File.Identity.LibraryId, opened.File.Identity.LocalCatalogId);
                    if (direct)
                        Assert.Equal(paused.Queue.DirectCatalog?.LocalCatalogId, owner.LocalCatalogId);
                    var baseline = await ReadLinksAsync();
                    Assert.Empty(baseline.Relations);

                    await StageLiveLinkAsync();
                    await ClickAsync("TrackDetails.Close");
                    Assert.Null(model.Snapshot);
                    Assert.Equal(baseline.Revision, (await ReadLinksAsync()).Revision);
                    Assert.Empty((await ReadLinksAsync()).Relations);

                    _ = await OpenFromTagsAsync();
                    await StageLiveLinkAsync();
                    await ClickAsync("TrackDetails.Versions.Confirm");
                    await Assert.IsAssignableFrom<Task>(model.ConfirmVersionCommand.ExecutionTask).WaitAsync(token);
                    Assert.Null(model.Failure);
                    var confirmed = await ReadLinksAsync();
                    var link = Assert.Single(confirmed.Relations);
                    Assert.Equal(alternate, link.StableTrackId);
                    Assert.Equal(RecordingClassification.LivePerformance, link.Classification);
                    Assert.Equal(baseline.Revision + 1, confirmed.Revision);
                    VerifyVisibleLink();

                    await ClickAsync("TrackDetails.Close");
                    _ = await OpenFromTagsAsync();
                    ShowVersions();
                    VerifyVisibleLink();
                    var classification = Find<ComboBox>("TrackDetails.Versions.Classification");
                    classification.SelectedIndex = 3;
                    await ClickAsync("TrackDetails.Close");
                    _ = await OpenFromTagsAsync();
                    ShowVersions();
                    VerifyVisibleLink();
                    Assert.Equal(link, Assert.Single((await ReadLinksAsync()).Relations));
                    Assert.Equal(confirmed.Revision, (await ReadLinksAsync()).Revision);
                    Assert.Equal(paused, fixture.Playback.State);
                    Assert.Equal(fixture.Occurrence, paused.ActiveQueueEntryId);
                    Assert.Empty(transport.Commands);
                    Assert.Empty(fixture.Native.Requests);

                    async Task<NativeTrackDetailsSnapshot> OpenFromTagsAsync()
                    {
                        await model.OpenCommand.ExecuteAsync(fixture.Track);
                        window.UpdateLayout();
                        var tabs = Assert.Single(window.GetVisualDescendants().OfType<TabControl>());
                        Assert.Equal(0, tabs.SelectedIndex);
                        Assert.Equal("TrackDetails.Tags", AutomationProperties.GetAutomationId(Assert.IsType<TabItem>(tabs.SelectedItem)));
                        return Assert.IsType<NativeTrackDetailsSnapshot>(model.Snapshot);
                    }

                    void ShowVersions()
                    {
                        var tabs = Assert.Single(window.GetVisualDescendants().OfType<TabControl>());
                        tabs.SelectedIndex = 2;
                        window.UpdateLayout();
                        Assert.Equal("TrackDetails.Versions", AutomationProperties.GetAutomationId(Assert.IsType<TabItem>(tabs.SelectedItem)));
                    }

                    async Task StageLiveLinkAsync()
                    {
                        ShowVersions();
                        var candidates = Find<ComboBox>("TrackDetails.Versions.Candidate");
                        Assert.Equal("Night Drive (Live)", Assert.Single(candidates.Items)?.ToString());
                        await SetIndexAsync("TrackDetails.Versions.Candidate", "0");
                        await SetIndexAsync("TrackDetails.Versions.Classification", "2");
                    }

                    void VerifyVisibleLink()
                    {
                        var row = Assert.Single(model.Snapshot!.VersionRows);
                        Assert.Equal(alternate, row.StableTrackId);
                        Assert.Equal(RecordingClassification.LivePerformance, row.Classification);
                        Assert.Equal("Night Drive", Assert.Single(Find<ListBox>("TrackDetails.Versions.List").Items)?.ToString());
                    }

                    T Find<T>(string id) where T : Control =>
                        Assert.Single(window.GetVisualDescendants().OfType<T>(), control =>
                            string.Equals(AutomationProperties.GetAutomationId(control), id, StringComparison.Ordinal));

                    async Task<StoredRecordingVersions> ReadLinksAsync() =>
                        Assert.IsType<Outcome<StoredRecordingVersions>.Success>(
                            await ((IRecordingVersionStore)database).ReadVersionsAsync(owner, fixture.Track, token)).Value;

                    async Task<TreeNode> FindNodeAsync(string id)
                    {
                        window.UpdateLayout();
                        var tree = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                        return Assert.Single(tree.Nodes, node => node.AutomationId == id && node.IsVisible && node.IsEnabled);
                    }

                    async Task ClickAsync(string id)
                    {
                        var node = await FindNodeAsync(id);
                        var clicked = await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, deadline, token);
                        Assert.True(clicked.Succeeded, clicked.Message);
                    }

                    async Task SetIndexAsync(string id, string index)
                    {
                        var node = await FindNodeAsync(id);
                        var applied = await client.SetPropertyAsync(new SetPropertyRequest
                        {
                            NodeId = node.Id, PropertyName = "SelectedIndex", Value = index
                        }, headers, deadline, token);
                        Assert.True(applied.Succeeded, applied.Message);
                    }
                }, token, ["SelectedIndex"]);
            }
            finally
            {
                folder.Delete(recursive: true);
            }
            return true;
        }, token);
    }

    /// <summary>Records any attempt to enqueue or play a recording during a metadata-only interaction.</summary>
    private sealed class VersionsTransportProbe : ICommandHandler<EnqueueTracks, PlaybackState>, ICommandHandler<PlayRecordingVersion, PlaybackState>
    {
        internal List<object> Commands { get; } = [];

        /// <inheritdoc />
        public Task<Outcome<PlaybackState>> HandleAsync(EnqueueTracks command, CommandContext context, CancellationToken token) => Reject(command);

        /// <inheritdoc />
        public Task<Outcome<PlaybackState>> HandleAsync(PlayRecordingVersion command, CommandContext context, CancellationToken token) => Reject(command);

        private Task<Outcome<PlaybackState>> Reject(object command)
        {
            Commands.Add(command);
            return Task.FromResult<Outcome<PlaybackState>>(new Outcome<PlaybackState>.Invalid([new("unexpected-version-transport")]));
        }
    }
}
