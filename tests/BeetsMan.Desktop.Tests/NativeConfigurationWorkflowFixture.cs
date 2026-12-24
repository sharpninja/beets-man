using static BeetsMan.Testing.NativeLibraryEntryAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Models effective configuration and approval of a reviewed native write.</summary>
/// <remarks>2026-12-05: Exercise FR-NATIVELIBRARY-001#ac-effective-config and ac-startup-experience with typed configuration and startup commands.</remarks>
internal interface INativeConfigurationWorkflow
{
    IReadOnlyList<NativeWrite> Writes { get; }
    IReadOnlyList<string> Activity { get; }
    EffectiveOptions Read();
    ConfigurationReview Preview(string pathRule);
    void Cancel(Guid review);
    bool Approve(Guid review);
    bool Write(Guid review, int nativeItem);
    void WriteUsingEffectiveDefaults(int nativeItem);
}

/// <summary>Creates distinct local and registered-host configuration providers.</summary>
/// <remarks>2026-12-05: Exercise FR-NATIVELIBRARY-001#ac-effective-config and ac-startup-experience with typed configuration and startup commands.</remarks>
internal sealed class NativeConfigurationWorkflowFixture
{
    internal static INativeConfigurationWorkflow ForRoute(string route, CatalogIdentity catalog, string fault, Action<NativeWrite>? nativeWriter = null)
    {
        return route switch
        {
            "local" => new Provider(catalog, route, fault, nativeWriter,
            [
                new("main.yaml", "music", "default/{title}", "copy", "embedded"),
                new("artist-rules.yaml", null, "album/{track}", null, null)
            ]),
            "registered-host" => new Provider(catalog, route, fault, nativeWriter,
            [
                new("host.yaml", "host-music", "defaults/{title}", "copy", "automatic"),
                new("host-library.yaml", null, "releases/{track}", "in place", "embedded")
            ]),
            _ => throw new ArgumentOutOfRangeException(nameof(route))
        };
    }

    private sealed record ConfigFragment(string Name, string? Root, string? PathRule, string? Import, string? Provider);

    private sealed class Provider(CatalogIdentity catalog, string route, string fault, Action<NativeWrite>? nativeWriter,
        ConfigFragment[] layers) : INativeConfigurationWorkflow
    {
        private readonly List<NativeWrite> writes = [];
        private readonly List<string> activity = [];
        private readonly Dictionary<Guid, EffectiveOptions> previews = [];
        private readonly HashSet<Guid> approvals = [];
        private int Revision => route == "local" ? 13 : 41;
        public IReadOnlyList<NativeWrite> Writes => writes;
        public IReadOnlyList<string> Activity => activity;

        public EffectiveOptions Read()
        {
            activity.Add("options-read");
            return Effective();
        }

        public ConfigurationReview Preview(string pathRule)
        {
            var id = Guid.NewGuid();
            var effective = Effective();
            previews.Add(id, fault == "ignore override" ? effective : effective with { PathRule = pathRule });
            activity.Add("override-visible");
            var display = fault switch
            {
                "blank preview" => null,
                "misleading preview" => effective,
                _ => effective with { PathRule = pathRule }
            };
            return new(id, catalog, Revision, display);
        }

        public void Cancel(Guid review) => previews.Remove(review);

        public bool Approve(Guid review)
        {
            if (!previews.ContainsKey(review)) return false;
            activity.Add("approved");
            return approvals.Add(review);
        }

        public bool Write(Guid review, int nativeItem)
        {
            if (!previews.TryGetValue(review, out var options)) return false;
            if (!approvals.Remove(review) && fault != "write before review") return false;
            RecordWrite(nativeItem, options);
            activity.Add("native-write");
            return true;
        }

        /// <summary>Dispatches an ordinary write with the same resolved defaults used by a review.</summary>
        /// <remarks>2026-12-05: Verify native owner readback for TR-NATIVELIBRARY-ARCH-001#ac-contract and FR-NATIVELIBRARY-001#ac-effective-config.</remarks>
        /// <param name="nativeItem">The selected native item.</param>
        public void WriteUsingEffectiveDefaults(int nativeItem)
        {
            RecordWrite(nativeItem, Effective());
        }

        /// <summary>Submits the exact resolved options to the selected native owner.</summary>
        /// <remarks>2026-12-05: Share the native seam for both write paths under TR-NATIVELIBRARY-ARCH-001#ac-contract.</remarks>
        private void RecordWrite(int nativeItem, EffectiveOptions options)
        {
            var write = new NativeWrite(route, catalog, nativeItem, Revision, options);
            nativeWriter?.Invoke(write);
            writes.Add(write);
        }

        private EffectiveOptions Effective()
        {
            var fragments = fault == "ignore include" ? layers.Take(1).ToArray() : layers;
            return new(fragments.Select(fragment => fragment.Name).ToArray(),
                fragments.Last(fragment => fragment.Root is not null).Root!,
                fragments.Last(fragment => fragment.PathRule is not null).PathRule!,
                fragments.Last(fragment => fragment.Import is not null).Import!,
                fragments.Last(fragment => fragment.Provider is not null).Provider!);
        }
    }
}

/// <summary>Drives the startup and repair commands independently of catalog validation.</summary>
/// <remarks>2026-12-05: Observe path selection and validation for FR-NATIVELIBRARY-001#ac-startup-experience.</remarks>
internal interface INativeStartupWorkflow
{
    void Begin(StartupLocations? profile, string theme);
    void FinishValidation();
    void SelectLocations(StartupLocations locations);
    void ClickRepositoryLink();
    SetupObservation Read();
}

/// <summary>Supplies independently controlled configuration and native open results.</summary>
/// <remarks>2026-12-05: Record selected native paths and their resolved identity for TR-NATIVELIBRARY-ARCH-001#ac-contract.</remarks>
internal sealed class StartupValidationFixture(
    IReadOnlyDictionary<StartupLocations, StartupValidationFixture.Validation> configured)
{
    internal sealed record Validation(CatalogIdentity? Identity, string? Error);
    private readonly List<StartupLocations> read = [];
    private readonly List<StartupLocations> writes = [];
    internal IReadOnlyList<StartupLocations> ReadCalls => read;
    internal IReadOnlyList<StartupLocations> CatalogWrites => writes;

    internal Validation Verify(StartupLocations selected)
    {
        read.Add(selected);
        return configured.GetValueOrDefault(selected) ?? new(null, "catalog-unavailable");
    }

    internal void AttemptWrite(StartupLocations selected) => writes.Add(selected);
}

/// <summary>Exercises the startup presentation using the configured theme and independent catalog results.</summary>
/// <remarks>2026-12-05: Check first run, repair retries, and validated workspace activation for FR-NATIVELIBRARY-001#ac-startup-experience.</remarks>
internal sealed class NativeStartupWorkflowFixture(string fault, StartupValidationFixture catalog) : INativeStartupWorkflow
{
    private readonly List<Uri> browserRequests = [];
    private StartupLocations? profile;
    private CatalogIdentity? active;
    private string theme = "";
    private bool blocked;
    private int choices;
    private string route = "";
    private string? reason;

    private static Uri Repo => new("https://github.com/sharpninja/beets-man");

    public void Begin(StartupLocations? selected, string selectedTheme)
    {
        profile = selected;
        theme = selectedTheme;
        blocked = true;
        route = "splash";
    }

    /// <summary>Resolves the selected paths and exposes either the validated workspace or a recoverable error.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-startup-experience keeps activation behind independent catalog validation.</remarks>
    public void FinishValidation()
    {
        if (profile is null)
        {
            (route, reason, active) = ("setup", null, null);
        }
        else
        {
            if (fault == "write during setup") catalog.AttemptWrite(profile);
            var validated = (choices, fault) == (1, "ignore chosen retry")
                ? new StartupValidationFixture.Validation(null, "catalog-unavailable")
                : catalog.Verify(profile);
            active = validated.Identity;
            reason = validated.Error;
            route = active is not null || (choices, fault) is
                (0, "ordinary library on initial failure") or (1, "false successful retry") ? "workspace" : "repair";
        }
        blocked = fault == "pointer remains";
    }

    public void SelectLocations(StartupLocations locations)
    {
        profile = locations;
        choices++;
        blocked = fault != "missing repair wait";
    }

    public void ClickRepositoryLink()
    {
        if (fault != "unclickable repository")
            browserRequests.Add(Repo);
    }

    public SetupObservation Read()
    {
        var colors = theme == "Dark"
            ? (Text: 0x102316, Normal: 0xBBEBC3, Hover: 0xD4F6D8, Pressed: 0x9DD5A6)
            : (Text: 0xFFFFFF, Normal: 0x22593B, Hover: 0x174529, Pressed: 0x123D24);
        var action = new ActionContrast(Contrast(colors.Text, colors.Normal),
            Contrast(colors.Text, fault == "low hover contrast" ? colors.Text : colors.Hover),
            Contrast(colors.Text, fault == "low pressed contrast" ? colors.Text : colors.Pressed));
        var blankSplash = route == "splash" && fault == "blank splash";
        return new(theme, route, reason, blankSplash ? "" : "Beets Man", !blankSplash && fault != "lost icon", Repo, action,
            catalog.CatalogWrites.Count, blocked, browserRequests.ToArray(), active);
    }

    private static double Contrast(int foreground, int background)
    {
        static double Channel(int raw)
        {
            var value = raw / 255d;
            return value <= 0.04045 ? value / 12.92 : Math.Pow((value + 0.055) / 1.055, 2.4);
        }
        static double Luminance(int rgb) =>
            0.2126 * Channel(rgb >> 16 & 255) + 0.7152 * Channel(rgb >> 8 & 255) + 0.0722 * Channel(rgb & 255);
        var first = Luminance(foreground);
        var second = Luminance(background);
        return (Math.Max(first, second) + 0.05) / (Math.Min(first, second) + 0.05);
    }
}
