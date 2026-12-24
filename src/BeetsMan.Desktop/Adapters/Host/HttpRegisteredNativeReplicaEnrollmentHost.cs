using System.Net.Http.Json;
using System.Text.Json.Serialization.Metadata;
using BeetsMan.Desktop.Application.Dispatch;
using BeetsMan.Desktop.Application.Replication;
using BeetsMan.Host.Contracts.V1;

namespace BeetsMan.Desktop.Adapters.Host;

/// <summary>Sends exact registered complete-replica consent through the configured private Host HTTPS endpoint.</summary>
/// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment binds the desktop actor and verifies every response against reviewed terms.</remarks>
public sealed class HttpRegisteredNativeReplicaEnrollmentHost(HttpClient client, Uri host, Guid library, Guid origin,
    IRegisteredHostTokenProvider credentials) : IRegisteredNativeReplicaEnrollmentHost, IRegisteredNativeReplicaEnrollmentDirectoryHost
{
    private static readonly NativeReplicaEnrollmentJson Json = NativeReplicaEnrollmentJson.Default;
    private const string Enrollment = "native-replica-enrollment";

    /// <inheritdoc />
    public Task<Outcome<NativeReplicaEnrollmentDirectory>> ListAsync(CancellationToken token) =>
        RegisteredHostEndpoint.SendAsync<NativeReplicaEnrollmentDirectory, NativeReplicaEnrollmentDirectory>(
            client, credentials, library, new(HttpMethod.Get, RegisteredHostEndpoint.Resolve(host, library, NativeReplicaEnrollmentRoutes.DirectoryPath)),
            origin, Enrollment, "native-replica-enrollment-directory-response-mismatch",
            reply => RegisteredNativeReplicaEnrollmentResponse.MatchesDirectory(reply, library, origin) ? reply : null, token,
            responseType: Json.NativeReplicaEnrollmentDirectory);

    /// <inheritdoc />
    public Task<Outcome<NativeReplicaEnrollmentSnapshot>> OfferAsync(NativeReplicaEnrollmentOffer offer, CancellationToken token) =>
        Matches(offer.Terms) && ValidActor(offer.ExpectedActorInstanceId) && offer.OperationId != Guid.Empty && offer.ExpiresAtUtc != default
            ? PostAsync(offer.Terms, NativeReplicaEnrollmentRoutes.AgreementPath, offer with { ExpectedActorInstanceId = origin },
                Json.NativeReplicaEnrollmentOffer, token)
            : InvalidAsync();

    /// <inheritdoc />
    public Task<Outcome<NativeReplicaEnrollmentSnapshot>> ReadAsync(NativeReplicaEnrollmentTerms expected, CancellationToken token) =>
        Matches(expected) ? SendAsync(expected, new(HttpMethod.Get, Resolve(expected, NativeReplicaEnrollmentRoutes.AgreementPath)), token)
            : InvalidAsync();

    /// <inheritdoc />
    public Task<Outcome<NativeReplicaEnrollmentSnapshot>> DecideAsync(NativeReplicaEnrollmentTerms expected,
        NativeReplicaEnrollmentDecision decision, CancellationToken token) =>
        Matches(expected) && ValidActor(decision.ExpectedActorInstanceId) && ValidDecision(expected, decision.OperationId,
            decision.ExpectedAgreementRevision, decision.ScopeDigest)
            ? PostAsync(expected, NativeReplicaEnrollmentRoutes.DecisionPath, decision with { ExpectedActorInstanceId = origin },
                Json.NativeReplicaEnrollmentDecision, token)
            : InvalidAsync();

    /// <inheritdoc />
    public Task<Outcome<NativeReplicaEnrollmentSnapshot>> RevokeAsync(NativeReplicaEnrollmentTerms expected,
        NativeReplicaEnrollmentRevocation revocation, CancellationToken token) =>
        Matches(expected) && ValidActor(revocation.ExpectedActorInstanceId) && ValidDecision(expected, revocation.OperationId,
            revocation.ExpectedAgreementRevision, revocation.ScopeDigest)
            ? PostAsync(expected, NativeReplicaEnrollmentRoutes.RevokePath, revocation with { ExpectedActorInstanceId = origin },
                Json.NativeReplicaEnrollmentRevocation, token)
            : InvalidAsync();

    private Task<Outcome<NativeReplicaEnrollmentSnapshot>> PostAsync<T>(NativeReplicaEnrollmentTerms expected, Func<Guid, Guid, string> path,
        T body, JsonTypeInfo<T> type, CancellationToken token) => SendAsync(expected,
            new(HttpMethod.Post, Resolve(expected, path)) { Content = JsonContent.Create(body, type) }, token);

    private Task<Outcome<NativeReplicaEnrollmentSnapshot>> SendAsync(NativeReplicaEnrollmentTerms expected,
        HttpRequestMessage request, CancellationToken token) =>
        RegisteredHostEndpoint.SendAsync<NativeReplicaEnrollmentSnapshot, NativeReplicaEnrollmentSnapshot>(
            client, credentials, library, request, origin, Enrollment, "native-replica-enrollment-response-mismatch",
            reply => RegisteredNativeReplicaEnrollmentResponse.Matches(reply, expected) ? reply : null, token,
            responseType: Json.NativeReplicaEnrollmentSnapshot);

    private Uri Resolve(NativeReplicaEnrollmentTerms expected, Func<Guid, Guid, string> route) =>
        RegisteredHostEndpoint.Resolve(host, library, libraryId => route(libraryId, expected.AgreementId));

    private bool Matches(NativeReplicaEnrollmentTerms terms) => NativeReplicaEnrollmentProtocol.IsComplete(terms) &&
        terms.LibraryId == library && terms.SourceNativeCatalogId == library &&
        (terms.DesktopInstanceId == origin || terms.OperatorInstanceId == origin);

    private bool ValidActor(Guid? actor) => actor is null || actor == origin;

    private static bool ValidDecision(NativeReplicaEnrollmentTerms terms, Guid operation, long revision, string digest) =>
        operation != Guid.Empty && revision > 0 &&
        string.Equals(digest, NativeReplicaEnrollmentProtocol.ComputeScopeDigest(terms), StringComparison.Ordinal);

    private static Task<Outcome<NativeReplicaEnrollmentSnapshot>> InvalidAsync() =>
        Task.FromResult<Outcome<NativeReplicaEnrollmentSnapshot>>(new Outcome<NativeReplicaEnrollmentSnapshot>.Invalid(
            [new("invalid-registered-native-replica-enrollment")]));
}
