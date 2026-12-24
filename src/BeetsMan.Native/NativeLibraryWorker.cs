using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Native;

/// <summary>Handles one typed native beets operation in a dedicated desktop or host process.</summary>
/// <remarks>2026-12-05: TR-NATIVELIBRARY-ARCH-001#ac-contract binds stock beets 2.14.1 to an isolated worker and reports typed availability.</remarks>
public static class NativeLibraryWorker
{
    private const string SupportedVersion = "2.14.1";

    /// <summary>Reads one request, executes it through the installed Library API, and returns one typed reply.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-native-readonly-open uses an immutable request and finalizes CPython before returning the result.</remarks>
    /// <param name="input">The private input channel closed after the request.</param>
    /// <param name="output">The private output channel for the reply.</param>
    /// <param name="token">Cancellation for managed waits. The caller may stop an isolated worker in a blocking native call.</param>
    /// <returns>The worker process exit code. Domain failures are encoded in the reply.</returns>
    public static async Task<int> RunAsync(Stream input, Stream output, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);
        NativeWorkerReply reply;
        try
        {
            var request = await JsonSerializer.DeserializeAsync(input, NativeWorkerJson.Default.NativeWorkerRequest, token).ConfigureAwait(false);
            reply = request is null ? Reject(NativeWorkerStatus.Invalid, "native-request-required") : Execute(request, token);
        }
        catch (JsonException)
        {
            reply = Reject(NativeWorkerStatus.Invalid, "native-request-malformed");
        }
        await JsonSerializer.SerializeAsync(output, reply, NativeWorkerJson.Default.NativeWorkerReply, token).ConfigureAwait(false);
        return 0;
    }

    /// <summary>Keeps all CPython object ownership on the synchronous worker thread.</summary>
    /// <remarks>2026-12-05: TR-NATIVELIBRARY-ARCH-001#ac-contract uses the exact supported installed distribution and a separate owner operation.</remarks>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query routes a read-only stock query against the selected native catalog snapshot.</remarks>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-inspection, ac-import-retag and ac-organize-remove bind the exact runtime resource, configuration and group operation.</remarks>
    private static NativeWorkerReply Execute(NativeWorkerRequest request, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Enum.IsDefined(request.Operation) || !TryLocations(request.Locations, out var locations))
            return Reject(NativeWorkerStatus.Invalid, "native-request-scope-invalid");
        if (request.VerifyConfigurationRepair && request.Operation != NativeWorkerOperation.Inspect)
            return Reject(NativeWorkerStatus.Invalid, "native-configuration-repair-inspection-required");
        var provision = request.Operation is NativeWorkerOperation.ProvisionReplicaBaseline or NativeWorkerOperation.ReadReplicaBaseline;
        var previewConfiguredItem = request.Operation == NativeWorkerOperation.PreviewConfiguredItemWrite;
        var query = request.Operation == NativeWorkerOperation.Query;
        var import = request.Operation is NativeWorkerOperation.PreviewImportGroup or NativeWorkerOperation.ApplyImportGroup or
            NativeWorkerOperation.ReadImportGroupOutcome;
        var maintenance = request.Operation is NativeWorkerOperation.PreviewMaintenancePaths or NativeWorkerOperation.ApplyMaintenance or
            NativeWorkerOperation.ReadMaintenanceOutcome;
        if (!provision && request.Baseline is not null)
            return Reject(NativeWorkerStatus.Invalid, "native-baseline-approval-unexpected");
        if ((request.Operation == NativeWorkerOperation.Inspect || previewConfiguredItem || query || import || maintenance) &&
            request.Approval is not null)
            return Reject(NativeWorkerStatus.Invalid, "native-inspection-approval-unexpected");
        if (previewConfiguredItem != (request.ConfiguredItem is not null))
            return Reject(NativeWorkerStatus.Invalid, "native-configured-item-preview-required");
        if (query != (request.Query is not null))
            return Reject(NativeWorkerStatus.Invalid, "native-query-payload-invalid");
        if (import != (request.ImportGroup is not null))
            return Reject(NativeWorkerStatus.Invalid, "native-import-payload-invalid");
        if (maintenance != (request.Maintenance is not null))
            return Reject(NativeWorkerStatus.Invalid, "native-maintenance-payload-invalid");
        var unavailable = "native-python-unavailable";
        string? runtimeSubject = null;
        try
        {
            if (provision && (request.Approval is not null || request.Baseline is not { } baseline || !NativeReplicaBaselineWorker.Valid(baseline, locations)))
                return Reject(NativeWorkerStatus.Invalid, "native-baseline-approval-invalid");
            if (!File.Exists(locations.ConfigurationPath))
                return new(NativeWorkerStatus.Unavailable, "native-config-unavailable", DiagnosticSubject: locations.ConfigurationPath);
            if (!provision && !File.Exists(locations.CatalogPath))
                return new(NativeWorkerStatus.Unavailable, "native-catalog-unavailable", DiagnosticSubject: locations.CatalogPath);
            var runtimePaths = NativeRuntimePaths.Resolve();
            if (runtimePaths is null)
                return Reject(NativeWorkerStatus.Unavailable, "native-python-unavailable");
            using var python = new PythonRuntime(runtimePaths);
            unavailable = "native-beets-installation-unavailable";
            var metadata = python.Import("importlib.metadata");
            var distribution = python.Text(python.Method(metadata, "version", python.Str("beets")));
            if (!string.Equals(distribution, SupportedVersion, StringComparison.Ordinal))
                return Reject(NativeWorkerStatus.Unsupported, "native-beets-version-unsupported");
            var beets = python.Import("beets");
            var moduleVersion = python.Text(python.Attr(beets, "__version__"));
            if (!string.Equals(distribution, moduleVersion, StringComparison.Ordinal))
                return Reject(NativeWorkerStatus.Unsupported, "native-beets-module-version-mismatch");
            var version = python.Text(python.Method(python.Import("platform"), "python_version"));
            var projection = new NativeCatalogProjection(python, locations.MusicRoot);
            unavailable = "native-effective-config-unavailable";
            var (options, configurationFingerprint) = new NativeEffectiveConfigurationReader(python)
                .Read(beets, locations, request.VerifyConfigurationRepair, token, collectFingerprint: import || maintenance);
            unavailable = "native-library-api-unavailable";
            var api = python.Import("beets.library");
            if (request.Operation == NativeWorkerOperation.Inspect)
                runtimeSubject = RuntimeSubject(python, api, runtimePaths);
            if (provision)
                return new NativeReplicaBaselineWorker(python, api, projection).Execute(request.Operation, request.Baseline!, token);
            if (query)
                return NativeCatalogQueryReader.Execute(python, api, projection, locations, request.Query!, token);
            if (import)
                return NativeGuidedImportWorker.Execute(python, api, projection, locations, options, configurationFingerprint,
                    request.Operation, request.ImportGroup!, token);
            if (maintenance)
                return configurationFingerprint is { } fingerprint
                    ? new NativeMaintenanceWorker(python, api, projection, locations, options, fingerprint)
                        .Execute(request.Operation, request.Maintenance, token)
                    : Reject(NativeWorkerStatus.Unavailable, "native-maintenance-configuration-unavailable");
            var configurations = new NativeConfiguredItemPlanner(python, api, projection, locations, options);
            if (previewConfiguredItem)
                return configurations.Preview(request.ConfiguredItem!, token);
            return request.Operation == NativeWorkerOperation.Inspect
                ? Inspect(python, api, projection, locations, options, version, configurationFingerprint, token)
                : new NativeCatalogMutation(python, api, projection, locations, configurations).Execute(request, token);
        }
        catch (NativeCatalogUnavailableException error)
        {
            var status = error.Code == "native-music-root-does-not-match" ? NativeWorkerStatus.Invalid : NativeWorkerStatus.Unavailable;
            return new(status, error.Code, DiagnosticSubject: error.Subject);
        }
        catch (Exception error) when (error is ArgumentException or FormatException or OverflowException)
        {
            return Reject(NativeWorkerStatus.Invalid, "native-input-invalid");
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return Reject(NativeWorkerStatus.Unavailable, "native-python-incompatible");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            return request.Operation switch
            {
                NativeWorkerOperation.Apply => Reject(NativeWorkerStatus.Pending, "native-apply-requires-readback"),
                NativeWorkerOperation.ProvisionReplicaBaseline => Reject(NativeWorkerStatus.Pending, "native-baseline-requires-readback"),
                NativeWorkerOperation.ApplyImportGroup => Reject(NativeWorkerStatus.Pending, "native-import-requires-readback"),
                NativeWorkerOperation.ApplyMaintenance => Reject(NativeWorkerStatus.Pending, "native-maintenance-requires-readback"),
                _ => new(NativeWorkerStatus.Unavailable, unavailable, DiagnosticSubject: runtimeSubject)
            };
        }
    }

    /// <summary>Identifies the installed module responsible for a scoped runtime failure.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-inspection exposes the selected installed resource for an actionable retry.</remarks>
    private static string? RuntimeSubject(PythonRuntime python, nint api, NativeRuntimePaths runtime)
    {
        var path = python.Text(python.Attr(api, "__file__"));
        return Path.IsPathFullyQualified(path) && runtime.Packages.Any(root => ContainsRuntimeSubject(root, path)) ? path : null;

        static bool ContainsRuntimeSubject(string root, string path)
        {
            var relative = Path.GetRelativePath(root, path);
            return !Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
        }
    }

    /// <summary>Reads the existing catalog and determines whether stock initialization requires any schema migration.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-native-readonly-open keeps compatibility initialization on a consistent temporary copy.</remarks>
    private static NativeWorkerReply Inspect(PythonRuntime python, nint api, NativeCatalogProjection projection,
        NativeLibraryLocations locations, NativeEffectiveOptions options, string pythonVersion, string? configurationFingerprint,
        CancellationToken token)
    {
        using var snapshot = new CatalogSnapshot(python, locations.CatalogPath, token);
        var library = Open(python, api, snapshot.Path, locations.MusicRoot);
        NativeEntityRecord[] albums;
        NativeEntityRecord[] items;
        try
        {
            albums = projection.Read(library, NativeEntityKind.Album, token).OrderBy(record => record.NativeKey).ToArray();
            items = projection.Read(library, NativeEntityKind.Item, token).OrderBy(record => record.NativeKey).ToArray();
        }
        finally { python.Method(library, "_close"); }
        var writeCompatible = snapshot.WasCompatible();
        var capabilityInput = $"beetsman-native-cap-v1\n{SupportedVersion}\n{pythonVersion}\n{writeCompatible}";
        var digest = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(capabilityInput)));
        var capabilities = new NativeAdapterCapabilities(SupportedVersion, pythonVersion, digest, true, writeCompatible);
        return new NativeWorkerReply(NativeWorkerStatus.Success,
            Inspection: new NativeCatalogInspection(capabilities, options, albums, items, configurationFingerprint));
    }

    /// <summary>Opens one scoped stock Library object.</summary>
    internal static nint Open(PythonRuntime python, nint api, string catalogPath, string root) =>
        python.Call(python.Attr(api, "Library"), [python.Str(catalogPath)],
            new Dictionary<string, nint>(StringComparer.Ordinal) { ["directory"] = python.Str(root) });

    /// <summary>Builds a typed domain reply without disclosing raw diagnostic values.</summary>
    internal static NativeWorkerReply Reject(NativeWorkerStatus status, string code) => new(status, code);

    private static bool TryLocations(NativeLibraryLocations? input, out NativeLibraryLocations locations)
    {
        locations = null!;
        if (input is null || !Qualified(input.ConfigurationPath) || !Qualified(input.CatalogPath) || !Qualified(input.MusicRoot))
            return false;
        try
        {
            locations = new NativeLibraryLocations(Path.GetFullPath(input.ConfigurationPath), Path.GetFullPath(input.CatalogPath),
                Path.TrimEndingDirectorySeparator(Path.GetFullPath(input.MusicRoot)));
            return true;
        }
        catch (ArgumentException) { return false; }
    }

    private static bool Qualified(string? value) => !string.IsNullOrWhiteSpace(value) && Path.IsPathFullyQualified(value);
}
