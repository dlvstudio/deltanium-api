using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;

namespace DeltaniumApi.Services
{
    /// <summary>
    /// Per-client request limits for the public API: each rule allows N requests a minute per client IP, the first
    /// rule matching a request applies. Requests from this host itself (the Store, Central or Blocker next door) are
    /// not limited; requests a DLTP proxy on this host forwards count against the caller it names in X-Dltp-Client.
    /// RATE_LIMIT=off turns it off; RATE_LIMIT_&lt;RULE&gt;=n changes a rule's number (e.g. RATE_LIMIT_READS=6000).
    /// </summary>
    public static class ClientRateLimits
    {
        public sealed record Rule(string Name, int PerMinute, Func<HttpRequest, bool> Applies);

        public const string ClientHeader = "X-Dltp-Client";

        public static bool Enabled(Func<string, string?> env) =>
            !string.Equals(env("RATE_LIMIT")?.Trim(), "off", StringComparison.OrdinalIgnoreCase);

        public static IReadOnlyList<Rule> WithOverrides(IEnumerable<Rule> rules, Func<string, string?> env) =>
            rules.Select(r => int.TryParse(env("RATE_LIMIT_" + r.Name.ToUpperInvariant()), out var n) && n > 0 ? r with { PerMinute = n } : r).ToList();

        public static IServiceCollection AddClientRateLimits(this IServiceCollection services, IReadOnlyList<Rule> rules,
            Func<IPAddress, bool>? isThisHost = null)
        {
            var local = isThisHost ?? IsThisHost;
            return services.AddRateLimiter(o =>
            {
                o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
                o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
                {
                    var client = ClientOf(ctx, local);
                    var rule = client == null ? null : rules.FirstOrDefault(r => r.Applies(ctx.Request));
                    if (rule == null) return RateLimitPartition.GetNoLimiter("");
                    return RateLimitPartition.GetFixedWindowLimiter($"{rule.Name}|{client}", _ => new FixedWindowRateLimiterOptions
                    {
                        PermitLimit = rule.PerMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0, AutoReplenishment = true
                    });
                });
                o.OnRejected = async (ctx, ct) =>
                {
                    ctx.HttpContext.Response.Headers.RetryAfter = "60";
                    await ctx.HttpContext.Response.WriteAsJsonAsync(new { error = "Too many requests from this address; try again in a minute." }, ct);
                };
            });
        }

        /// <summary>The client a request counts against; null for this host's own services (not limited).</summary>
        public static string? ClientOf(HttpContext ctx, Func<IPAddress, bool> isThisHost)
        {
            var ip = ctx.Connection.RemoteIpAddress;
            if (ip == null) return null;
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            if (!isThisHost(ip)) return ip.ToString();
            // From this host: a DLTP proxy names the caller; anything else is a neighbour service.
            var named = ctx.Request.Headers[ClientHeader].ToString().Trim();
            return IPAddress.TryParse(named, out var caller) ? (caller.IsIPv4MappedToIPv6 ? caller.MapToIPv4() : caller).ToString() : null;
        }

        private static HashSet<IPAddress>? _own;
        private static DateTime _ownAt;

        public static bool IsThisHost(IPAddress ip)
        {
            if (IPAddress.IsLoopback(ip)) return true;
            if (_own == null || DateTime.UtcNow - _ownAt > TimeSpan.FromMinutes(5))
            {
                try
                {
                    _own = NetworkInterface.GetAllNetworkInterfaces()
                        .SelectMany(n => n.GetIPProperties().UnicastAddresses.Select(u => u.Address)).ToHashSet();
                }
                catch { _own ??= new HashSet<IPAddress>(); }
                _ownAt = DateTime.UtcNow;
            }
            return _own.Contains(ip);
        }

        public static bool IsWrite(HttpRequest r) => !HttpMethods.IsGet(r.Method) && !HttpMethods.IsHead(r.Method) && !HttpMethods.IsOptions(r.Method);
        public static bool PathIs(HttpRequest r, string path) => r.Path.Equals(path, StringComparison.OrdinalIgnoreCase);
        public static bool PathStarts(HttpRequest r, string prefix) => r.Path.StartsWithSegments(prefix, StringComparison.OrdinalIgnoreCase);
    }
}

namespace DeltaniumApi.Services
{
    /// <summary>Central's limits, per client IP a minute. The first rule that matches applies.</summary>
    public static class CentralRateLimits
    {
        private static readonly string[] SignUps = { "/api/user/register", "/api/blockcreatornode/register", "/api/storenode/register" };

        public static readonly ClientRateLimits.Rule[] Rules =
        {
            // Each call sends an e-mail: keep it to a trickle.
            new("email", 10, r => ClientRateLimits.IsWrite(r) && ClientRateLimits.PathStarts(r, "/api/email")),
            new("signups", 20, r => ClientRateLimits.IsWrite(r) && SignUps.Any(p => ClientRateLimits.PathIs(r, p))),
            new("writes", 600, ClientRateLimits.IsWrite),
            new("reads", 3000, _ => true),
        };
    }
}
