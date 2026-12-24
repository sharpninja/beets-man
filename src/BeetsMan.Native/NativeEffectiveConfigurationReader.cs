using System.Security.Cryptography;
using System.Text;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Native;

/// <summary>Resolves the selected beets configuration into the closed options shared by native role owners.</summary>
/// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-effective-config uses the installed Confuse parser and source precedence without exporting unrelated values.</remarks>
internal sealed class NativeEffectiveConfigurationReader(PythonRuntime python)
{
    private static readonly StringComparer PathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    private static readonly string[] ImportModes = ["move", "copy", "link", "hardlink", "reflink"];
    private static readonly string[] ProviderPlugins = ["beatport", "deezer", "discogs", "musicbrainz", "spotify"];

    /// <summary>Applies pinned stock defaults and the selected profile's own includes in their declared order.</summary>
    /// <remarks>2026-12-05: TR-NATIVELIBRARY-ARCH-001#ac-contract rejects an unusable source or wrong configured music root before opening the catalog.
    /// 2026-12-13: FR-NATIVELIBRARY-001#ac-effective-config can retain exact source bytes for reviewed native operations without changing ordinary catalog-path checks.</remarks>
    internal (NativeEffectiveOptions Options, string? Fingerprint) Read(nint beets, NativeLibraryLocations locations,
        bool verifyRepair, CancellationToken token, bool collectFingerprint = false)
    {
        var config = python.Attr(beets, "config");
        python.Method(config, "read", python.Bool(false), python.Bool(true));
        using var fingerprint = verifyRepair || collectFingerprint ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
        var (paths, catalogDeclared) = LoadSources(config, locations.ConfigurationPath, fingerprint, token);
        if (verifyRepair && catalogDeclared)
            VerifyConfiguredCatalog(config, locations.CatalogPath);

        var directory = python.Text(python.Method(python.Get(config, "directory"), "as_filename"));
        if (!Path.IsPathFullyQualified(directory))
            throw new NativeCatalogUnavailableException("native-config-music-root-unavailable");
        var musicRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        if (!PathComparer.Equals(musicRoot, locations.MusicRoot))
            throw new NativeCatalogUnavailableException("native-music-root-does-not-match");

        var rules = python.Get(config, "paths");
        var pathRules = python.Rows(python.Method(rules, "keys")).Select(key =>
        {
            var name = python.Text(key);
            return new NativePathRule(name, python.Text(python.Method(python.Get(rules, name), "as_str")));
        }).ToArray();
        var import = python.Get(config, "import");
        var mode = ImportModes.FirstOrDefault(name => python.Truth(python.Get(import, name))) ?? "inplace";
        if (mode == "reflink" && string.Equals(python.Text(python.Method(python.Get(import, mode), "get")), "auto", StringComparison.Ordinal))
            mode = "reflink-auto";
        return (new(paths, musicRoot, pathRules, mode, Provider(config, import)),
            fingerprint is null ? null : Convert.ToHexString(fingerprint.GetHashAndReset()));
    }

    private void VerifyConfiguredCatalog(nint config, string selected)
    {
        var configured = python.Text(python.Method(python.Get(config, "library"), "as_filename"));
        if (!Path.IsPathFullyQualified(configured) || !PathComparer.Equals(Path.GetFullPath(configured), selected))
            throw new NativeCatalogUnavailableException("native-config-catalog-does-not-match");
    }

    /// <summary>Preserves each declared inclusion and reads any underlying file only once per closed worker operation.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-effective-config supports nested and repeated includes without ambient settings or accepting recursive aliases.
    /// 2026-12-13: FR-NATIVELIBRARY-001#ac-inspection identifies the stock parser's exact unavailable or invalid declared configuration source.</remarks>
    private (string[] Paths, bool CatalogDeclared) LoadSources(nint config, string configurationPath,
        IncrementalHash? fingerprint, CancellationToken token)
    {
        var rootView = python.Attr(python.Import("confuse.core"), "RootView");
        var configSource = python.Attr(python.Import("confuse.sources"), "ConfigSource");
        var yaml = python.Attr(python.Import("confuse.yaml_util"), "load_yaml_string");
        var realPath = python.Attr(python.Import("os.path"), "realpath");
        var loader = python.Attr(config, "loader");
        var builtins = python.Import("builtins");
        var dictionary = python.Attr(builtins, "dict");
        var list = python.Attr(builtins, "list");
        var isInstance = python.Attr(builtins, "isinstance");
        var none = python.Attr(builtins, "None");
        var pending = new Stack<SourceWork>();
        var active = new HashSet<string>(PathComparer);
        var parsed = new Dictionary<string, nint>(PathComparer);
        var byteDigests = fingerprint is not null ? new Dictionary<string, byte[]>(PathComparer) : null;
        var catalogDeclared = false;
        var precedence = new List<string>();
        pending.Push(new(configurationPath, false));

        while (pending.TryPop(out var work))
        {
            token.ThrowIfCancellationRequested();
            if (work.Leave)
            {
                active.Remove(work.Path);
                continue;
            }
            var root = precedence.Count == 0;
            var unavailable = root ? "native-config-unavailable" : "native-config-include-unavailable";
            var invalid = root ? "native-config-invalid" : "native-config-include-invalid";
            var declared = Path.GetFullPath(work.Path);
            var identity = ResolveFile(realPath, declared, unavailable);
            if (!active.Add(identity))
                throw new NativeCatalogUnavailableException("native-config-include-cycle", declared);
            if (!parsed.TryGetValue(identity, out var values))
            {
                var bytes = ReadBytes(identity, declared, unavailable);
                byteDigests?.Add(identity, SHA256.HashData(bytes));
                try
                {
                    values = python.Call(yaml, [python.WriteBytes(bytes), python.Str(declared), loader]);
                    if (values == none)
                        values = python.Call(dictionary, []);
                    if (!python.Truth(python.Call(isInstance, [values, dictionary])))
                        throw new NativeCatalogUnavailableException(invalid, declared);
                }
                catch (InvalidOperationException) { throw new NativeCatalogUnavailableException(invalid, declared); }
                parsed.Add(identity, values);
            }
            var source = python.Call(configSource, [values, python.Str(declared), python.Bool(false), python.Bool(true)]);
            python.Method(config, "set", source);
            precedence.Add(declared);
            pending.Push(new(identity, true));
            var onlySource = python.Call(list, []);
            python.Method(onlySource, "append", source);
            var sourceView = python.Call(rootView, [onlySource]);
            if (fingerprint is not null)
            {
                fingerprint.AppendData(Encoding.UTF8.GetBytes(declared));
                fingerprint.AppendData("\0"u8);
                fingerprint.AppendData(Encoding.UTF8.GetBytes(identity));
                fingerprint.AppendData("\0"u8);
                fingerprint.AppendData(byteDigests![identity]);
                catalogDeclared |= python.Truth(python.Method(python.Get(sourceView, "library"), "exists"));
            }
            var include = python.Get(sourceView, "include");
            if (!python.Truth(python.Method(include, "exists")))
                continue;
            try
            {
                // Each include is resolved by Confuse against the declaring source rather than the merged view.
                foreach (var link in python.Rows(python.Method(include, "sequence"))
                    .Select(view =>
                    {
                        if (string.IsNullOrWhiteSpace(python.Text(python.Method(view, "as_str"))))
                            throw new NativeCatalogUnavailableException("native-config-include-invalid", declared);
                        return python.Text(python.Method(view, "as_filename"));
                    }).Reverse())
                    pending.Push(new(link, false));
            }
            catch (InvalidOperationException) { throw new NativeCatalogUnavailableException("native-config-include-invalid", declared); }
        }
        return (precedence.ToArray(), catalogDeclared);
    }

    /// <summary>Resolves the physical source identity for cycle detection, retaining the declared base separately.</summary>
    /// <remarks>2026-12-05: TR-NATIVELIBRARY-ARCH-001#ac-contract rejects redirected cycles and unreadable targets without loading other owner configuration.</remarks>
    private string ResolveFile(nint realPath, string declared, string error)
    {
        try
        {
            if (!File.Exists(declared))
                throw new NativeCatalogUnavailableException(error, declared);
            return python.Text(python.Call(realPath, [python.Str(declared)], new Dictionary<string, nint>(StringComparer.Ordinal)
                { ["strict"] = python.Bool(true) }));
        }
        catch (InvalidOperationException) { throw new NativeCatalogUnavailableException(error, declared); }
    }

    /// <summary>Reads a source once, passing the same bytes to the stock parser.</summary>
    /// <remarks>2026-12-05: TR-NATIVELIBRARY-ARCH-001#ac-contract keeps duplicate includes on the same loaded source instead of rereading changed data.</remarks>
    private static byte[] ReadBytes(string source, string declared, string error)
    {
        try { return File.ReadAllBytes(source); }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            throw new NativeCatalogUnavailableException(error, declared);
        }
    }

    /// <summary>Projects only the configured supported provider identities without opening plugin or network clients.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-effective-config keeps raw plugin settings and credentials private.</remarks>
    private string Provider(nint config, nint import)
    {
        if (!python.Truth(python.Get(import, "autotag")))
            return "embedded";
        var configured = python.Get(config, "plugins");
        var plugins = python.Rows(python.Method(configured, "as_str_seq")).Select(python.Text)
            .Where(plugin => ProviderPlugins.Contains(plugin, StringComparer.Ordinal)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        return plugins.Length == 0 ? "unavailable" : string.Join(',', plugins);
    }

    private sealed record SourceWork(string Path, bool Leave);
}
