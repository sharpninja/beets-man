using System.Collections.Immutable;
using BeetsMan.Desktop.Adapters.Persistence;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Presentation;
using BeetsMan.Desktop.Tests;
using BeetsMan.Host.Contracts.V1;
using LiteDB;
using Xunit;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Exercises the real preference dispatcher and the reopened local catalog with or without a host.</summary>
/// <remarks>2026-11-27: Bind WhitespacePreference_MatchesContract for TEST-SETTINGS-001#ac-ui-whitespace-contract and FR-SETTINGS-001#ac-ui-whitespace.</remarks>
public sealed class WhitespacePreferenceTests
{
    /// <summary>Checks local storage, theme isolation, revision enforcement and confirmed reset.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Integration")]
    public async Task WhitespacePreference_MatchesContract(bool connected)
    {
        var token = TestContext.Current.CancellationToken;
        using var folder = new TemporaryDirectory();
        var path = Path.Combine(folder.Path, "appearance.db");
        var library = connected ? Guid.NewGuid() : Guid.Empty;
        var origin = Guid.NewGuid();
        var host = connected ? new PlaybackRestartIntegrationTests.PreferenceHost(library, origin) : null;
        var request = new RequestContext(Guid.NewGuid(), origin);
        const string key = "appearance.whitespace";
        const string category = "appearance";
        string missing;
        using (var store = LiteDbDesktopPlaylistStore.Open(path, allowCreate: true))
            missing = Text(await Read(Bus(store)));

        using (var database = new LiteDatabase(path))
            database.GetCollection<BsonDocument>("preference_overrides").Upsert(new BsonDocument
            {
                ["_id"] = key, ["RegistryVersion"] = SharedLibraryDefaults.RegistryVersion, ["LocalRevision"] = 5L, ["Value"] = "future"
            });

        string unsupported;
        string[] values;
        bool staleReset;
        bool repeat;
        using (var store = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false))
        {
            var bus = Bus(store);
            var stored = await Read(bus);
            Assert.Equal(5, stored.Revision);
            Assert.Equal(PreferenceSource.BuiltIn, stored.Source);
            Assert.False(stored.CanEditShared);
            unsupported = Text(stored);

            var theme = Success(await bus.SendAsync(new SetLocalOverride(SharedLibraryDefaults.Theme, new PreferenceValue.Text("dark"), stored.Revision),
                Attempt(), token));
            var minimal = Success(await Write(bus, "minimal", theme.Revision));
            var normal = Success(await Write(bus, "normal", minimal.Revision));
            var reviewed = Success(await bus.QueryAsync(new GetPreferenceResetPlan(category), request, token));
            var spacious = Success(await Write(bus, "spacious", normal.Revision));
            values = [Text(minimal), Text(normal), Text(spacious)];
            staleReset = await Reset(bus, reviewed) is Outcome<PreferenceCategorySnapshot>.Conflict;
            repeat = Success(await Write(bus, "spacious", spacious.Revision)).Revision == spacious.Revision;
        }

        using var reopened = LiteDbDesktopPlaylistStore.Open(path, allowCreate: false);
        var offline = Bus(reopened);
        var persisted = await Read(offline);
        var invalid = await Write(offline, "future", persisted.Revision);
        var stale = await Write(offline, "minimal", persisted.Revision - 1);
        var shared = await offline.SendAsync(new SetSharedPreferences(category,
            ImmutableDictionary<string, PreferenceValue>.Empty.Add(key, new PreferenceValue.Text("normal")), 0), Attempt(), token);
        var retained = await Read(offline);
        var themeAfterWrites = Success(await offline.QueryAsync(new GetPreference(SharedLibraryDefaults.Theme), request, token));
        var resetReview = Success(await offline.QueryAsync(new GetPreferenceResetPlan(category), request, token));
        var reset = Success(await Reset(offline, resetReview));
        WhitespaceAssertions.VerifyPreference(new(missing, unsupported, values, Text(persisted), Text(retained),
            Text(Assert.Single(reset.Preferences, item => item.Key == key)), Text(themeAfterWrites),
            invalid is Outcome<EffectivePreference>.Invalid, stale is Outcome<EffectivePreference>.Conflict, staleReset, repeat,
            shared is Outcome<PreferenceCategorySnapshot>.Invalid, host?.LastChange is null));

        IRequestDispatcher Bus(LiteDbDesktopPlaylistStore store) => new PlaybackPreferenceHandlers(library, store, host).Register(new()).Build();
        async Task<EffectivePreference> Read(IRequestDispatcher dispatcher) => Success(await dispatcher.QueryAsync(new GetPreference(key), request, token));
        Task<Outcome<EffectivePreference>> Write(IRequestDispatcher dispatcher, string value, long revision) =>
            dispatcher.SendAsync(new SetLocalOverride(key, new PreferenceValue.Text(value), revision), Attempt(), token);
        Task<Outcome<PreferenceCategorySnapshot>> Reset(IRequestDispatcher dispatcher, PreferenceResetPlan plan) =>
            dispatcher.SendAsync(new ResetLocalPreferences(plan.PlanId, plan.Revision), Attempt(), token);
        CommandContext Attempt() => new(request, Guid.NewGuid());
    }

    private static string Text(EffectivePreference value) => Assert.IsType<PreferenceValue.Text>(value.Value).Value;
    private static T Success<T>(Outcome<T> outcome) => Assert.IsType<Outcome<T>.Success>(outcome).Value;

    /// <summary>Exercises both command orders, an external theme edit, and a dispatched save failure against LiteDB.</summary>
    /// <remarks>2026-11-27: Bind the mock-gated interleaving assertions for TEST-SETTINGS-001#ac-ui-whitespace-contract.</remarks>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task AppearanceEditsPreserveDraftsAndReconcileAcceptedValues()
    {
        var token = TestContext.Current.CancellationToken;
        using var folder = new TemporaryDirectory();
        var origin = Guid.NewGuid();
        var request = new RequestContext(Guid.NewGuid(), origin);
        WhitespaceAssertions.AppearanceEdit whitespaceFirst;
        WhitespaceAssertions.AppearanceEdit themeFirst;
        WhitespaceAssertions.AppearanceEdit stale;
        WhitespaceAssertions.AppearanceEdit retriedStale;
        WhitespaceAssertions.AppearanceEdit failed;
        WhitespaceAssertions.AppearanceEdit retried;
        using (var store = Open("whitespace-first"))
        {
            using var settings = await LoadAsync(Bus(store));
            settings.StageAppearanceCommand.Execute("dark");
            settings.StageWhitespaceCommand.Execute("minimal");
            await settings.ApplyWhitespaceCommand.ExecuteAsync(null).WaitAsync(token);
            whitespaceFirst = Observe(settings);
            await settings.ApplyAppearanceCommand.ExecuteAsync(null).WaitAsync(token);
            Assert.Equal("dark", Text(settings.EffectiveAppearance!));
        }
        using (var store = Open("theme-first"))
        {
            using var settings = await LoadAsync(Bus(store));
            settings.StageAppearanceCommand.Execute("dark");
            settings.StageWhitespaceCommand.Execute("minimal");
            await settings.ApplyAppearanceCommand.ExecuteAsync(null).WaitAsync(token);
            themeFirst = Observe(settings);
            await settings.ApplyWhitespaceCommand.ExecuteAsync(null).WaitAsync(token);
            Assert.Equal("minimal", Text(settings.EffectiveWhitespace!));
        }
        using (var store = Open("external-theme"))
        {
            var bus = Bus(store);
            using var settings = await LoadAsync(bus);
            settings.StageWhitespaceCommand.Execute("minimal");
            var write = new SetLocalOverride(AppearancePreferences.Theme, new PreferenceValue.Text("dark"), 0);
            Assert.Equal("dark", Text(Success(await bus.SendAsync(write, new(request, Guid.NewGuid()), token))));
            await settings.ApplyWhitespaceCommand.ExecuteAsync(null).WaitAsync(token);
            stale = Observe(settings);
            await settings.ApplyWhitespaceCommand.ExecuteAsync(null).WaitAsync(token);
            retriedStale = Observe(settings);
            Assert.Equal("dark", Text(Success(await bus.QueryAsync(new GetPreference(AppearancePreferences.Theme), request, token))));
        }
        using (var store = Open("write-failure"))
        {
            var bus = Bus(store);
            using var settings = await LoadAsync(new FailFirstWhitespaceSave(bus));
            settings.StageWhitespaceCommand.Execute("minimal");
            await settings.ApplyWhitespaceCommand.ExecuteAsync(null).WaitAsync(token);
            failed = Observe(settings);
            Assert.Equal("normal", Text(Success(await bus.QueryAsync(new GetPreference(AppearancePreferences.Whitespace), request, token))));
            await settings.ApplyWhitespaceCommand.ExecuteAsync(null).WaitAsync(token);
            retried = Observe(settings);
            Assert.Equal("minimal", Text(Success(await bus.QueryAsync(new GetPreference(AppearancePreferences.Whitespace), request, token))));
        }

        WhitespaceAssertions.VerifyAppearanceRecovery(new(whitespaceFirst, themeFirst, stale, retriedStale, failed, retried));

        LiteDbDesktopPlaylistStore Open(string scenario) => LiteDbDesktopPlaylistStore.Open(Path.Combine(folder.Path, scenario + ".db"), allowCreate: true);
        static IRequestDispatcher Bus(LiteDbDesktopPlaylistStore store) => new PlaybackPreferenceHandlers(Guid.Empty, store).Register(new()).Build();
        async Task<SettingsViewModel> LoadAsync(IRequestDispatcher bus)
        {
            var settings = new SettingsViewModel(new(bus, new InlineScheduler(), origin), Guid.NewGuid());
            await settings.OpenCategoryCommand.ExecuteAsync(AppearancePreferences.Category).WaitAsync(token);
            return settings;
        }
    }

    private static WhitespaceAssertions.AppearanceEdit Observe(SettingsViewModel settings) => new(
        Text(settings.EffectiveAppearance!), Text(settings.EffectiveWhitespace!),
        (settings.AppearanceDraft?.Value as PreferenceValue.Text)?.Value, (settings.WhitespaceDraft?.Value as PreferenceValue.Text)?.Value,
        settings.AppearanceDraft?.Revision, settings.WhitespaceDraft?.Revision, settings.Failure?.Code);

    /// <summary>Runs a theme Apply between a stale whitespace write and its explicit retry using real CQRS and LiteDB.</summary>
    /// <remarks>2026-11-28: Bind the mock-first rejected, theme-only and retried observations for TEST-SETTINGS-001#ac-ui-whitespace-contract.</remarks>
    [Fact]
    [Trait("Category", "Integration")]
    public async Task ApplyThemeKeepsLayoutWhileWhitespaceRetryIsPending()
    {
        var token = TestContext.Current.CancellationToken;
        using var folder = new TemporaryDirectory();
        using var store = LiteDbDesktopPlaylistStore.Open(Path.Combine(folder.Path, "stale-whitespace.db"), allowCreate: true);
        var bus = new PlaybackPreferenceHandlers(Guid.Empty, store).Register(new()).Build();
        var origin = Guid.NewGuid();
        var request = new RequestContext(Guid.NewGuid(), origin);
        using var settings = new SettingsViewModel(new(bus, new InlineScheduler(), origin), Guid.NewGuid());
        await settings.OpenCategoryCommand.ExecuteAsync(AppearancePreferences.Category).WaitAsync(token);
        settings.StageAppearanceCommand.Execute("dark");
        settings.StageWhitespaceCommand.Execute("minimal");
        var external = new SetLocalOverride(AppearancePreferences.Whitespace, new PreferenceValue.Text("spacious"), 0);
        Assert.Equal("spacious", Text(Success(await bus.SendAsync(external, new(request, Guid.NewGuid()), token))));

        await settings.ApplyWhitespaceCommand.ExecuteAsync(null).WaitAsync(token);
        var rejected = Observe(settings);
        await settings.ApplyAppearanceCommand.ExecuteAsync(null).WaitAsync(token);
        var savedTheme = Observe(settings);
        Assert.Equal("spacious", Text(Success(await bus.QueryAsync(new GetPreference(AppearancePreferences.Whitespace), request, token))));
        await settings.ApplyWhitespaceCommand.ExecuteAsync(null).WaitAsync(token);
        var retried = Observe(settings);
        Assert.Equal("minimal", Text(Success(await bus.QueryAsync(new GetPreference(AppearancePreferences.Whitespace), request, token))));
        WhitespaceAssertions.VerifyThemeDuringWhitespaceRetry(rejected, savedTheme, retried);
    }

    private sealed class InlineScheduler : IUiScheduler
    {
        public Task PostAsync(Action apply, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            apply();
            return Task.CompletedTask;
        }
    }

    /// <summary>Returns one typed write failure before forwarding retries to the real store.</summary>
    /// <remarks>2026-11-27: Use the same failure seam for TEST-SETTINGS-001#ac-ui-whitespace-contract and TEST-SETTINGS-002#ac-ui-whitespace-desktop.</remarks>
    internal sealed class FailFirstWhitespaceSave(IRequestDispatcher actual) : IRequestDispatcher
    {
        private bool fail = true;

        public Task<Outcome<TResult>> SendAsync<TResult>(ICommand<TResult> command, CommandContext context, CancellationToken cancellationToken)
        {
            if (fail && command is SetLocalOverride { Key: AppearancePreferences.Whitespace })
            {
                fail = false;
                return Task.FromResult<Outcome<TResult>>(new Outcome<TResult>.DependencyFailure("preference-write-failed", true));
            }
            return actual.SendAsync(command, context, cancellationToken);
        }

        public Task<Outcome<TResult>> QueryAsync<TResult>(IQuery<TResult> query, RequestContext context, CancellationToken cancellationToken) =>
            actual.QueryAsync(query, context, cancellationToken);
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("beets-whitespace-");
        internal string Path => directory.FullName;
        public void Dispose() => directory.Delete(recursive: true);
    }
}
