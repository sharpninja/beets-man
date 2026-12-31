using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Library;
using BeetsMan.Desktop.Application.MediaJobs;
using BeetsMan.Desktop.Application.MetadataProviders;
using BeetsMan.Desktop.Application.PresentationState;
using BeetsMan.Desktop.Bootstrap;
using BeetsMan.Desktop.Presentation;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Checks the disc-listener assertions against distinct desktop and view identities.</summary>
/// <remarks>2026-12-31: Establish the mock gate for FR-MEDIAWORKFLOW-001#ac-explicit-provider and TEST-MEDIAWORKFLOW-001#ac-mock-then-bind.</remarks>
public sealed class DesktopDiscMetadataListenerMockTests
{
    /// <summary>Accepts the desktop listener and rejects a view owner as the metadata subject.</summary>
    [Fact]
    public async Task RejectsViewIdentityBeforeBindingDesktopStartup()
    {
        var fixture = new DesktopDiscMetadataListenerFixture();
        var token = TestContext.Current.CancellationToken;
        var allowed = await fixture.HandleAsync(fixture.Query(fixture.Listener), fixture.Context, token);
        fixture.Verify(fixture.View, allowed);

        var foreign = await fixture.HandleAsync(fixture.Query(fixture.View), fixture.Context, token);
        var invalid = Assert.IsType<Outcome<MetadataLookupResult>.Invalid>(foreign);
        Assert.Equal("metadata-subject-invalid", Assert.Single(invalid.Issues).Code);
        Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => fixture.Verify(fixture.View, foreign));
    }
}

/// <summary>Binds the listener assertion to the media jobs model constructed by desktop startup.</summary>
/// <remarks>2026-12-31: Verify the actual composition for FR-MEDIAWORKFLOW-001#ac-explicit-provider and TEST-MEDIAWORKFLOW-001#ac-mock-then-bind.</remarks>
public sealed class DesktopDiscMetadataListenerBindingTests
{
    /// <summary>Looks up the exact disc with the configured listener and preserves the separate view owner.</summary>
    [Fact]
    public async Task StartupUsesDesktopListenerForDiscMetadata()
    {
        var fixture = new DesktopDiscMetadataListenerFixture();
        var token = TestContext.Current.CancellationToken;
        var routes = new RequestDispatcher.Builder()
            .RegisterQuery<GetLibraryBatchMode, LibraryBatchMode>(fixture)
            .RegisterQuery<InspectAudioDisc, AudioDiscLayout>(fixture)
            .RegisterQuery<IdentifyAudioDisc, MetadataLookupResult>(fixture)
            .Build();
        var shell = new ShellState(Guid.NewGuid(), 0, new(Workspace.Library), PresentationMode.Normal, PresentationMode.Normal,
            Guid.NewGuid(), []);
        var services = new PresentationServices(routes, fixture, fixture.Listener);
        var presentation = await DesktopPresentation.StartAsync(services, shell, null, null, fixture.Library, fixture.Listener, token);
        try
        {
            var jobs = presentation.MediaJobs;
            await jobs.OpenDiscCommand.ExecuteAsync(fixture.Drive);
            await jobs.IdentifyDiscCommand.ExecuteAsync(null);
            Assert.Equal(fixture.Context.OriginInstanceId, fixture.ObservedOrigin);
            Assert.Equal(fixture.Query(fixture.Listener), fixture.ObservedQuery);
            fixture.Verify(jobs.Scope.OwnerId, new Outcome<MetadataLookupResult>.Success(Assert.IsType<MetadataLookupResult>(jobs.DiscMetadata)));
            Assert.Null(jobs.Failure);
        }
        finally
        {
            await presentation.StopAsync();
        }
    }
}

/// <summary>Provides a capability-only optical lookup with independently pinned identities and geometry.</summary>
/// <remarks>2026-12-31: Model the saved embedded-only source for TEST-MEDIAWORKFLOW-001#ac-mock-then-bind without consulting optical hardware or the network.</remarks>
internal sealed class DesktopDiscMetadataListenerFixture : IUiScheduler,
    IQueryHandler<GetLibraryBatchMode, LibraryBatchMode>,
    IQueryHandler<InspectAudioDisc, AudioDiscLayout>,
    IQueryHandler<IdentifyAudioDisc, MetadataLookupResult>
{
    private readonly AudioDiscLayout layout = new([new(1, 150, true)], 225);

    /// <summary>Gets the independently selected desktop listener.</summary>
    internal Guid Listener { get; } = new("4f0ea60a-ed9d-4c67-8c36-951954a88453");

    /// <summary>Gets a distinct view identity for the negative control.</summary>
    internal Guid View { get; } = new("77835359-876d-4bc3-89ce-fc4c1719b7fa");

    /// <summary>Gets the library bound to the desktop fixture.</summary>
    internal Guid Library { get; } = new("f15fb0df-dcbb-4be9-a9f6-40b9ec648551");

    /// <summary>Gets the only offered fixture drive.</summary>
    internal AudioDiscDevice Drive { get; } = new("disc-listener-fixture", "Disc listener fixture");

    /// <summary>Gets the desktop identity of the mock request context.</summary>
    internal RequestContext Context => new(Guid.NewGuid(), Listener);

    /// <summary>Gets the request captured at the lookup boundary.</summary>
    internal IdentifyAudioDisc? ObservedQuery { get; private set; }

    /// <summary>Gets the context origin captured at the lookup boundary.</summary>
    internal Guid? ObservedOrigin { get; private set; }

    /// <summary>Builds the expected request for the tested listener.</summary>
    internal IdentifyAudioDisc Query(Guid listener) => new(Drive.DeviceId, layout.LayoutDigest, listener);

    /// <summary>Checks the subject and the embedded-only capability result.</summary>
    internal void Verify(Guid view, Outcome<MetadataLookupResult> outcome)
    {
        Assert.NotEqual(Guid.Empty, view);
        Assert.NotEqual(Listener, view);
        var result = Assert.IsType<Outcome<MetadataLookupResult>.Success>(outcome).Value;
        Assert.Equal(new MetadataLookupSubject(Listener, MetadataConsumer.DiscIdentification, layout.LayoutDigest), result.Subject);
        Assert.Equal(MetadataProviderPreferences.EmbeddedTags, result.Provider.Id);
        Assert.Equal(MetadataCapability.DiscId, result.Required);
        Assert.Equal(MetadataLookupStatus.Unsupported, result.Status);
        Assert.Empty(result.Candidates);
    }

    /// <inheritdoc />
    public Task<Outcome<MetadataLookupResult>> HandleAsync(IdentifyAudioDisc query, RequestContext context, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        ObservedQuery = query;
        ObservedOrigin = context.OriginInstanceId;
        if (query != Query(Listener) || context.OriginInstanceId != Listener)
            return Task.FromResult<Outcome<MetadataLookupResult>>(new Outcome<MetadataLookupResult>.Invalid([new("metadata-subject-invalid")]));
        return Task.FromResult<Outcome<MetadataLookupResult>>(new Outcome<MetadataLookupResult>.Success(new(
            new(Listener, MetadataConsumer.DiscIdentification, layout.LayoutDigest),
            new(MetadataProviderPreferences.EmbeddedTags, "Embedded tags only", MetadataCapability.None),
            MetadataCapability.DiscId, MetadataLookupStatus.Unsupported, [], [MetadataRecoveryAction.ManualTags])));
    }

    /// <inheritdoc />
    public Task<Outcome<AudioDiscLayout>> HandleAsync(InspectAudioDisc query, RequestContext context, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Assert.Equal(Drive.DeviceId, query.DeviceId);
        return Task.FromResult<Outcome<AudioDiscLayout>>(new Outcome<AudioDiscLayout>.Success(layout));
    }

    /// <inheritdoc />
    public Task<Outcome<LibraryBatchMode>> HandleAsync(GetLibraryBatchMode query, RequestContext context, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        return Task.FromResult<Outcome<LibraryBatchMode>>(new Outcome<LibraryBatchMode>.Success(new(Library, null, 0, 0, false)));
    }

    /// <inheritdoc />
    public Task PostAsync(Action action, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        action();
        return Task.CompletedTask;
    }
}
