using CommunityToolkit.Mvvm.Input;
using System.Collections.Immutable;
using System.Text.Json;
using BeetsMan.Desktop.Application.Configuration;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Host.Contracts.V1;
using static BeetsMan.Testing.NativeReplicaMappingAssertions;
using LayoutContract = BeetsMan.Desktop.Tests.FluentSettingsLayoutAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Creates isolated preference stores for the Library override workflow.</summary>
/// <remarks>2026-12-05: Exercise TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout and TEST-SETTINGS-002#ac-fluent-settings-desktop through typed Library preference commands.</remarks>
internal sealed class NativeSettingsWorkflowFixture : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory("beets-mock-library-settings-");
    private readonly string local;
    private readonly string host;
    private readonly string spacing;

    internal NativeSettingsWorkflowFixture()
    {
        local = Path.Combine(root.FullName, "desktop-library.json");
        host = Path.Combine(root.FullName, "registered-host-library.json");
        spacing = Path.Combine(root.FullName, "appearance.txt");
        File.WriteAllText(local, JsonSerializer.Serialize(new LibrarySetting("original-catalog", "Copy", true)));
        File.WriteAllText(host, JsonSerializer.Serialize(new LibrarySetting("shared-catalog", "Copy", false)));
        File.WriteAllText(spacing, JsonSerializer.Serialize(new StoredDensity(AppearancePreferences.Spacious, 4)));
    }

    internal Provider Attach(string theme, bool connected, string fault, Func<string, double>? publishResource = null) =>
        new(local, host, spacing, theme, connected, fault, publishResource);

    public void Dispose() => root.Delete(recursive: true);

    private static readonly Guid LocalLibrary = Guid.Parse("4830ba3d-0cb4-459f-ace5-560fa0911d8a");
    private sealed record StoredDensity(string? Value, long Revision);

    /// <summary>Records the accepted revision and density available to the mounted Library surface.</summary>
    /// <remarks>2026-12-05: Reuse the typed dispatcher preference seam for TR-SETTINGS-ARCH-001#ac-ui-whitespace-layout.</remarks>
    private sealed class DensityStore(string path) : IDesktopPreferenceStore
    {
        internal StoredDensity Read() => JsonSerializer.Deserialize<StoredDensity>(File.ReadAllText(path))!;

        public Task<Outcome<StoredPreferences>> ReadPreferencesAsync(Guid library, string category, CancellationToken token) =>
            Task.FromResult<Outcome<StoredPreferences>>(new Outcome<StoredPreferences>.Success(Project(Read(), category)));

        public Task<Outcome<StoredPreferences>> WritePreferencesAsync(Guid library, string category, long expectedRevision,
            ImmutableDictionary<string, PreferenceValue?> values, CancellationToken token, long? expectedSharedRevision = null)
        {
            var current = Read();
            if (library != LocalLibrary || category != AppearancePreferences.Category ||
                !values.TryGetValue(AppearancePreferences.Whitespace, out var value) || value is not null and not PreferenceValue.Text)
            {
                return Task.FromResult<Outcome<StoredPreferences>>(new Outcome<StoredPreferences>.Invalid([new("wrong-local-preference")]));
            }
            if (expectedRevision != current.Revision)
            {
                return Task.FromResult<Outcome<StoredPreferences>>(new Outcome<StoredPreferences>.Conflict("stale-local-preferences", current.Revision));
            }
            var next = new StoredDensity((value as PreferenceValue.Text)?.Value, current.Revision + 1);
            File.WriteAllText(path, JsonSerializer.Serialize(next));
            return Task.FromResult<Outcome<StoredPreferences>>(new Outcome<StoredPreferences>.Success(Project(next, category)));
        }

        public Task<Outcome<StoredPreferences>> CacheSharedPreferenceAsync(Guid library, long revision, ReplicaSharedDefault value, CancellationToken token) =>
            Task.FromResult<Outcome<StoredPreferences>>(new Outcome<StoredPreferences>.DependencyFailure("density-is-desktop-local", false));

        private static StoredPreferences Project(StoredDensity density, string category) => new(category, density.Revision, 1,
            [.. PreferenceRegistry.Category(category).Select(item => new StoredPreference(item,
                item.Key == AppearancePreferences.Whitespace && density.Value is not null ? new PreferenceValue.Text(density.Value) : null, null))]);
    }

    internal sealed class Provider
    {
        private static readonly string[] Routes = ["Settings.Library", "Settings.Playback", "Settings.Appearance",
            "Settings.Notifications", "Settings.Shortcuts", "Settings.Plugins", "Settings.Diagnostics"];
        private readonly string local;
        private readonly string host;
        private readonly DensityStore spacing;
        private readonly PlaybackPreferenceHandlers preferences;
        private readonly Func<string, double>? publishResource;
        private readonly string theme;
        private readonly bool connected;
        private readonly string fault;
        private readonly List<LibrarySetting> writes = [];
        private string active = "";
        private string focus = "";
        private int width = 1280;
        private int height = 800;
        private bool blocked;
        private bool expanded;
        private LibrarySetting? draft;
        private bool resetting;
        private bool layoutResized;
        private double mountedPadding;
        private string mountedDensity = "";
        internal IRelayCommand Review { get; }
        internal IRelayCommand Apply { get; }
        internal IRelayCommand Cancel { get; }
        internal IReadOnlyList<LibrarySetting> Writes => writes;

        internal Provider(string local, string host, string spacing, string theme, bool connected, string fault,
            Func<string, double>? publishResource)
        {
            this.local = local;
            this.host = host;
            this.spacing = new DensityStore(spacing);
            this.publishResource = publishResource;
            preferences = new PlaybackPreferenceHandlers(LocalLibrary, this.spacing);
            this.theme = theme;
            this.connected = connected;
            this.fault = fault;
            Review = new RelayCommand(OpenReview, () => active == "Library" && draft is null);
            Apply = new RelayCommand(ApplyOverride, () => draft is not null && !blocked);
            Cancel = new RelayCommand(CancelReview, () => draft is not null && !blocked);
        }

        internal void Navigate(string route)
        {
            if (!Routes.Contains(route)) throw new ArgumentOutOfRangeException(nameof(route));
            active = route["Settings.".Length..];
            focus = active == "Library" ? "Library settings" : active;
            MountSpacing();
        }

        internal void ChooseImport(string mode)
        {
            if (draft is null) throw new InvalidOperationException("Import mode must be reviewed.");
            draft = draft with { ImportMode = mode, Artwork = fault == "lose artwork" ? false : draft.Artwork };
        }

        internal void Resize(int nextWidth, int nextHeight)
        {
            width = nextWidth;
            height = nextHeight;
            layoutResized = true;
            MountSpacing();
            if (fault == "commit on resize") ApplyOverride();
        }

        internal void Tab() => focus = focus == "Settings.Library.OverrideMode" ? "Settings.Library.ApplyOverride" : "Settings.Library.CancelOverride";

        internal void BeginBlocking() => blocked = true;

        internal void FinishBlocking() => blocked = false;

        internal LibrarySetting Current() => Read(local);

        internal LibrarySetting Host() => Read(host);

        internal LibrarySetting? Reviewed() => draft;

        internal string Density() => layoutResized && fault == "reset spacing" ? "Normal" : DisplayDensity(spacing.Read().Value);

        internal long DensityRevision() => spacing.Read().Revision;

        /// <summary>Publishes density only after the typed local command accepts the requested revision.</summary>
        /// <remarks>2026-12-05: Keep an active Library surface unchanged on rejected TEST-SETTINGS-002#ac-ui-whitespace-desktop writes.</remarks>
        internal async Task<bool> ChangeDensityAsync(string value, long revision)
        {
            var result = await preferences.HandleAsync(new SetLocalOverride(AppearancePreferences.Whitespace,
                new PreferenceValue.Text(value), revision), new CommandContext(new RequestContext(Guid.NewGuid(), null), Guid.NewGuid()),
                CancellationToken.None).ConfigureAwait(false);
            if (result is not Outcome<EffectivePreference>.Success { Value.Value: PreferenceValue.Text accepted }) return false;
            if (fault != "ignore density publication")
            {
                PublishSpacing(DisplayDensity(accepted.Value));
            }
            return true;
        }

        /// <summary>Confirms the typed Reset review and publishes the inherited spacing returned by the application.</summary>
        /// <remarks>2026-12-05: TEST-SETTINGS-002#ac-ui-whitespace-desktop requires the mounted surface to observe the accepted Reset.</remarks>
        internal async Task<bool> ConfirmDensityResetAsync()
        {
            var request = new RequestContext(Guid.NewGuid(), null);
            var plan = await preferences.HandleAsync(new GetPreferenceResetPlan(AppearancePreferences.Category), request,
                CancellationToken.None);
            if (plan is not Outcome<PreferenceResetPlan>.Success { Value: var approved }) return false;
            var applied = await preferences.HandleAsync(new ResetLocalPreferences(approved.PlanId, approved.Revision),
                new CommandContext(request, Guid.NewGuid()), CancellationToken.None);
            if (applied is not Outcome<PreferenceCategorySnapshot>.Success { Value: var snapshot }) return false;
            var accepted = snapshot.Preferences.Single(preference => preference.Key == AppearancePreferences.Whitespace);
            if (accepted.Value is not PreferenceValue.Text density) return false;
            PublishSpacing(DisplayDensity(density.Value));
            return true;
        }

        internal string Focused() => focus;

        internal bool IsBlocked() => blocked;

        internal double CardPadding() => mountedPadding;

        internal string MountedDensity() => mountedDensity;

        internal bool Expanded() => expanded;

        internal SettingCard[] Cards() =>
        [
            new("Appearance", Density(), true, true),
            new("Native library", Current().Catalog, active == "Library", active == "Library"),
            new("Registered host", Host().Catalog, connected, connected)
        ];

        internal LayoutContract.Observation CurrentLayout()
        {
            var compact = width < 1008;
            var columnWidth = width - (compact ? 0 : 236) - 2 * CardPadding();
            const int primaryWidth = 192;
            return new(Routes.ToArray(), compact, !compact, active == "Library" ? "Library settings" : active,
                active == "Library" && focus == "Library settings", theme == "Dark", connected,
                primaryWidth, Math.Min(primaryWidth, columnWidth));
        }

        internal LayoutContract.VerticalAccess BringIntoView(string automationId)
        {
            const double actionHeight = 36;
            var applies = string.Equals(automationId, "Settings.Library.ApplyOverride", StringComparison.Ordinal);
            if (!applies && automationId != "Settings.Library.CancelOverride") throw new ArgumentOutOfRangeException(nameof(automationId));
            var top = (expanded ? 470 : 278) + CardPadding();
            if (!applies && width < 1008) top += 44;
            var before = Math.Clamp(height - top, 0, actionHeight);
            var offset = Math.Max(0, top + actionHeight + CardPadding() - height);
            var after = fault == "clip actions" || (!applies && fault == "clip cancel")
                ? 0 : Math.Clamp(height + offset - top, 0, actionHeight);
            return new(actionHeight, before, after, 0, offset);
        }

        /// <summary>Reports the position and width of an individual action within the current review viewport.</summary>
        /// <remarks>2026-12-05: Discriminate separately clipped Apply and Cancel buttons for TEST-SETTINGS-002#ac-fluent-settings-desktop.</remarks>
        internal ActionBounds HorizontalBounds(string automationId)
        {
            var applies = automationId == "Settings.Library.ApplyOverride";
            if (!applies && automationId != "Settings.Library.CancelOverride") throw new ArgumentOutOfRangeException(nameof(automationId));
            var available = width - (width >= 1008 ? 236 : 0);
            var left = !applies && width >= 1008 ? CardPadding() + 204 : CardPadding();
            if ((applies && fault == "clip apply horizontally") || (!applies && fault == "clip cancel horizontally"))
            {
                left = available - 20;
            }
            return new(automationId, left, 184, available);
        }

        internal void BeginReset()
        {
            resetting = true;
            focus = "Settings.Reset.Cancel";
        }

        internal void CancelReset()
        {
            resetting = false;
            focus = "Library settings";
            MountSpacing();
        }

        internal bool Resetting() => resetting;

        private void OpenReview()
        {
            draft = Current();
            expanded = true;
            focus = "Settings.Library.OverrideMode";
        }

        private void ApplyOverride()
        {
            if (draft is null) return;
            var result = fault == "wrong catalog" ? draft with { Catalog = "another-catalog" } : draft;
            File.WriteAllText(local, JsonSerializer.Serialize(result));
            writes.Add(result);
            if (fault == "commit on resize") return;
            draft = null;
            focus = "Library settings";
        }

        private void CancelReview()
        {
            if (fault == "apply on cancel") ApplyOverride();
            draft = null;
            focus = "Library settings";
        }

        private static LibrarySetting Read(string path) => JsonSerializer.Deserialize<LibrarySetting>(File.ReadAllText(path))!;

        private void MountSpacing()
        {
            PublishSpacing(Density());
        }

        private void PublishSpacing(string accepted)
        {
            mountedDensity = accepted;
            mountedPadding = publishResource?.Invoke(accepted) ?? accepted switch
            {
                "Spacious" => 20,
                "Minimal" => 12,
                _ => 16
            };
        }

        private static string DisplayDensity(string? value) => value == AppearancePreferences.Spacious ? "Spacious" :
            value == AppearancePreferences.Minimal ? "Minimal" : "Normal";
    }
}
