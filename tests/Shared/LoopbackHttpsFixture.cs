using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace BeetsMan.Host.Tests;

/// <summary>Supplies a pinned loopback HTTPS connection for the integration suites.</summary>
/// <remarks>2026-11-27: Share the Windows-compatible key and certificate pin for TEST-RECORDS-002 and TEST-PLAYER-002.</remarks>
internal static class LoopbackHttpsFixture
{
    /// <summary>Creates a caller-owned loopback certificate with a key usable by the native TLS provider.</summary>
    internal static X509Certificate2 CreateCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        var now = DateTimeOffset.UtcNow;
        var certificate = request.CreateSelfSigned(now.AddMinutes(-1), now.AddHours(1));
        if (!OperatingSystem.IsWindows())
            return certificate;

        using (certificate)
        {
            var bundle = certificate.Export(X509ContentType.Pkcs12);
            try
            {
                return X509CertificateLoader.LoadPkcs12(bundle, null, X509KeyStorageFlags.UserKeySet);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(bundle);
            }
        }
    }

    /// <summary>Accepts the exact self-signed certificate while preserving name validation.</summary>
    internal static HttpClientHandler CreateClientHandler(X509Certificate2 certificate) => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        ServerCertificateCustomValidationCallback = (_, remote, _, errors) =>
            remote is not null && (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) == SslPolicyErrors.None &&
            CryptographicOperations.FixedTimeEquals(remote.GetCertHash(HashAlgorithmName.SHA256), certificate.GetCertHash(HashAlgorithmName.SHA256))
    };
}
