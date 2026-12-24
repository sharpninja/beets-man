using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Native;

/// <summary>Starts a dedicated process for each scoped beets Library API operation.</summary>
/// <remarks>2026-12-05: TR-NATIVELIBRARY-ARCH-001#ac-contract isolates CPython and beets globals from the desktop and host.</remarks>
public sealed class NativeLibraryProcessClient : INativeLibraryWorker
{
    /// <summary>Identifies the private typed entry point in the desktop and host binaries.</summary>
    public const string WorkerArgument = "--beets-native-worker";

    private readonly Func<ProcessStartInfo?> createStartInfo;

    /// <summary>Starts the native worker entry point in the owning application.</summary>
    public NativeLibraryProcessClient() : this(CreateStartInfo) { }

    internal NativeLibraryProcessClient(Func<ProcessStartInfo?> createStartInfo) => this.createStartInfo = createStartInfo;

    /// <inheritdoc />
    public async Task<NativeWorkerReply> ExecuteAsync(NativeWorkerRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();
        if (createStartInfo() is not { } start)
            return Failure(request, "native-worker-executable-unavailable");

        using var process = new Process { StartInfo = start };
        try
        {
            if (!process.Start())
                return Failure(request, "native-worker-start-failed");
        }
        catch (Exception error) when (error is Win32Exception or InvalidOperationException)
        {
            return Failure(request, "native-worker-start-failed");
        }

        try
        {
            // Native tooling can log to stderr while stdout is reserved for the protocol.
            // Drain without retaining diagnostics that could contain private paths or configuration.
            var drain = process.StandardError.BaseStream.CopyToAsync(Stream.Null, cancellationToken);
            await using (var input = process.StandardInput.BaseStream)
            {
                await JsonSerializer.SerializeAsync(input, request, NativeWorkerJson.Default.NativeWorkerRequest, cancellationToken)
                    .ConfigureAwait(false);
            }
            var reply = await JsonSerializer.DeserializeAsync(process.StandardOutput.BaseStream,
                NativeWorkerJson.Default.NativeWorkerReply, cancellationToken).ConfigureAwait(false);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            await drain.ConfigureAwait(false);
            return process.ExitCode == 0 && IsValid(request, reply)
                ? reply!
                : Failure(request, "native-worker-invalid-reply");
        }
        catch (Exception error) when (error is IOException or JsonException or InvalidOperationException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Failure(request, "native-worker-communication-failed");
        }
        finally
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); }
                catch (Exception error) when (error is InvalidOperationException or Win32Exception) { }
            }
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static ProcessStartInfo? CreateStartInfo()
    {
        if (Environment.ProcessPath is not { } executable)
            return null;
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
        {
            if (Assembly.GetEntryAssembly()?.Location is not { Length: > 0 } assembly)
                return null;
            start.ArgumentList.Add(assembly);
        }
        start.ArgumentList.Add(WorkerArgument);
        return start;
    }

    /// <summary>Validates the response shape for the exact request sent to the isolated worker.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-native-query and TR-NATIVELIBRARY-ARCH-001#ac-contract accept the ordered readback only for its requested kind.</remarks>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag and ac-organize-remove require the matching typed group result and operation identity.</remarks>
    private static bool IsValid(NativeWorkerRequest request, NativeWorkerReply? reply)
    {
        if (reply is null || !Enum.IsDefined(reply.Status))
            return false;
        if (reply.Status != NativeWorkerStatus.Success)
            return reply is { Inspection: null, Mutation: null, Baseline: null, ConfiguredItem: null, Query: null, ImportGroup: null, Maintenance: null } &&
                !string.IsNullOrWhiteSpace(reply.Code);
        if (reply.DiagnosticSubject is not null)
            return false;
        if (IsManagementOperation(request.Operation))
            return ValidManagementReply(request, reply);
        if (reply is not { Query: null, ImportGroup: null, Maintenance: null })
            return false;
        return request.Operation switch
        {
            NativeWorkerOperation.Inspect => reply is { Inspection: not null, Mutation: null, Baseline: null, ConfiguredItem: null },
            NativeWorkerOperation.PreviewConfiguredItemWrite =>
                reply is { Inspection: null, Mutation: null, Baseline: null, ConfiguredItem: not null },
            NativeWorkerOperation.Apply or NativeWorkerOperation.ReadOutcome => reply is { Inspection: null, Mutation: not null, Baseline: null, ConfiguredItem: null },
            NativeWorkerOperation.ProvisionReplicaBaseline or NativeWorkerOperation.ReadReplicaBaseline =>
                reply is { Inspection: null, Mutation: null, Baseline: not null, ConfiguredItem: null },
            _ => false
        };
    }

    /// <summary>Identifies operations whose results use the native management message arms.</summary>
    private static bool IsManagementOperation(NativeWorkerOperation operation) => operation is NativeWorkerOperation.Query or
        NativeWorkerOperation.PreviewImportGroup or NativeWorkerOperation.ApplyImportGroup or NativeWorkerOperation.ReadImportGroupOutcome or
        NativeWorkerOperation.PreviewMaintenancePaths or NativeWorkerOperation.ApplyMaintenance or NativeWorkerOperation.ReadMaintenanceOutcome;

    /// <summary>Requires one exclusive reply arm with the proper phase and identity.</summary>
    /// <remarks>2026-12-13: TR-NATIVELIBRARY-ARCH-001#ac-contract keeps a foreign or incomplete response from authorizing a native result.</remarks>
    private static bool ValidManagementReply(NativeWorkerRequest request, NativeWorkerReply reply)
    {
        if (reply is not { Inspection: null, Mutation: null, Baseline: null, ConfiguredItem: null })
            return false;
        return request.Operation switch
        {
            NativeWorkerOperation.Query => reply is { Query: { Matches: not null } query, ImportGroup: null, Maintenance: null } &&
                query.Kind == request.Query?.Kind,
            NativeWorkerOperation.PreviewImportGroup => reply is { Query: null, ImportGroup: { Plan: not null, Readback: null }, Maintenance: null },
            NativeWorkerOperation.ApplyImportGroup or NativeWorkerOperation.ReadImportGroupOutcome =>
                reply is { Query: null, ImportGroup: { Plan: null, Readback: { } imported }, Maintenance: null } &&
                request.ImportGroup?.Approval is { } approval && imported.Key == approval.Intent.Key &&
                string.Equals(imported.Digest, approval.Digest, StringComparison.Ordinal),
            NativeWorkerOperation.PreviewMaintenancePaths => reply is { Query: null, ImportGroup: null, Maintenance.OwningOperationId: null } &&
                reply.Maintenance is not null,
            NativeWorkerOperation.ApplyMaintenance or NativeWorkerOperation.ReadMaintenanceOutcome =>
                reply is { Query: null, ImportGroup: null, Maintenance.OwningOperationId: { } operation } &&
                operation == request.Maintenance?.OperationId,
            _ => false
        };
    }

    /// <summary>Reports an interrupted authoritative write as pending for owning readback.</summary>
    /// <remarks>2026-12-13: FR-NATIVELIBRARY-001#ac-import-retag and ac-organize-remove preserve the original approval on response loss.</remarks>
    private static NativeWorkerReply Failure(NativeWorkerRequest request, string code) => new(
        request.Operation is NativeWorkerOperation.Apply or NativeWorkerOperation.ProvisionReplicaBaseline or NativeWorkerOperation.ApplyImportGroup or
            NativeWorkerOperation.ApplyMaintenance
            ? NativeWorkerStatus.Pending : NativeWorkerStatus.Unavailable, code);
}
