using System;

namespace DeltaniumApi.Models
{
    public class WalletAccount
    {
        public string PublicKey { get; set; } = "";
        public decimal Balance { get; set; }
        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
    }

    public class WalletLedgerEntry
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string? FromPublicKey { get; set; }
        public string? ToPublicKey { get; set; }
        public decimal Amount { get; set; }
        /// <summary>topup | transfer | fee | genesis | adjustment</summary>
        public string Kind { get; set; } = "transfer";
        public string? RefId { get; set; }
        public string? Memo { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        /// <summary>
        /// JSON of the owner's signed request (<see cref="SignedRequest"/>) on a row that takes D out of a user's
        /// account; published with the row so a Blocker can check the owner agreed. Not part of the row's leaf.
        /// </summary>
        public string? Auth { get; set; }
    }

    /// <summary>
    /// A user's own signed HTTP request (X-Timestamp, X-Signature over METHOD + PATH + TIMESTAMP + sha256hex(BODY),
    /// network-scoped). It is the user's consent to what the body names; every debit of their D carries it.
    /// </summary>
    /// <summary>A user's signed request: the ECDSA signature and, once the key has bound an ML-DSA key, its ML-DSA-87
    /// signature over the same text (<c>X-PQ-Signature</c>, see PqBindings).</summary>
    public sealed record SignedRequest(string Method, string Path, string Timestamp, string Body, string Signature, string? PqSignature = null)
    {
        public string ToJson()
        {
            var d = new Dictionary<string, string>
            {
                ["method"] = Method, ["path"] = Path, ["timestamp"] = Timestamp, ["body"] = Body, ["signature"] = Signature
            };
            if (!string.IsNullOrEmpty(PqSignature)) d["pqSignature"] = PqSignature;
            return System.Text.Json.JsonSerializer.Serialize(d);
        }

        public static SignedRequest? FromJson(string? json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            var d = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            return d == null ? null : new SignedRequest(d.GetValueOrDefault("method", ""), d.GetValueOrDefault("path", ""),
                d.GetValueOrDefault("timestamp", ""), d.GetValueOrDefault("body", ""), d.GetValueOrDefault("signature", ""),
                d.GetValueOrDefault("pqSignature"));
        }

        /// <summary>The request being served, as the user signed it (path with query, raw body).</summary>
        public static SignedRequest Of(Microsoft.AspNetCore.Http.HttpRequest r, string body) =>
            new(r.Method, $"{r.Path}{r.QueryString}", r.Headers["X-Timestamp"].ToString(), body, r.Headers["X-Signature"].ToString(),
                r.Headers["X-PQ-Signature"].ToString() is { Length: > 0 } pq ? pq : null);
    }

    public class TopUpOrder
    {
        public string Id { get; set; } = Guid.NewGuid().ToString("N");
        public string BuyerPublicKey { get; set; } = "";
        public decimal FiatAmountVnd { get; set; }
        public decimal FeePercent { get; set; }
        public decimal DCredited { get; set; }
        public decimal PlatformFiatVnd { get; set; }
        /// <summary>
        /// v2: fiat moved into the segregated backing reserve (= D credited × VndPerD).
        /// </summary>
        public decimal NetworkReserveFiatVnd { get; set; }
        /// <summary>transfer | card | iap (TOKENOMICS_V2 §3).</summary>
        public string Channel { get; set; } = "transfer";
        /// <summary>pending | completed | cancelled</summary>
        public string Status { get; set; } = "pending";
        /// <summary>Network TopUp tx id (equals Id when submitted to blockers).</summary>
        public string? NetworkTxId { get; set; }
        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
        public DateTime? CompletedAt { get; set; }
    }
}
