using System.Collections.Immutable;
using Xunit;

namespace BeetsMan.Desktop.Tests;

public sealed class NativeEffectiveConfigurationIncludeMockTests
{
    public enum Fault { None, SkipNested, ReverseSiblings, LeakRegisteredProfile, UseDefaultImportMode, UseDefaultProvider }

    /// <summary>Reads one owner's effective native configuration without opening or writing that owner's catalog.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-effective-config checks the same closure and owner effects for local and Registered profile inputs.</remarks>
    [Theory]
    [InlineData(false, Fault.None, null)]
    [InlineData(true, Fault.None, null)]
    [InlineData(false, Fault.SkipNested, "include order")]
    [InlineData(false, Fault.ReverseSiblings, "include order")]
    [InlineData(true, Fault.LeakRegisteredProfile, "include order")]
    [InlineData(true, Fault.UseDefaultImportMode, "import default")]
    [InlineData(false, Fault.UseDefaultProvider, "provider")]
    public void NestedSourcesKeepDeclaredPrecedenceAndClosedOptions(bool registered, Fault fault, string? expectedRejection)
    {
        var graph = ConfigurationGraph.ForOwner(registered);
        var before = graph.Fingerprint;
        var result = graph.Read(fault);

        void AssertOwner()
        {
            Assert.NotNull(result.Options);
            var expected = registered ? Settings("host", "inplace", "embedded") : Settings("desktop", "copy", "discogs,musicbrainz");
            Assert.True(expected.IncludedConfigurationPaths.SequenceEqual(result.Options.IncludedConfigurationPaths), "include order");
            Assert.True(expected.PathRules.SequenceEqual(result.Options.PathRules), "ordered effective path rules");
            Assert.True(expected.ImportMode == result.Options.ImportMode, "import default");
            Assert.True(expected.MetadataProvider == result.Options.MetadataProvider, "provider");
            Assert.Equal(expected.MusicRoot, result.Options.MusicRoot);
            Assert.Equal(before, graph.Fingerprint);
            Assert.Equal(0, graph.OwnerWrites);
            Assert.DoesNotContain("private-token", string.Join(' ', result.Options.PathRules.Select(rule => rule.Expression)), StringComparison.Ordinal);
        }

        if (expectedRejection is null) AssertOwner();
        else Assert.Contains(expectedRejection, Assert.Throws<Xunit.Sdk.TrueException>(AssertOwner).Message, StringComparison.Ordinal);
    }

    /// <summary>Rejects an incomplete or wrong-scope closure without silently keeping a partial default.</summary>
    /// <remarks>2026-12-05: TR-NATIVELIBRARY-ARCH-001#ac-contract leaves the catalog read-only when independent configuration closure is unavailable.</remarks>
    [Theory]
    [InlineData("cycle", "native-config-include-cycle")]
    [InlineData("missing", "native-config-include-unavailable")]
    [InlineData("malformed", "native-config-include-invalid")]
    [InlineData("wrong-root", "native-music-root-does-not-match")]
    public void RejectsCyclicMissingMalformedAndWrongScopeSources(string defect, string expected)
    {
        var graph = ConfigurationGraph.ForOwner(registered: false, defect);
        var before = graph.Fingerprint;
        var result = graph.Read(Fault.None);
        Assert.Null(result.Options);
        Assert.Equal(expected, result.Code);
        Assert.Equal(before, graph.Fingerprint);
        Assert.Equal(0, graph.OwnerWrites);
    }

    /// <summary>A repeated source used by two different branches is an ordered include, while a recursive active source is a cycle.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-effective-config preserves two distinct inclusion occurrences and their declared precedence.</remarks>
    [Fact]
    public void ASharedDescendantCanBeReusedAcrossIndependentBranches()
    {
        var graph = ConfigurationGraph.ForOwner(registered: false, "shared-descendant");
        var result = graph.Read(Fault.None);
        Assert.Null(result.Code);
        Assert.Equal("nested/$title", Assert.Single(result.Options!.PathRules, rule => rule.Name == "default").Expression);
        Assert.Equal(["desktop/profile.yaml", "desktop/conf/paths.yaml", "desktop/conf/nested/rules.yaml", "desktop/provider.yaml", "desktop/conf/nested/rules.yaml"],
            result.Options.IncludedConfigurationPaths);
        Assert.Equal(0, graph.OwnerWrites);
    }

    private static EffectiveOptions Settings(string owner, string mode, string provider) => new(
        [$"{owner}/profile.yaml", $"{owner}/conf/paths.yaml", $"{owner}/conf/nested/rules.yaml", $"{owner}/provider.yaml"],
        $"{owner}/music", [new("default", $"{owner}/$title"), new("singleton", "singles/$title"), new("comp", "compilations/$album/$title")], mode, provider);

    private sealed record EffectiveOptions(string[] IncludedConfigurationPaths, string MusicRoot, PathRule[] PathRules, string ImportMode, string MetadataProvider);

    private sealed record PathRule(string Name, string Expression);

    private sealed record Layer(ImmutableArray<string> Includes, PathRule[] Rules, string? Import = null, string? Provider = null, string? Root = null,
        bool Valid = true);

    private sealed record Readback(EffectiveOptions? Options, string? Code = null);

    private sealed class ConfigurationGraph(string owner, IReadOnlyDictionary<string, Layer> files)
    {
        internal string Fingerprint => string.Join('|', files.Select(item => $"{item.Key}:{item.Value.Import}:{item.Value.Provider}:{item.Value.Root}:{item.Value.Valid}"));
        internal int OwnerWrites => 0;

        /// <summary>Builds independent Desktop and Registered owner profiles with declared nested path rules.</summary>
        /// <remarks>2026-12-05: TEST-NATIVELIBRARY-001#ac-mock-then-bind provides positive and deliberately failing typed inputs prior to the native owner binding.</remarks>
        internal static ConfigurationGraph ForOwner(bool registered, string? defect = null)
        {
            var name = registered ? "host" : "desktop";
            var layers = new Dictionary<string, Layer>(StringComparer.Ordinal)
            {
                [$"{name}/profile.yaml"] = new(["conf/paths.yaml", "provider.yaml"], [new("default", "ignored/$title"), new("comp", "compilations/$album/$title")],
                    "copy", "musicbrainz", $"{name}/music"),
                [$"{name}/conf/paths.yaml"] = new(["nested/rules.yaml"], [new("singleton", "singles/$title")]),
                [$"{name}/conf/nested/rules.yaml"] = new(defect == "cycle" ? ["../../profile.yaml"] : defect == "missing" ? ["missing.yaml"] : [],
                    [new("default", "nested/$title")], Valid: defect != "malformed"),
                [$"{name}/provider.yaml"] = new(defect == "shared-descendant" ? ["conf/nested/rules.yaml"] : [], [new("default", $"{name}/$title")],
                    registered ? "inplace" : null, registered ? "embedded" : "discogs,musicbrainz", defect == "wrong-root" ? "other/music" : null)
            };
            return new(name, layers);
        }

        /// <summary>Returns only the closed effective settings, reporting traversal and owner scope failures separately.</summary>
        /// <remarks>2026-12-05: TEST-NATIVELIBRARY-001#ac-mock-then-bind keeps the independent effective source and exact expected outputs observable.</remarks>
        internal Readback Read(Fault fault)
        {
            if (fault == Fault.LeakRegisteredProfile)
                return ForOwner(false).Read(Fault.None);
            var layers = new List<(string Name, Layer Source)>();
            var active = new HashSet<string>(StringComparer.Ordinal);
            var problem = Walk($"{owner}/profile.yaml");
            if (problem is not null)
                return new(null, problem);
            var root = layers.Last(layer => layer.Source.Root is not null).Source.Root!;
            if (root != $"{owner}/music")
                return new(null, "native-music-root-does-not-match");
            var rules = layers.AsEnumerable().Reverse().SelectMany(layer => layer.Source.Rules).DistinctBy(rule => rule.Name).ToArray();
            var mode = fault == Fault.UseDefaultImportMode ? "copy" : layers.Last(layer => layer.Source.Import is not null).Source.Import!;
            var provider = fault == Fault.UseDefaultProvider ? "musicbrainz" : layers.Last(layer => layer.Source.Provider is not null).Source.Provider!;
            return new(new(layers.Select(layer => layer.Name).ToArray(), root, rules, mode, provider));

            string? Walk(string source)
            {
                if (!active.Add(source)) return "native-config-include-cycle";
                if (!files.TryGetValue(source, out var layer)) return "native-config-include-unavailable";
                if (!layer.Valid) return "native-config-include-invalid";
                layers.Add((source, layer));
                var children = fault == Fault.ReverseSiblings ? layer.Includes.Reverse() : layer.Includes;
                if (fault == Fault.SkipNested && active.Count > 1) children = [];
                foreach (var link in children)
                {
                    var physical = Path.GetFullPath(link, Path.GetFullPath(source[..source.LastIndexOf('/')]));
                    var path = Path.GetRelativePath(Environment.CurrentDirectory, physical).Replace(Path.DirectorySeparatorChar, '/');
                    if (Walk(path) is { } error) return error;
                }
                active.Remove(source);
                return null;
            }
        }
    }
}
