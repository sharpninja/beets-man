using System.Buffers;
using System.Buffers.Text;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using BeetsMan.Desktop.Application.PeerSync;

namespace BeetsMan.Desktop.Adapters.PeerSync;

/// <summary>Uses a current-user Windows CNG key or a private Linux Secret Service entry.</summary>
/// <remarks>2026-11-29: Keep persistent direct-peer signing material in platform storage for FR-PEERSYNC-001#ac-mutual-agreement.</remarks>
public sealed class OperatingSystemDirectPeerKeyVault : IDirectPeerKeyVault
{
    private const string Prefix = "BeetsMan.DirectPeer.";
    private const int MaximumSecretText = 1024;
    private static readonly SemaphoreSlim LinuxLane = new(1, 1);

    /// <inheritdoc />
    public Task<ECDsa?> OpenAsync(string keyReference, bool canCreate, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!keyReference.StartsWith(Prefix, StringComparison.Ordinal) ||
            !Guid.TryParseExact(keyReference.AsSpan(Prefix.Length), "N", out var id) || id == Guid.Empty)
            throw new IOException("Invalid direct peer key reference.");
        if (OperatingSystem.IsWindows())
            return Task.FromResult(OpenWindows(keyReference, canCreate));
        if (OperatingSystem.IsLinux())
            return OpenLinuxAsync(keyReference, canCreate, token);
        throw new IOException("This platform has no direct peer key vault.");
    }

    [SupportedOSPlatform("windows")]
    private static ECDsa? OpenWindows(string reference, bool canCreate)
    {
        var provider = CngProvider.MicrosoftSoftwareKeyStorageProvider;
        if (CngKey.Exists(reference, provider))
        {
            using var existing = CngKey.Open(reference, provider);
            return new ECDsaCng(existing);
        }
        if (!canCreate)
            return null;
        var policy = new CngKeyCreationParameters { Provider = provider, KeyUsage = CngKeyUsages.Signing, ExportPolicy = CngExportPolicies.None };
        try
        {
            using var created = CngKey.Create(CngAlgorithm.ECDsaP256, reference, policy);
            return new ECDsaCng(created);
        }
        catch (CryptographicException) when (CngKey.Exists(reference, provider))
        {
            using var concurrent = CngKey.Open(reference, provider);
            return new ECDsaCng(concurrent);
        }
    }

    private static async Task<ECDsa?> OpenLinuxAsync(string reference, bool canCreate, CancellationToken token)
    {
        await LinuxLane.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var existing = await LookupLinuxAsync(reference, token).ConfigureAwait(false);
            if (existing is not null || !canCreate)
                return existing;
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            await StoreLinuxAsync(reference, key, token).ConfigureAwait(false);
            return await LookupLinuxAsync(reference, token).ConfigureAwait(false) ?? throw new IOException("The peer signing key could not be read back from Secret Service.");
        }
        finally { LinuxLane.Release(); }
    }

    private static async Task<ECDsa?> LookupLinuxAsync(string reference, CancellationToken token)
    {
        var text = new byte[MaximumSecretText];
        var decoded = new byte[MaximumSecretText];
        try
        {
            var lookup = await RunSecretToolAsync("lookup", reference, default, text, token).ConfigureAwait(false);
            if (lookup.ExitCode == 1 && lookup.Length == 0 && !lookup.HasError)
                return null;
            if (lookup.ExitCode != 0 || lookup.HasError || lookup.Length is <= 0 or >= MaximumSecretText)
                throw new IOException("Secret Service lookup failed.");
            var length = lookup.Length;
            while (length > 0 && text[length - 1] is 10 or 13)
                length--;
            if (Base64.DecodeFromUtf8(text.AsSpan(0, length), decoded, out var consumed, out var written) != OperationStatus.Done ||
                consumed != length || written == 0)
                throw new CryptographicException("Invalid direct peer key encoding.");
            var key = ECDsa.Create();
            try
            {
                key.ImportPkcs8PrivateKey(decoded.AsSpan(0, written), out var imported);
                if (imported != written)
                    throw new CryptographicException("Invalid direct peer key encoding.");
                return key;
            }
            catch { key.Dispose(); throw; }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(text);
            CryptographicOperations.ZeroMemory(decoded);
        }
    }

    private static async Task StoreLinuxAsync(string reference, ECDsa key, CancellationToken token)
    {
        var privateBytes = key.ExportPkcs8PrivateKey();
        var text = new byte[Base64.GetMaxEncodedToUtf8Length(privateBytes.Length)];
        var output = new byte[MaximumSecretText];
        try
        {
            if (Base64.EncodeToUtf8(privateBytes, text, out var consumed, out var written) != OperationStatus.Done || consumed != privateBytes.Length)
                throw new CryptographicException("Could not encode the direct peer key.");
            var result = await RunSecretToolAsync("store", reference, text.AsMemory(0, written), output, token).ConfigureAwait(false);
            if (result.ExitCode != 0 || result.HasError)
                throw new IOException("Secret Service could not store the peer signing key.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(privateBytes);
            CryptographicOperations.ZeroMemory(text);
            CryptographicOperations.ZeroMemory(output);
        }
    }

    private static async Task<SecretToolResult> RunSecretToolAsync(string verb, string reference, ReadOnlyMemory<byte> input, byte[] output,
        CancellationToken token)
    {
        var start = new ProcessStartInfo("/usr/bin/secret-tool")
        {
            UseShellExecute = false,
            RedirectStandardInput = !input.IsEmpty,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        start.ArgumentList.Add(verb);
        if (!input.IsEmpty)
            start.ArgumentList.Add("--label=Beets Man direct peer signing key");
        foreach (var argument in new[] { "application", "beets-man", "reference", reference })
            start.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = start };
        if (!process.Start())
            throw new IOException("Secret Service command could not start.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        try
        {
            var read = ReadOutputAsync(process.StandardOutput.BaseStream, output, deadline.Token);
            var errors = HasErrorAsync(process.StandardError.BaseStream, deadline.Token);
            var write = input.IsEmpty ? Task.CompletedTask : WriteInputAsync(process, input, deadline.Token);
            await Task.WhenAll(read, errors, write, process.WaitForExitAsync(deadline.Token)).ConfigureAwait(false);
            return new(process.ExitCode, read.Result, errors.Result);
        }
        catch (OperationCanceledException failure)
        {
            TryStop(process);
            token.ThrowIfCancellationRequested();
            throw new IOException("Secret Service did not respond in time.", failure);
        }
        catch
        {
            TryStop(process);
            throw;
        }
    }

    private static async Task WriteInputAsync(Process process, ReadOnlyMemory<byte> input, CancellationToken token)
    {
        try { await process.StandardInput.BaseStream.WriteAsync(input, token).ConfigureAwait(false); }
        finally { process.StandardInput.Close(); }
    }

    private static async Task<int> ReadOutputAsync(Stream stream, byte[] output, CancellationToken token)
    {
        var total = 0;
        while (total < output.Length)
        {
            var bytes = await stream.ReadAsync(output.AsMemory(total), token).ConfigureAwait(false);
            if (bytes == 0)
                return total;
            total += bytes;
        }
        await stream.CopyToAsync(Stream.Null, token).ConfigureAwait(false);
        return total;
    }

    private static async Task<bool> HasErrorAsync(Stream stream, CancellationToken token)
    {
        var firstByte = new byte[1];
        var read = await stream.ReadAsync(firstByte.AsMemory(), token).ConfigureAwait(false);
        if (read == 0)
            return false;
        await stream.CopyToAsync(Stream.Null, token).ConfigureAwait(false);
        return true;
    }

    private static void TryStop(Process process)
    {
        try { process.Kill(); }
        catch (InvalidOperationException) { /* The command already exited. */ }
    }

    private sealed record SecretToolResult(int ExitCode, int Length, bool HasError);
}
