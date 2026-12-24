namespace BeetsMan.Native;

/// <summary>Identifies an installed CPython shared library, standard library, and package search roots.</summary>
/// <remarks>2026-12-05: TR-NATIVELIBRARY-ARCH-001#ac-contract resolves CPython in the worker without invoking a Python executable or accepting ambient startup scripts.</remarks>
internal sealed record NativeRuntimePaths(string Library, string Home, string[] Packages)
{
    private static readonly int[] SupportedMinors = [14, 13, 12, 11, 10];

    /// <summary>Resolves the configured installation or a platform-standard CPython installation.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-native-readonly-open reports unavailable when a safe installed native runtime cannot be resolved.</remarks>
    internal static NativeRuntimePaths? Resolve()
    {
        var selectedLibrary = Environment.GetEnvironmentVariable("BEETSMAN_NATIVE_PYTHON_LIBRARY");
        var selectedHome = Environment.GetEnvironmentVariable("BEETSMAN_NATIVE_PYTHON_HOME");
        var selectedPackages = Environment.GetEnvironmentVariable("BEETSMAN_NATIVE_PYTHON_SITE");
        if (!string.IsNullOrWhiteSpace(selectedLibrary))
        {
            return Validate(selectedLibrary, selectedHome, selectedPackages);
        }

        foreach (var minor in SupportedMinors)
        {
            foreach (var prefix in StandardPrefixes(minor))
            {
                var names = OperatingSystem.IsWindows()
                    ? new[] { Path.Combine(prefix, $"python3{minor}.dll") }
                    : new[]
                    {
                        Path.Combine(prefix, "lib", $"libpython3.{minor}.so.1.0"),
                        Path.Combine(prefix, "lib", $"libpython3.{minor}.so"),
                        Path.Combine(prefix, "lib", "x86_64-linux-gnu", $"libpython3.{minor}.so.1.0"),
                        Path.Combine(prefix, "lib", "aarch64-linux-gnu", $"libpython3.{minor}.so.1.0")
                    };
                foreach (var name in names)
                {
                    var runtime = Validate(name, selectedHome ?? prefix, selectedPackages);
                    if (runtime is not null) return runtime;
                }
            }
        }

        return null;
    }

    private static string[] StandardPrefixes(int minor)
    {
        if (OperatingSystem.IsLinux()) return ["/usr", "/usr/local"];
        if (!OperatingSystem.IsWindows()) return [];
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var installed = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        return [Path.Combine(local, "Programs", "Python", $"Python3{minor}"), Path.Combine(installed, $"Python3{minor}")];
    }

    /// <summary>Verifies that startup only uses a complete, supported shared installation and explicit package roots.</summary>
    /// <remarks>2026-12-05: TR-NATIVELIBRARY-ARCH-001#ac-contract keeps CPython startup away from arbitrary working-directory modules.</remarks>
    private static NativeRuntimePaths? Validate(string library, string? selectedHome, string? selectedPackages)
    {
        if (!Path.IsPathFullyQualified(library) || !File.Exists(library)) return null;
        var name = Path.GetFileName(library);
        var minor = Array.Find(SupportedMinors, value => OperatingSystem.IsWindows()
            ? string.Equals(name, $"python3{value}.dll", StringComparison.OrdinalIgnoreCase)
            : string.Equals(name, $"libpython3.{value}.so.1.0", StringComparison.Ordinal) ||
                string.Equals(name, $"libpython3.{value}.so", StringComparison.Ordinal));
        if (minor == 0) return null;
        var directory = Path.GetDirectoryName(library)!;
        var home = selectedHome ?? (OperatingSystem.IsWindows() ? directory : Directory.GetParent(directory)?.FullName);
        if (string.IsNullOrWhiteSpace(home) || !Path.IsPathFullyQualified(home)) return null;
        var standardLibrary = OperatingSystem.IsWindows()
            ? Path.Combine(home, "Lib")
            : Path.Combine(home, "lib", $"python3.{minor}");
        if (!File.Exists(Path.Combine(standardLibrary, "encodings", "__init__.py"))) return null;

        var paths = string.IsNullOrWhiteSpace(selectedPackages)
            ? new[] { Path.Combine(standardLibrary, "site-packages"), Path.Combine(standardLibrary, "dist-packages"),
                Path.Combine(home, "lib", "python3", "dist-packages") }.Where(Directory.Exists).ToArray()
            : selectedPackages.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (paths.Length == 0 || paths.Any(path => !Path.IsPathFullyQualified(path) || !Directory.Exists(path))) return null;
        return new(Path.GetFullPath(library), Path.GetFullPath(home), paths.Select(Path.GetFullPath).ToArray());
    }
}
