using System;
using System.Collections.Concurrent;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using DeltaniumApi.Services.Dltp;
using Microsoft.Extensions.Logging;

namespace DeltaniumApi.Services
{
    /// <summary>
    /// Follows live on chain (Follow/Unfollow txs signed by the follower), not at Central. Central asks the active
    /// Blockers (GET /api/social/follows/{follower}/{target}) when it needs to know, e.g. before handing out a
    /// private post's rekey. Answers are kept 30 s.
    /// </summary>
    public class ChainSocial
    {
        private static readonly ConcurrentDictionary<string, (bool Follows, DateTime At)> Cache = new(StringComparer.Ordinal);
        private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(30);

        private readonly IStorageService _storage;
        private readonly IHttpClientFactory _http;
        private readonly ILogger<ChainSocial> _log;

        public ChainSocial(IStorageService storage, IHttpClientFactory http, ILogger<ChainSocial> log)
        {
            _storage = storage;
            _http = http;
            _log = log;
        }

        /// <summary>Does <paramref name="follower"/> follow <paramref name="target"/> on chain? null when no Blocker answered.</summary>
        public async Task<bool?> FollowsAsync(string follower, string target)
        {
            var key = $"{follower.Trim().ToLowerInvariant()}|{target.Trim().ToLowerInvariant()}";
            if (Cache.TryGetValue(key, out var hit) && DateTime.UtcNow - hit.At < Ttl) return hit.Follows;
            var client = _http.CreateClient("blocker-tx");
            foreach (var node in await _storage.GetActiveBlockCreatorNodesAsync())
            {
                var endpoint = NodeAddress.Of(node.Endpoint, node.TcpEndpoint, node.PublicKey);
                if (string.IsNullOrEmpty(endpoint)) continue;
                try
                {
                    var url = $"{endpoint}/api/social/follows/{Uri.EscapeDataString(follower.Trim())}/{Uri.EscapeDataString(target.Trim())}";
                    using var res = await client.GetAsync(url);
                    if (!res.IsSuccessStatusCode) continue;
                    using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
                    var follows = doc.RootElement.GetProperty("follows").GetBoolean();
                    Cache[key] = (follows, DateTime.UtcNow);
                    return follows;
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or InvalidOperationException or System.Collections.Generic.KeyNotFoundException)
                {
                    _log.LogWarning("Follow check at {Endpoint} failed: {Error}", endpoint, ex.Message);
                }
            }
            return null;
        }

        /// <summary>
        /// Follows on chain, or (until every user has moved their follows on chain) in Central's old follows table.
        /// </summary>
        public async Task<bool> IsFollowingAsync(string follower, string target) =>
            await FollowsAsync(follower, target) == true || await _storage.IsFollowingAsync(follower, target);
    }
}
