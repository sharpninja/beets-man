using System.Security.Cryptography;

namespace BeetsMan.Native;

/// <summary>Copies a consistent view of the live SQLite database into a disposable worker directory.</summary>
/// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-native-readonly-open runs unavoidable beets catalog compatibility migrations only on the worker snapshot.</remarks>
internal sealed class CatalogSnapshot : IDisposable
{
    private readonly DirectoryInfo directory;

    /// <summary>Creates a private scratch catalog and retains its pre-open fingerprint.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-native-readonly-open inspects a consistent read-only source without running initialization against the live database.</remarks>
    internal CatalogSnapshot(PythonRuntime python, string livePath, CancellationToken token)
    {
        ValidateReadOnlySource(livePath);
        directory = Directory.CreateTempSubdirectory("beetsman-native-");
        Path = System.IO.Path.Combine(directory.FullName, "snapshot.db");
        try
        {
            Copy(python, livePath, token);
            BeforeOpen = Fingerprint(Path);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    internal string Path { get; }
    private string BeforeOpen { get; }

    /// <summary>Confirms opening the copy did not require storage migration before permitting live writes.</summary>
    /// <remarks>2026-12-05: TR-NATIVELIBRARY-ARCH-001#ac-contract requires separate review if the vendor would change existing storage.</remarks>
    internal bool WasCompatible() => string.Equals(BeforeOpen, Fingerprint(Path), StringComparison.Ordinal);

    /// <summary>Removes the private database and any vendor-created compatibility artifacts.</summary>
    public void Dispose() => directory.Delete(recursive: true);

    /// <summary>Uses SQLite's online backup API on a read-only connection, never a raw database file copy.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-native-readonly-open snapshots a transaction-consistent source before opening stock beets.</remarks>
    private void Copy(PythonRuntime python, string livePath, CancellationToken token)
    {
        var sqlite = python.Import("sqlite3");
        var connect = python.Attr(sqlite, "connect");
        var uri = new Uri(livePath).AbsoluteUri + "?mode=ro";
        var source = python.Call(connect, [python.Str(uri)],
            new Dictionary<string, nint>(StringComparer.Ordinal) { ["uri"] = python.Bool(true), ["timeout"] = python.Int(2) });
        try
        {
            var readOnly = python.Method(source, "execute", python.Str("PRAGMA query_only = ON"));
            python.Method(readOnly, "close");
            // Force SQLite to resolve any rollback journal under the read-only connection before backup.
            var schema = python.Method(source, "execute", python.Str("PRAGMA schema_version"));
            python.Method(schema, "close");
            token.ThrowIfCancellationRequested();
            var target = python.Call(connect, [python.Str(Path)]);
            try { python.Method(source, "backup", target); }
            finally { python.Method(target, "close"); }
            token.ThrowIfCancellationRequested();
        }
        catch (InvalidOperationException) when (File.Exists(livePath + "-journal"))
        {
            throw new NativeCatalogUnavailableException("native-catalog-rollback-read-unavailable");
        }
        finally { python.Method(source, "close"); }
    }

    /// <summary>Refuses writable WAL sidecar creation and invalid SQLite data before opening either owner.</summary>
    /// <remarks>2026-12-05: FR-NATIVELIBRARY-001#ac-native-readonly-open fails closed for a live WAL catalog because read-only SQLite may create WAL or shared-memory files.</remarks>
    private static void ValidateReadOnlySource(string livePath)
    {
        using var input = File.Open(livePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Span<byte> header = stackalloc byte[20];
        input.ReadExactly(header);
        if (!header[..16].SequenceEqual("SQLite format 3\0"u8))
        {
            throw new InvalidDataException("The selected native catalog is not an SQLite database.");
        }
        if (header[18] != 1 || header[19] != 1)
        {
            throw new NativeCatalogUnavailableException("native-catalog-wal-snapshot-required");
        }
    }

    private static string Fingerprint(string path)
    {
        using var input = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(input));
    }
}

/// <summary>Records an actionable absence without leaking configuration or catalog contents.</summary>
/// <remarks>2026-12-05: TR-NATIVELIBRARY-ARCH-001#ac-contract supplies typed availability to the worker client.
/// 2026-12-13: FR-NATIVELIBRARY-001#ac-inspection retains the exact scoped configuration resource that needs review.</remarks>
internal sealed class NativeCatalogUnavailableException(string code, string? subject = null) : Exception(code)
{
    internal string Code { get; } = code;
    internal string? Subject { get; } = subject;
}
