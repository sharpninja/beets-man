using System.Net.Http.Headers;
using System.Security.Cryptography;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;

namespace BeetsMan.Desktop.IntegrationTests;

/// <summary>Authenticates only the forwarded native Android test receiver and pins its disposable TLS certificate.</summary>
/// <remarks>2026-11-27: Share the native STB10 transport between consent and export for TEST-FILESYNC-001 and TEST-FILESYNC-002.</remarks>
internal sealed class NativeAndroidReceiverConnection
{
    private readonly string pin = ReadRequired("BEETSMAN_TEST_NATIVE_RECEIVER_TLS");

    internal Uri Endpoint { get; } = ReadEndpoint();
    internal string Credential { get; } = ReadRequired("BEETSMAN_TEST_NATIVE_RECEIVER_CREDENTIAL");

    /// <summary>Applies the narrow receiver certificate policy to the specified production test clients.</summary>
    internal void Configure(IServiceCollection services, params string[] names)
    {
        if (pin.Length != 64 || !pin.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("The receiver certificate pin is invalid.");
        foreach (var name in names)
            services.PostConfigure<HttpClientFactoryOptions>(name, options => options.HttpMessageHandlerBuilderActions.Add(builder =>
                builder.PrimaryHandler = CreateTransport()));
    }

    /// <summary>Creates a short-lived client for an independent observation of the same receiver.</summary>
    internal HttpClient CreateClient()
    {
        var client = new HttpClient(CreateTransport()) { BaseAddress = Endpoint, Timeout = TimeSpan.FromSeconds(5) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Credential);
        return client;
    }

    private HttpClientHandler CreateTransport() => new()
    {
        AllowAutoRedirect = false,
        UseProxy = false,
        ServerCertificateCustomValidationCallback = (request, certificate, _, _) => request.RequestUri is { } uri &&
            uri.GetLeftPart(UriPartial.Authority) == Endpoint.GetLeftPart(UriPartial.Authority) &&
            certificate?.GetCertHashString(HashAlgorithmName.SHA256) == pin
    };

    private static string ReadRequired(string name) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } value ? value :
        throw new InvalidDataException($"The authorized fixture input {name} is required.");

    private static Uri ReadEndpoint()
    {
        var uri = new Uri(ReadRequired("BEETSMAN_TEST_NATIVE_RECEIVER_URL"));
        return uri.Scheme == Uri.UriSchemeHttps && uri.Host == "127.0.0.1" && uri.UserInfo.Length == 0 && uri.AbsolutePath == "/" &&
            uri.Query.Length == 0 && uri.Fragment.Length == 0 ? uri : throw new InvalidDataException("Expected the fixture loopback receiver.");
    }
}
