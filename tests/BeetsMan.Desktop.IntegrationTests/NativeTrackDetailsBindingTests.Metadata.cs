using System.Collections.Immutable;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.RemoteControl.Protocol.V1;
using Avalonia.VisualTree;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MetadataProviders;
using BeetsMan.Desktop.Application.Playback;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Views;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

public sealed partial class NativeTrackDetailsBindingTests
{
    /// <summary>Exercises one-time recovery in the real modal with independent catalog and listener identities.</summary>
    /// <remarks>2026-12-27: Bind the mock-gated unsupported and one-time cases to the stock UI and shared provider owner for TEST-MEDIAWORKFLOW-001.</remarks>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TrackDetailsRecoversMetadataWithoutSavingTheProviderOrDraft(bool embedded)
    {
        var token = TestContext.Current.CancellationToken;
        var session = HeadlessUnitTestSession.GetOrStartForAssembly(typeof(RemoteControlTestApp).Assembly);
        await session.Dispatch(async () =>
        {
            var folder = Directory.CreateTempSubdirectory("beets-track-details-metadata-");
            try
            {
                var remote = new NetworkSource(MetadataProviderPreferences.MusicBrainz, "MusicBrainz", MetadataCapability.Track);
                var disc = new NetworkSource("disc-only", "Disc-only test provider", MetadataCapability.DiscId);
                var reader = new EmbeddedSource();
                var metadata = new MetadataFixture(Guid.NewGuid(), Guid.NewGuid(), new([remote, disc]), reader);
                var selected = await OpenAsync(folder, token, metadata: metadata);
                using var database = selected.Database;
                using var model = selected.Model;
                var dispatcher = selected.Services.Dispatcher;
                var context = new RequestContext(Guid.NewGuid(), metadata.Listener);
                var saved = Assert.IsType<Outcome<EffectivePreference>.Success>(await dispatcher.SendAsync(
                    new SetLocalOverride(MetadataProviderPreferences.Source, new PreferenceValue.Text("disc-only"), 0),
                    new(context, Guid.NewGuid()), token)).Value;
                var paused = selected.Playback.State;
                var modal = new NativeTrackDetailsDialog(model, () => []);
                var window = new Window { Width = 1120, Height = 700, Content = modal.Dialog };
                await RemoteControlIntegrationTests.WithRemoteWindowAsync(window, async (client, headers, deadline) =>
                {
                    await model.OpenCommand.ExecuteAsync(selected.Track);
                    var owner = Assert.IsType<NativeTrackDetailsSnapshot>(model.Snapshot);
                    window.UpdateLayout();
                    var genre = Assert.Single(window.GetVisualDescendants().OfType<TextBox>(),
                        control => AutomationProperties.GetAutomationId(control) == "TrackDetails.Tags.genre");
                    genre.Text = "Unsaved genre";
                    await ClickAsync("TrackDetails.Tags.Lookup");
                    await Assert.IsAssignableFrom<Task>(model.LookupMetadataCommand.ExecutionTask).WaitAsync(token);

                    Assert.Empty(remote.Requests);
                    Assert.Empty(disc.Requests);
                    var unsupported = Assert.IsType<MetadataLookupResult>(model.Lookup);
                    Assert.Equal(MetadataLookupStatus.Unsupported, unsupported.Status);
                    Assert.Contains("Disc-only test provider", ResultText().Text);
                    var expectedSubject = new MetadataLookupSubject(metadata.Listener,
                        MetadataConsumer.TrackDetails, selected.Track.ToString("D"), owner.File.Identity.LocalCatalogId);
                    Assert.Equal(expectedSubject, unsupported.Subject);
                    await ClickAsync(embedded ? "TrackDetails.Tags.ReadEmbedded" : "TrackDetails.Tags.TryMusicBrainz");
                    await Assert.IsAssignableFrom<Task>(model.RecoverMetadataCommand.ExecutionTask).WaitAsync(token);
                    var result = Assert.IsType<MetadataLookupResult>(model.Lookup);
                    Assert.Equal(expectedSubject, result.Subject);
                    Assert.Equal(embedded ? MetadataLookupStatus.EmbeddedForReview : MetadataLookupStatus.MatchForReview, result.Status);
                    Assert.Contains(embedded ? "Embedded tags only" : "MusicBrainz", ResultText().Text);
                    Assert.Empty(disc.Requests);
                    if (embedded)
                    {
                        Assert.Empty(remote.Requests);
                        Assert.Equal((expectedSubject, owner.File.LocalPath), Assert.Single(reader.Requests));
                    }
                    else
                    {
                        var request = Assert.Single(remote.Requests);
                        Assert.Equal((expectedSubject, MetadataCapability.Track, "Night Drive"),
                            (request.Subject, request.Required, request.TrackTitle));
                        Assert.Empty(reader.Requests);
                    }
                    Assert.Equal("Unsaved genre", genre.Text);
                    Assert.Empty(selected.Native.Requests);
                    Assert.Equal(paused, selected.Playback.State);
                    Assert.Equal(saved, Assert.IsType<Outcome<EffectivePreference>.Success>(await dispatcher.QueryAsync(
                        new GetPreference(MetadataProviderPreferences.Source), context, token)).Value);

                    TextBlock ResultText() => Assert.Single(window.GetVisualDescendants().OfType<TextBlock>(),
                        control => AutomationProperties.GetAutomationId(control) == "TrackDetails.Tags.LookupStatus");

                    async Task ClickAsync(string id)
                    {
                        window.UpdateLayout();
                        var state = await client.GetSnapshotAsync(new GetSnapshotRequest(), headers, deadline, token);
                        var node = Assert.Single(state.Nodes, item => item.AutomationId == id && item.IsVisible && item.IsEnabled);
                        Assert.True((await client.InvokeClickAsync(new InvokeClickRequest { NodeId = node.Id }, headers, deadline, token)).Succeeded);
                    }
                }, token);
            }
            finally
            {
                folder.Delete(recursive: true);
            }
            return true;
        }, token);
    }

    /// <summary>Provides separate identities for catalog authorization and local provider selection.</summary>
    private sealed record MetadataFixture(Guid Listener, Guid CatalogActor, MetadataProviderCatalog Catalog, IMetadataEmbeddedReader Embedded);

    /// <summary>Records the network boundary after the shared provider handler validates its source and capability.</summary>
    private sealed class NetworkSource(string id, string label, MetadataCapability capabilities) : IMetadataNetworkProvider
    {
        public MetadataProviderDescriptor Descriptor { get; } = new(id, label, capabilities);
        internal List<MetadataProviderRequest> Requests { get; } = [];

        /// <inheritdoc />
        public Task<Outcome<ImmutableArray<MetadataCandidate>>> FindAsync(MetadataProviderRequest request, CancellationToken token)
        {
            Requests.Add(request);
            return Task.FromResult<Outcome<ImmutableArray<MetadataCandidate>>>(new Outcome<ImmutableArray<MetadataCandidate>>.Success(
                [new("network-choice", "Network title")]));
        }
    }

    /// <summary>Records the exact file handed to the embedded reader without involving any network adapter.</summary>
    private sealed class EmbeddedSource : IMetadataEmbeddedReader
    {
        internal List<(MetadataLookupSubject Subject, string Path)> Requests { get; } = [];

        /// <inheritdoc />
        public Task<Outcome<ImmutableArray<MetadataCandidate>>> ReadAsync(MetadataLookupSubject subject, string path, CancellationToken token)
        {
            Requests.Add((subject, path));
            return Task.FromResult<Outcome<ImmutableArray<MetadataCandidate>>>(new Outcome<ImmutableArray<MetadataCandidate>>.Success(
                [new("embedded-choice", "Embedded title")]));
        }
    }
}
