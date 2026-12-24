using System.Security.Cryptography;
using System.Text.Json;
using BeetsMan.Host.Contracts.V1;
using static BeetsMan.Native.NativeLibraryWorker;

namespace BeetsMan.Native;

/// <summary>Evaluates a catalog-only amendment with the selected profile's stock beets settings.</summary>
/// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-effective-config binds the visible settings and destination to the actual owning write.</remarks>
internal sealed class NativeConfiguredItemPlanner(PythonRuntime python, nint api, NativeCatalogProjection projection,
    NativeLibraryLocations locations, NativeEffectiveOptions configured)
{
    private static readonly StringComparer PathComparison = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal NativeWorkerReply Preview(NativeConfiguredItemWrite request, CancellationToken token)
    {
        using var snapshot = new CatalogSnapshot(python, locations.CatalogPath, token);
        var library = Open(python, api, snapshot.Path, locations.MusicRoot);
        try
        {
            if (request.NativeKey <= 0)
                return Reject(NativeWorkerStatus.Invalid, "native-configured-item-invalid");
            var model = python.Method(library, "get_item", python.Int(request.NativeKey));
            return model == python.Attr(python.Import("builtins"), "None") ? Reject(NativeWorkerStatus.Conflict, "native-configured-item-unavailable") :
                Observe(library, model, request);
        }
        finally { python.Method(library, "_close"); }
    }

    internal NativeWorkerReply? VerifyWrite(nint library, nint item, NativeEntityRecord accepted, NativeConfiguredItemPolicy policy)
    {
        var observed = Observe(library, item, new(accepted.NativeKey, accepted.Title, policy.DefaultPathOverride, policy.ImportModeOverride));
        if (observed is not { Status: NativeWorkerStatus.Success, ConfiguredItem: { } plan })
            return observed;
        return plan.Policy == policy && accepted.NativeKey == plan.Before.NativeKey &&
            string.Equals(accepted.IdentityDigest, plan.Before.IdentityDigest, StringComparison.Ordinal) &&
            NativeCatalogMutation.MatchesAccepted(accepted, plan.Proposed, includeNativeTimestamps: true) &&
            accepted.Fields.SequenceEqual(plan.Proposed.Fields) ? null : Reject(NativeWorkerStatus.Stale, "native-configured-item-plan-changed");
    }

    private NativeWorkerReply Observe(nint library, nint item, NativeConfiguredItemWrite request)
    {
        if (!PathComparison.Equals(configured.MusicRoot, locations.MusicRoot))
            return Reject(NativeWorkerStatus.Conflict, "native-configured-music-root-changed");
        if (!CanUse(request))
            return Reject(NativeWorkerStatus.Invalid, "native-configured-item-options-invalid");
        var before = projection.Project(item, NativeEntityKind.Item);
        if (before.NativeKey != request.NativeKey || !NativeReplicaMedia.IsSafeRelativePath(before.RelativeAudioPath))
            return Reject(NativeWorkerStatus.Conflict, "native-configured-item-owner-changed");

        var options = EffectiveOptions(request);
        var copy = python.Method(item, "copy");
        python.Method(copy, "__setitem__", python.Str("title"), python.Str(request.Title));
        var arguments = new Dictionary<string, nint>(StringComparer.Ordinal) { ["relative_to_libdir"] = python.Bool(true) };
        if (request.DefaultPathOverride is { } path)
            arguments["path_formats"] = WithDefaultPath(library, path);
        var destination = python.Call(python.Attr(copy, "destination"), [], arguments);
        var relative = python.Text(python.Method(python.Import("os"), "fsdecode", destination)).Replace(Path.DirectorySeparatorChar, '/');
        if (!NativeReplicaMedia.IsSafeRelativePath(relative))
            return Reject(NativeWorkerStatus.Conflict, "native-configured-item-path-invalid");
        if (!PathComparison.Equals(before.RelativeAudioPath, relative) &&
            !HasNoLocalMedia(before.RelativeAudioPath!, relative))
            return Reject(NativeWorkerStatus.Conflict, "native-configured-item-path-has-media");

        python.Method(copy, "__setitem__", python.Str("path"), projection.PathValue(relative));
        // Stock tag edits reset mtime with an integer. The owning SQLite column returns a real value.
        python.Method(copy, "__setitem__", python.Str("mtime"), python.Float(python.Decimal(python.Get(copy, "mtime"))));
        var proposed = projection.Project(copy, NativeEntityKind.Item);
        var observedDigest = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(configured, NativeWorkerJson.Default.NativeEffectiveOptions)));
        var policy = new NativeConfiguredItemPolicy(observedDigest, request.DefaultPathOverride, request.ImportModeOverride);
        return new NativeWorkerReply(NativeWorkerStatus.Success,
            ConfiguredItem: new(before, proposed, options, policy));
    }

    private NativeEffectiveOptions EffectiveOptions(NativeConfiguredItemWrite request) => configured with
    {
        ImportMode = request.ImportModeOverride ?? configured.ImportMode,
        PathRules = request.DefaultPathOverride is { } path
            ? [.. configured.PathRules.Select(rule => rule.Name == "default" ? new NativePathRule(rule.Name, path) : rule)]
            : configured.PathRules
    };

    private nint WithDefaultPath(nint library, string path)
    {
        var list = python.Attr(python.Import("builtins"), "list");
        var formats = python.Call(list, []);
        foreach (var rule in python.Rows(python.Attr(library, "path_formats")))
        {
            var name = python.Text(python.Method(rule, "__getitem__", python.Int(0)));
            if (string.Equals(name, "default", StringComparison.Ordinal))
            {
                var replacement = python.Call(list, []);
                python.Method(replacement, "append", python.Str(name));
                python.Method(replacement, "append", python.Str(path));
                python.Method(formats, "append", replacement);
            }
            else
                python.Method(formats, "append", rule);
        }
        return formats;
    }

    /// <summary>Checks both physically resolved destination paths without evaluating any configuration or opening their media.</summary>
    internal bool HasNoLocalMedia(string before, string accepted) => IsUnoccupied(before) && IsUnoccupied(accepted);

    private bool IsUnoccupied(string relative)
    {
        var parent = locations.MusicRoot;
        if ((File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0)
            return false;
        var segments = relative.Split('/');
        for (var index = 0; index < segments.Length; index++)
        {
            parent = Path.Combine(parent, segments[index]);
            try
            {
                var attributes = File.GetAttributes(parent);
                if (index == segments.Length - 1 || (attributes & FileAttributes.ReparsePoint) != 0 || (attributes & FileAttributes.Directory) == 0)
                    return false;
            }
            catch (FileNotFoundException) { return true; }
            catch (DirectoryNotFoundException) { return true; }
        }
        return false;
    }

    private static bool CanUse(NativeConfiguredItemWrite request) => !string.IsNullOrWhiteSpace(request.Title) &&
        !request.Title.Any(char.IsControl) &&
        (request.DefaultPathOverride is null || !string.IsNullOrWhiteSpace(request.DefaultPathOverride) &&
            !request.DefaultPathOverride.Any(char.IsControl)) &&
        request.ImportModeOverride is null or "copy" or "inplace";
}
