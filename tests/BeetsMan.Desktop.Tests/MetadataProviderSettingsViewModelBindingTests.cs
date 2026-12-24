using System.Collections.Immutable;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.MetadataProviders;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Host.Contracts.V1;
using Xunit;

namespace BeetsMan.Desktop.Tests;

/// <summary>Exercises the metadata Settings Toolkit commands through the actual local CQRS owner.</summary>
public sealed class MetadataProviderSettingsViewModelBindingTests
{
    private const string Key = MetadataProviderPreferences.Source;
    private const string BuiltIn = MetadataProviderPreferences.MusicBrainz;
    private const string Configured = "configured-album-track";
    private const string Embedded = MetadataProviderPreferences.EmbeddedTags;
    private const string WriteUnavailable = "provider-write-unavailable";

    [Fact]
    public async Task AppliesOnlyTheReviewedLocalProviderAndShowsWaitWhilePending()
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new SettingsFixture();
        using var model = fixture.NewViewModel();
        await model.LoadMetadataSourcesCommand.ExecuteAsync(null);
        Assert.Equal(new GetMetadataProviders(), fixture.Dispatch.Queries[0]);
        Assert.Equal(new GetPreference(Key), fixture.Dispatch.Queries[1]);
        Assert.Equal(BuiltIn, model.SavedMetadataProvider?.Id);
        Assert.Equal(PreferenceSource.BuiltIn, model.EffectiveMetadataSource?.Source);
        Assert.False(model.StageMetadataSourceCommand.CanExecute("unknown-provider"));

        model.StageMetadataSourceCommand.Execute(Configured);
        Assert.Equal(Configured, model.ProposedMetadataProvider?.Id);
        Assert.Equal(BuiltIn, model.SavedMetadataProvider?.Id);
        model.CancelMetadataSourceCommand.Execute(null);
        Assert.Null(model.ProposedMetadataProvider);
        Assert.Empty(fixture.Dispatch.Writes);

        model.StageMetadataSourceCommand.Execute(Configured);
        var held = fixture.Store.HoldNextWrite();
        var apply = model.ApplyMetadataSourceCommand.ExecuteAsync(null);
        Assert.True(model.IsInteractionBlocked);
        Assert.True(model.IsWriting);
        Assert.False(model.ApplyMetadataSourceCommand.CanExecute(null));
        Assert.False(model.CancelMetadataSourceCommand.CanExecute(null));
        Assert.Equal(Configured, model.ProposedMetadataProvider?.Id);
        Assert.Equal(BuiltIn, model.SavedMetadataProvider?.Id);
        Assert.Equal(new PreferenceValue.Text(BuiltIn), (await fixture.ReadAcceptedAsync(token)).Value);
        held.SetResult(null);
        await apply;

        Assert.False(model.IsInteractionBlocked);
        Assert.Null(model.ProposedMetadataProvider);
        var saved = Assert.IsType<MetadataProviderDescriptor>(model.SavedMetadataProvider);
        Assert.Equal(new(Configured, "Configured provider", MetadataCapability.Album | MetadataCapability.Track), saved);
        Assert.Equal(new SetLocalOverride(Key, new PreferenceValue.Text(Configured), 0), Assert.Single(fixture.Dispatch.Writes));
        Assert.Equal(PreferenceSource.LocalOverride, model.EffectiveMetadataSource?.Source);
        Assert.Equal(await fixture.ReadAcceptedAsync(token), model.EffectiveMetadataSource);

        using var reopened = fixture.NewViewModel();
        await reopened.LoadMetadataSourcesCommand.ExecuteAsync(null);
        Assert.Equal(model.EffectiveMetadataSource, reopened.EffectiveMetadataSource);
        Assert.Equal(saved, reopened.SavedMetadataProvider);
        Assert.Null(reopened.MetadataSourceDraft);
        Assert.Single(fixture.Dispatch.Writes);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task RetainsTheDraftAndRequiresExplicitRetryOrCancelAfterApplyFailure(bool stale, bool retry)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new SettingsFixture();
        using var model = fixture.NewViewModel();
        await model.LoadMetadataSourcesCommand.ExecuteAsync(null);
        model.StageMetadataSourceCommand.Execute(Configured);
        var held = fixture.Store.HoldNextWrite();
        var apply = model.ApplyMetadataSourceCommand.ExecuteAsync(null);
        Assert.True(model.IsInteractionBlocked);
        Assert.False(model.CancelMetadataSourceCommand.CanExecute(null));
        if (stale)
        {
            await fixture.CompetingChangeAsync(Embedded, token);
            held.SetResult(null);
        }
        else
            held.SetResult(new Outcome<StoredPreferences>.DependencyFailure(WriteUnavailable, true));
        await apply;

        Assert.False(model.IsInteractionBlocked);
        Assert.True(model.ApplyMetadataSourceCommand.CanExecute(null));
        Assert.True(model.CancelMetadataSourceCommand.CanExecute(null));
        Assert.Equal(Configured, model.ProposedMetadataProvider?.Id);
        Assert.Equal(stale ? Embedded : BuiltIn, model.SavedMetadataProvider?.Id);
        var expectedRevision = stale ? 1L : 0L;
        Assert.Equal(expectedRevision, model.MetadataSourceDraft?.Revision);
        var failure = Assert.IsType<PresentationFailure>(model.MetadataSourceFailure);
        Assert.Equal(stale ? "stale-local-preferences" : WriteUnavailable, failure.Code);
        Assert.Equal(stale ? PresentationFailureKind.Conflict : PresentationFailureKind.Dependency, failure.Kind);
        Assert.Single(fixture.Dispatch.Writes);
        Assert.Equal(await fixture.ReadAcceptedAsync(token), model.EffectiveMetadataSource);

        if (retry)
            await model.ApplyMetadataSourceCommand.ExecuteAsync(null);
        else
            model.CancelMetadataSourceCommand.Execute(null);

        Assert.Null(model.MetadataSourceDraft);
        Assert.Null(model.MetadataSourceFailure);
        Assert.Equal(retry ? Configured : stale ? Embedded : BuiltIn, model.SavedMetadataProvider?.Id);
        Assert.Equal(retry ? 2 : 1, fixture.Dispatch.Writes.Count);
        if (retry)
            Assert.Equal(expectedRevision, fixture.Dispatch.Writes[^1].ExpectedRevision);
        Assert.Equal(await fixture.ReadAcceptedAsync(token), model.EffectiveMetadataSource);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IgnoresAnApplyReceiptForTheWrongKeyOrTheSharedScope(bool wrongKey)
    {
        var token = TestContext.Current.CancellationToken;
        using var fixture = new SettingsFixture();
        using var model = fixture.NewViewModel();
        await model.LoadMetadataSourcesCommand.ExecuteAsync(null);
        model.StageMetadataSourceCommand.Execute(Configured);
        fixture.Dispatch.ReturnUnownedReceipt(new(wrongKey ? AppearancePreferences.Theme : Key, new PreferenceValue.Text(Configured),
            wrongKey ? PreferenceSource.LocalOverride : PreferenceSource.HostDefault, 1, true, false));
        await model.ApplyMetadataSourceCommand.ExecuteAsync(null);
        Assert.Equal(BuiltIn, model.SavedMetadataProvider?.Id);
        Assert.Equal(Configured, model.ProposedMetadataProvider?.Id);
        Assert.False(model.IsInteractionBlocked);
        Assert.Equal(await fixture.ReadAcceptedAsync(token), model.EffectiveMetadataSource);
    }

    private sealed class SettingsFixture : IDisposable
    {
        private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("beets-settings-provider-");
        private readonly Guid listener = Guid.NewGuid();
        private readonly Guid library = Guid.NewGuid();
        private readonly LiteDbDesktopPlaylistStore owner;
        private readonly RequestDispatcher routes;

        public SettingsFixture()
        {
            owner = LiteDbDesktopPlaylistStore.Open(Path.Combine(root.FullName, "settings.db"), allowCreate: true);
            Store = new(owner);
            var providers = new MetadataProviderCatalog([
                new DescriptorOnlyProvider(new(BuiltIn, "MusicBrainz", MetadataCapability.DiscId | MetadataCapability.Album | MetadataCapability.Track)),
                new DescriptorOnlyProvider(new(Configured, "Configured provider", MetadataCapability.Album | MetadataCapability.Track))
            ]);
            var preference = new PlaybackPreferenceHandlers(library, Store, canSelectMetadataProvider: providers.CanSelect);
            var registration = preference.Register(new RequestDispatcher.Builder());
            new MetadataProviderHandlers(listener, preference, providers, new UnusedMedia()).Register(registration);
            routes = registration.Build(typeof(GetPreference), typeof(GetMetadataProviders), typeof(SetLocalOverride));
            Dispatch = new(routes);
        }

        public DeferredSettingsStore Store { get; }
        public ObservedSettingsDispatch Dispatch { get; }

        public SettingsViewModel NewViewModel() => new(new(Dispatch, new ImmediateSettingsScheduler(), listener), Guid.NewGuid());

        public async Task<EffectivePreference> ReadAcceptedAsync(CancellationToken token) =>
            Assert.IsType<Outcome<EffectivePreference>.Success>(await routes.QueryAsync(
                new GetPreference(Key), new(Guid.NewGuid(), listener), token).ConfigureAwait(false)).Value;

        public async Task CompetingChangeAsync(string providerId, CancellationToken token)
        {
            var real = (IDesktopPreferenceStore)owner;
            var changes = ImmutableDictionary<string, PreferenceValue?>.Empty.Add(Key, new PreferenceValue.Text(providerId));
            Assert.IsType<Outcome<StoredPreferences>.Success>(await real.WritePreferencesAsync(library,
                MetadataProviderPreferences.Category, 0, changes, token).ConfigureAwait(false));
        }

        public void Dispose()
        {
            owner.Dispose();
            root.Delete(recursive: true);
        }
    }

    private sealed class DeferredSettingsStore(IDesktopPreferenceStore owner) : IDesktopPreferenceStore
    {
        private TaskCompletionSource<Outcome<StoredPreferences>?>? pending;

        public TaskCompletionSource<Outcome<StoredPreferences>?> HoldNextWrite() =>
            pending = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<Outcome<StoredPreferences>> ReadPreferencesAsync(Guid library, string category, CancellationToken token) =>
            owner.ReadPreferencesAsync(library, category, token);

        public async Task<Outcome<StoredPreferences>> WritePreferencesAsync(Guid library, string category, long expectedRevision,
            ImmutableDictionary<string, PreferenceValue?> values, CancellationToken token, long? expectedSharedRevision = null)
        {
            var hold = Interlocked.Exchange(ref pending, null);
            if (hold is not null && await hold.Task.WaitAsync(token).ConfigureAwait(false) is { } error)
                return error;
            return await owner.WritePreferencesAsync(library, category, expectedRevision, values, token, expectedSharedRevision).ConfigureAwait(false);
        }

        public Task<Outcome<StoredPreferences>> CacheSharedPreferenceAsync(Guid library, long revision, ReplicaSharedDefault value, CancellationToken token) =>
            owner.CacheSharedPreferenceAsync(library, revision, value, token);
    }

    private sealed class ObservedSettingsDispatch(RequestDispatcher owner) : IRequestDispatcher
    {
        private EffectivePreference? unownedReply;
        public List<object> Queries { get; } = [];
        public List<SetLocalOverride> Writes { get; } = [];

        public void ReturnUnownedReceipt(EffectivePreference reply) => unownedReply = reply;

        public Task<Outcome<TResult>> QueryAsync<TResult>(IQuery<TResult> query, RequestContext context, CancellationToken cancellationToken)
        {
            Queries.Add(query);
            return owner.QueryAsync(query, context, cancellationToken);
        }

        public Task<Outcome<TResult>> SendAsync<TResult>(ICommand<TResult> command, CommandContext context, CancellationToken cancellationToken)
        {
            if (command is SetLocalOverride edit)
            {
                Writes.Add(edit);
                if (unownedReply is { } reply)
                    return Task.FromResult((Outcome<TResult>)(object)new Outcome<EffectivePreference>.Success(reply));
            }
            return owner.SendAsync(command, context, cancellationToken);
        }
    }

    private sealed class ImmediateSettingsScheduler : IUiScheduler
    {
        public Task PostAsync(Action apply, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            apply();
            return Task.CompletedTask;
        }
    }

    private sealed class DescriptorOnlyProvider(MetadataProviderDescriptor descriptor) : IMetadataNetworkProvider
    {
        public MetadataProviderDescriptor Descriptor => descriptor;

        public Task<Outcome<ImmutableArray<MetadataCandidate>>> FindAsync(MetadataProviderRequest request, CancellationToken token) =>
            throw new InvalidOperationException("Settings must not perform metadata lookup.");
    }

    private sealed class UnusedMedia : IMetadataEmbeddedReader
    {
        public Task<Outcome<ImmutableArray<MetadataCandidate>>> ReadAsync(MetadataLookupSubject subject, string path, CancellationToken token) =>
            throw new InvalidOperationException("Settings must not open media.");
    }
}
