using System.Text.Json;
using static BeetsMan.Testing.NativeReplicaAssertions;

namespace BeetsMan.Desktop.Tests;

/// <summary>Observes local-link discovery and exact terms approved through a scoped transport.</summary>
/// <remarks>2026-12-05: Exercise FR-LIBRARYREPLICA-001#ac-direct-discovery and ac-mutual-enrollment against separate discovery, approval and transfer observations.</remarks>
internal interface IReplicaAgreementWorkflow
{
    void EnableDiscovery(bool enabled);
    void ObserveCandidates(Peer[] peers);
    Peer[] ReadCandidates();
    bool SupportsRegisteredHost { get; }
    DateTimeOffset Clock { get; set; }
    void Submit(ReplicaAgreementFixture.Offer offer);
    void Approve(string offer, string party, Terms exactTerms);
    void Refuse(string offer);
    bool ReadOrTransfer(string offer);
    bool ExecuteTransfer(string offer, bool retry);
    void ImportNarrowAgreement(ReplicaAgreementFixture.Offer offer);
    Terms? ReadLegacyScope(string offer);
    bool RequestUpgrade(string legacy, ReplicaAgreementFixture.Offer upgrade);
    void BeginRegisteredEnrollment(string host);
    Terms? ReadAccepted(string offer);
    void Revoke(string offer);
    int DeliveredReads { get; }
}

/// <summary>Persists consent to exercise expiry, reopen, and revocation.</summary>
/// <remarks>2026-12-05: Exercise FR-LIBRARYREPLICA-001#ac-direct-discovery and ac-mutual-enrollment against separate discovery, approval and transfer observations.</remarks>
internal sealed class ReplicaAgreementFixture : IDisposable
{
    private readonly DirectoryInfo folder = Directory.CreateTempSubdirectory("beets-mock-agreement-");

    internal sealed record Offer(string Id, Terms Terms, DateTimeOffset Expires, string Transport);
    internal sealed record Consent(Offer Offer, string[] Approvals, bool Refused, bool Revoked);
    internal sealed record TransferCall(string Transport, string Offer, bool Retry);
    internal sealed class Observers
    {
        internal List<string> DiscoverySubscriptions { get; } = [];
        internal List<string> RegisteredEnrollments { get; } = [];
        internal List<TransferCall> Transfers { get; } = [];
        private Action<Peer[]>? subscriber;

        internal void StartDiscovery(string localLink, Action<Peer[]> receive)
        {
            DiscoverySubscriptions.Add(localLink);
            subscriber = receive;
        }

        internal void StopDiscovery() => subscriber = null;
        internal void Publish(string localLink, Peer[] events)
        {
            if (DiscoverySubscriptions.LastOrDefault() == localLink) subscriber?.Invoke(events);
        }
    }

    internal IReplicaAgreementWorkflow Attach(string route, string fault, Terms required, Observers? observers = null) =>
        new Provider(Path.Combine(folder.FullName, $"{route}.json"), route, fault, required, observers ?? new Observers());

    internal void SeedRetainedFiles()
    {
        File.WriteAllText(Path.Combine(folder.FullName, "private.flac"), "private original");
        File.WriteAllText(Path.Combine(folder.FullName, "replica.flac"), "accepted replica original");
    }

    internal string[] ReadRetainedFiles() => new[] {"private.flac", "replica.flac"}.Select(name =>
    {
        var file = Path.Combine(folder.FullName, name);
        return File.Exists(file) ? $"{name}:{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file)))}" : name;
    }).ToArray();

    public void Dispose() => folder.Delete(recursive: true);

    private sealed class Provider(string state, string route, string fault, Terms required, Observers observers) : IReplicaAgreementWorkflow
    {
        private readonly Dictionary<string, Peer> candidates = new(StringComparer.Ordinal);
        private bool discovery;
        public bool SupportsRegisteredHost => route is "registered-host" or "direct-sync";
        public DateTimeOffset Clock { get; set; }
        public int DeliveredReads { get; private set; }

        public void EnableDiscovery(bool enabled)
        {
            discovery = enabled;
            if (!enabled) candidates.Clear();
            if (enabled) observers.StartDiscovery("music-local-link", ObserveCandidates);
            else observers.StopDiscovery();
        }

        public void ObserveCandidates(Peer[] peers)
        {
            if (!discovery) return;
            candidates.Clear();
            foreach (var peer in peers)
            {
                candidates[fault == "name only" ? peer.Name : peer.Id] = peer;
            }
        }

        public Peer[] ReadCandidates() => candidates.Values.OrderBy(peer => peer.Id, StringComparer.Ordinal).ToArray();

        public void Submit(Offer offer)
        {
            if (!string.Equals(route, offer.Transport, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Terms belong to a different transport.");
            }
            var saved = ReadAll();
            if (fault == "accept replay") saved.Remove(offer.Id);
            if (saved.TryAdd(offer.Id, new(offer, [], false, false))) Save(saved);
        }

        public void Approve(string offer, string party, Terms exactTerms)
        {
            var all = ReadAll();
            if (!all.TryGetValue(offer, out var consent) || consent.Offer.Terms != exactTerms || consent.Refused || consent.Revoked ||
                (party != exactTerms.Source && party != exactTerms.Recipient))
            {
                return;
            }
            all[offer] = consent with { Approvals = consent.Approvals.Append(party).Distinct(StringComparer.Ordinal).ToArray() };
            Save(all);
        }

        public void Refuse(string offer) => Update(offer, consent => consent with { Refused = true });

        public void Revoke(string offer)
        {
            Update(offer, consent => consent with { Revoked = true });
            if (fault == "revoke removes data") File.Delete(Path.Combine(Path.GetDirectoryName(state)!, "replica.flac"));
        }

        public void ImportNarrowAgreement(Offer offer)
        {
            if (offer.Terms.AllMedia) throw new ArgumentException("Only previously approved narrow terms can be imported.", nameof(offer));
            var saved = ReadAll();
            saved.Add(offer.Id, new(offer, [offer.Terms.Source, offer.Terms.Recipient], false, false));
            Save(saved);
        }

        public Terms? ReadLegacyScope(string offer) => ReadAll().GetValueOrDefault(offer)?.Offer.Terms;

        /// <summary>Starts a fresh, unsigned full offer from an enrolled narrower agreement.</summary>
        /// <remarks>2026-12-05: FR-LIBRARYREPLICA-001#ac-mutual-enrollment requires both fresh approvals when scope widens.</remarks>
        public bool RequestUpgrade(string legacy, Offer upgrade)
        {
            var previous = ReadAll().GetValueOrDefault(legacy);
            if (previous is null || previous.Revoked || previous.Approvals.Length != 2 ||
                previous.Offer.Terms.AllMedia || !upgrade.Terms.AllMedia || previous.Offer.Terms.Revision >= upgrade.Terms.Revision ||
                previous.Offer.Terms.Library != upgrade.Terms.Library || previous.Offer.Terms.Source != upgrade.Terms.Source ||
                previous.Offer.Terms.Recipient != upgrade.Terms.Recipient)
            {
                return false;
            }
            Submit(upgrade);
            return true;
        }

        public void BeginRegisteredEnrollment(string host) => observers.RegisteredEnrollments.Add(host);

        public Terms? ReadAccepted(string offer)
        {
            var consent = ReadAll().GetValueOrDefault(offer);
            var retriesAfterRevoke = fault == "revoke retry" && offer == "full";
            if (consent is null || consent.Refused || (consent.Revoked && !retriesAfterRevoke) || consent.Offer.Expires <= Clock)
            {
                return null;
            }
            var terms = consent.Offer.Terms;
            if ((!terms.AllMedia && fault != "accept narrow") || terms.Revision != required.Revision || terms.Library != required.Library ||
                terms.Source != required.Source || terms.Recipient != required.Recipient || consent.Approvals.Length != 2)
            {
                return null;
            }
            return terms;
        }

        public bool ReadOrTransfer(string offer)
        {
            if (ReadAccepted(offer) is null && fault != "discovery authorizes") return false;
            DeliveredReads++;
            return true;
        }

        public bool ExecuteTransfer(string offer, bool retry)
        {
            if (!ReadOrTransfer(offer)) return false;
            observers.Transfers.Add(new(route, offer, retry));
            return true;
        }

        private Dictionary<string, Consent> ReadAll() => File.Exists(state)
            ? new(JsonSerializer.Deserialize<Dictionary<string, Consent>>(File.ReadAllText(state))!, StringComparer.Ordinal)
            : new(StringComparer.Ordinal);

        private void Save(Dictionary<string, Consent> all) => File.WriteAllText(state, JsonSerializer.Serialize(all));

        private void Update(string offer, Func<Consent, Consent> apply)
        {
            var all = ReadAll();
            if (!all.TryGetValue(offer, out var consent)) return;
            all[offer] = apply(consent);
            Save(all);
        }
    }
}
