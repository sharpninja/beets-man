using System.Collections.Immutable;
using System.ComponentModel;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Persistence;

namespace BeetsMan.Desktop.Application.PeerSync;

/// <summary>Contains only a public key and an opaque platform key reference.</summary>
/// <remarks>2026-11-29: Persist the desktop pin for FR-PEERSYNC-001#ac-mutual-agreement.</remarks>
public sealed record DirectPeerIdentityRecord(DirectPeerPublicIdentity Identity, string KeyReference, long Revision);

/// <summary>Reads and admits the singleton desktop identity on its local write lane.</summary>
/// <remarks>2026-11-29: Define public identity storage for TR-PEERSYNC-ARCH-001#ac-scoped-effects.</remarks>
public interface IDirectPeerIdentityRepository
{
    /// <summary>Reads the current desktop identity.</summary>
    DirectPeerIdentityRecord? Find();

    /// <summary>Admits the first desktop identity. A different key needs its own reviewed transition.</summary>
    void Add(DirectPeerIdentityRecord identity);
}

/// <summary>Opens the platform-protected P-256 key without putting private bytes in a repository.</summary>
/// <remarks>2026-11-29: Separate key handling for FR-PEERSYNC-001#ac-mutual-agreement.</remarks>
public interface IDirectPeerKeyVault
{
    /// <summary>Opens the current user's key, creating it only when the profile has never pinned one.</summary>
    Task<ECDsa?> OpenAsync(string keyReference, bool canCreate, CancellationToken token);
}

/// <summary>Owns a loaded platform key and the short-lived TLS certificate for that same identity.</summary>
/// <remarks>2026-11-29: Use one authenticated key for TLS and signed consent for FR-PEERSYNC-001#ac-mutual-agreement.</remarks>
public sealed class DirectPeerIdentityLease : IDisposable
{
    private readonly ECDsa key;
    private readonly Lock signingGate = new();

    internal DirectPeerIdentityLease(DirectPeerPublicIdentity identity, ECDsa key, DateTimeOffset now)
    {
        Identity = identity;
        this.key = key;
        var request = new CertificateRequest("CN=beets-man-peer", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
        Certificate = request.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(30));
    }

    /// <summary>Gets the stable desktop UUID and public key.</summary>
    public DirectPeerPublicIdentity Identity { get; }

    /// <summary>Gets a TLS certificate using the same platform signing key.</summary>
    public X509Certificate2 Certificate { get; }

    /// <summary>Signs the requested control intent under the current identity.</summary>
    public DirectPeerSignedProof Sign(string termsDigest, DirectPeerProofKind kind) =>
        new(Identity.InstanceId, kind, termsDigest, SignBytes(DirectPeerAgreementProof.EncodeProof(termsDigest, Identity.InstanceId, kind)));

    /// <summary>Signs a proposal-only ticket using a domain distinct from the user's decision.</summary>
    public ImmutableArray<byte> IssueOfferTicket(string termsDigest) => SignBytes(DirectPeerAgreementProof.EncodeOfferTicket(termsDigest));

    private ImmutableArray<byte> SignBytes(byte[] bytes)
    {
        lock (signingGate)
            return [.. key.SignData(bytes, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)];
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Certificate.Dispose();
        key.Dispose();
    }
}

/// <summary>Opens the saved local identity and refuses to inherit agreements using a different key.</summary>
/// <remarks>2026-11-29: Preserve the desktop identity across restart for FR-PEERSYNC-001#ac-mutual-agreement.</remarks>
public sealed class DirectPeerIdentityService(Guid storeId, IWriteUnitOfWork<IDirectPeerIdentityRepository> writes, IDirectPeerKeyVault vault, TimeProvider clock)
{
    private const string P256Oid = "1.2.840.10045.3.1.7";

    /// <summary>Reads the durable public identity without accessing or provisioning the platform key.</summary>
    public Task<Outcome<DirectPeerIdentityRecord?>> ReadRememberedAsync(CancellationToken token) =>
        writes.ExecuteAsync<DirectPeerIdentityRecord?>(repository => new Outcome<DirectPeerIdentityRecord?>.Success(repository.Find()), token);

    /// <summary>Loads a pinned identity or provisions the very first identity for this desktop store.</summary>
    public async Task<Outcome<DirectPeerIdentityLease>> OpenAsync(CancellationToken token)
    {
        if (storeId == Guid.Empty)
            return new Outcome<DirectPeerIdentityLease>.Invalid([new("direct-peer-invalid-store-identity")]);
        var read = await ReadRememberedAsync(token).ConfigureAwait(false);
        if (read is not Outcome<DirectPeerIdentityRecord?>.Success saved)
            return ConvertFailure(read);
        var reference = $"BeetsMan.DirectPeer.{storeId:N}";
        if (saved.Value is { } existing && !string.Equals(existing.KeyReference, reference, StringComparison.Ordinal))
            return Failure("direct-peer-key-reference-mismatch", retryable: false);
        return await OpenKeyAsync(reference, saved.Value is null, token).ConfigureAwait(false);
    }

    private async Task<Outcome<DirectPeerIdentityLease>> OpenKeyAsync(string reference, bool canCreate, CancellationToken token)
    {
        ECDsa? key = null;
        try
        {
            key = await vault.OpenAsync(reference, canCreate, token).ConfigureAwait(false);
            if (key is null)
                return Failure("direct-peer-local-key-missing", retryable: false);
            if (!string.Equals(key.ExportParameters(false).Curve.Oid.Value, P256Oid, StringComparison.Ordinal))
                return Failure("direct-peer-local-key-invalid", retryable: false);
            var publicKey = ImmutableArray.CreateRange(key.ExportSubjectPublicKeyInfo());
            var stored = await writes.ExecuteAsync<DirectPeerIdentityRecord>(repository => Remember(repository, publicKey, reference, canCreate), token).ConfigureAwait(false);
            if (stored is not Outcome<DirectPeerIdentityRecord>.Success admitted)
                return ConvertFailure(stored);
            var lease = new DirectPeerIdentityLease(admitted.Value.Identity, key, clock.GetUtcNow());
            key = null;
            return new Outcome<DirectPeerIdentityLease>.Success(lease);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return new Outcome<DirectPeerIdentityLease>.Cancelled();
        }
        catch (Exception failure) when (failure is CryptographicException or IOException or Win32Exception or UnauthorizedAccessException)
        {
            return Failure("direct-peer-key-service-unavailable", retryable: true);
        }
        finally { key?.Dispose(); }
    }

    private static Outcome<DirectPeerIdentityRecord> Remember(IDirectPeerIdentityRepository repository, ImmutableArray<byte> publicKey,
        string reference, bool canCreate)
    {
        var current = repository.Find();
        if (current is not null)
            return string.Equals(current.KeyReference, reference, StringComparison.Ordinal) && current.Identity.SubjectPublicKeyInfo.AsSpan().SequenceEqual(publicKey.AsSpan())
                ? new Outcome<DirectPeerIdentityRecord>.Success(current)
                : new Outcome<DirectPeerIdentityRecord>.DependencyFailure("direct-peer-local-key-mismatch", false);
        if (!canCreate)
            return new Outcome<DirectPeerIdentityRecord>.DependencyFailure("direct-peer-identity-disappeared", false);
        var created = new DirectPeerIdentityRecord(new(Guid.NewGuid(), publicKey), reference, 1);
        repository.Add(created);
        return new Outcome<DirectPeerIdentityRecord>.Success(created);
    }

    private static Outcome<DirectPeerIdentityLease> ConvertFailure<T>(Outcome<T> outcome) => outcome switch
    {
        Outcome<T>.Cancelled => new Outcome<DirectPeerIdentityLease>.Cancelled(),
        Outcome<T>.Invalid invalid => new Outcome<DirectPeerIdentityLease>.Invalid(invalid.Issues),
        Outcome<T>.Conflict conflict => new Outcome<DirectPeerIdentityLease>.Conflict(conflict.Code, conflict.ActualRevision),
        Outcome<T>.DependencyFailure dependency => Failure(dependency.Code, dependency.Retryable),
        _ => Failure("direct-peer-identity-unavailable", retryable: false)
    };

    private static Outcome<DirectPeerIdentityLease> Failure(string code, bool retryable) => new Outcome<DirectPeerIdentityLease>.DependencyFailure(code, retryable);
}
