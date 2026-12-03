using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using DeltaniumApi.Models;
using DeltaniumApi.Services.Dltp;
using Microsoft.Extensions.Logging;
using NBitcoin;

namespace DeltaniumApi.Services
{
    /// <summary>An ML-DSA-87 key bound to a secp256k1 key in its on-chain profile, and the signed time it was bound.</summary>
    public sealed record DsaBinding(string Dsa, long BoundAt);

    /// <summary>
    /// The ML-DSA rule, as the Blockers apply it (Deltanium Blocker <c>PqBinding</c>): once a key has bound its ML-DSA
    /// key (profile <c>dsa</c>), every request it signs with a timestamp at least <see cref="GraceSeconds"/> after the
    /// binding needs a valid ML-DSA-87 signature by that key (<c>X-PQ-Signature</c>) as well as the ECDSA one.
    ///
    /// Central checks it before booking anything: a row the Blockers would refuse must never be booked. Bindings are
    /// read from the Blockers (GET /api/social/profile/{pk}, kept <see cref="Fresh"/>) and remembered at once when a
    /// binding ProfileUpdate passes through Central. If no Blocker answers, the last answer is used; a key never seen
    /// is taken as unbound (the Blockers still enforce the rule on chain).
    /// </summary>
    public static class PqBindings
    {
        public const long GraceSeconds = 600;
        public static readonly TimeSpan Fresh = TimeSpan.FromMinutes(2);

        private static readonly ConcurrentDictionary<string, (DsaBinding? Binding, DateTime At)> Cache = new(StringComparer.Ordinal);

        /// <summary>Reads a key's binding from the Blockers; null result = no Blocker answered. Set at startup.</summary>
        public static Func<string, Task<(bool Answered, DsaBinding? Binding)>>? Fetch { get; set; }

        /// <summary>PQ_SIGNATURE_CHECK: enforce (default), warn, or off.</summary>
        public static string Mode { get; set; } =
            (Environment.GetEnvironmentVariable("PQ_SIGNATURE_CHECK") ?? "enforce").Trim().ToLowerInvariant();

        public static string Key(string pk)
        {
            try { return new PubKey(pk.Trim()).Compress().ToHex(); }
            catch { return pk.Trim().ToLowerInvariant(); }
        }

        /// <summary>A binding Central has just forwarded: known before any Blocker has indexed it.</summary>
        public static void Remember(string pk, string dsa, long boundAt)
        {
            var k = Key(pk);
            if (Cache.TryGetValue(k, out var hit) && hit.Binding != null) return;   // bound once
            Cache[k] = (new DsaBinding(dsa, boundAt), DateTime.UtcNow);
        }

        public static void Forget() => Cache.Clear();

        public static async Task<DsaBinding?> GetAsync(string pk)
        {
            var k = Key(pk);
            var hit = Cache.TryGetValue(k, out var h) ? h : ((DsaBinding?)null, DateTime.MinValue);
            // A binding never changes: once known it is kept.
            if (hit.Item1 != null || DateTime.UtcNow - hit.Item2 < Fresh || Fetch == null) return hit.Item1;
            var (answered, binding) = await Fetch(k);
            if (!answered) return hit.Item1;
            Cache[k] = (binding, DateTime.UtcNow);
            return binding;
        }

        /// <summary>Null when the rule is met (or off), else why not. <paramref name="message"/> is the unscoped signed text.</summary>
        public static string? Check(DsaBinding? binding, string message, string timestamp, string? pqSignature)
        {
            if (binding == null) return null;
            if (!long.TryParse(timestamp, NumberStyles.Integer, CultureInfo.InvariantCulture, out var ts)) return "the signed timestamp is not a number";
            if (ts < binding.BoundAt + GraceSeconds) return null;
            if (string.IsNullOrEmpty(pqSignature)) return "this key has bound an ML-DSA key: its requests need the ML-DSA signature too (X-PQ-Signature)";
            return PqSignature.Verify(binding.Dsa, message, pqSignature) ? null : "the ML-DSA signature is not the bound key's over this request";
        }

        /// <summary>The rule for <paramref name="signer"/>'s request <paramref name="auth"/>; null when it may go ahead.</summary>
        public static async Task<string?> CheckAsync(string signer, SignedRequest? auth)
        {
            if (Mode == "off" || auth == null) return null;
            var err = Check(await GetAsync(signer), SignatureAuthHelper.BuildSignedMessage(auth.Method, auth.Path, auth.Timestamp, auth.Body),
                auth.Timestamp, auth.PqSignature);
            return Mode == "enforce" ? err : null;
        }

        /// <summary>Reads bindings from the active Blockers' social index.</summary>
        public static Func<string, Task<(bool, DsaBinding?)>> FromBlockers(IStorageService storage, IHttpClientFactory http, ILogger log) =>
            async pk =>
            {
                var client = http.CreateClient("blocker-tx");
                foreach (var node in await storage.GetActiveBlockCreatorNodesAsync())
                {
                    var endpoint = NodeAddress.Of(node.Endpoint, node.TcpEndpoint, node.PublicKey);
                    if (string.IsNullOrEmpty(endpoint)) continue;
                    try
                    {
                        using var res = await client.GetAsync($"{endpoint}/api/social/profile/{Uri.EscapeDataString(pk)}");
                        if (!res.IsSuccessStatusCode) continue;
                        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                        var r = doc.RootElement;
                        if (r.TryGetProperty("dsa", out var d) && d.ValueKind == JsonValueKind.String && d.GetString() is { Length: > 0 } dsa &&
                            r.TryGetProperty("dsaBoundAt", out var at) && at.TryGetInt64(out var boundAt))
                            return (true, new DsaBinding(dsa, boundAt));
                        return (true, null);
                    }
                    catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException)
                    {
                        log.LogWarning("ML-DSA binding lookup at {Endpoint} failed: {Error}", endpoint, ex.Message);
                    }
                }
                return (false, null);
            };
    }
}
