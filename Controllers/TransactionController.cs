using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DeltaniumApi.Models;
using DeltaniumApi.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;

namespace DeltaniumApi.Controllers
{
    [ApiController]
    [Route("api/tx")]
    public class TransactionController : ControllerBase
    {
        private readonly IStorageService _storageService;
        private readonly KeyService _keyService;
        private readonly SignatureAuthHelper _auth;
        private readonly IConfiguration _config;
        private readonly EconomicsService _econ;
        private readonly IWalletService _wallet;
        private readonly IBlockerTxSubmitter? _blockerTx;

        public TransactionController(
            IStorageService storageService,
            KeyService keyService,
            SignatureAuthHelper auth,
            IConfiguration config,
            EconomicsService econ,
            IWalletService wallet,
            IBlockerTxSubmitter? blockerTx = null)
        {
            _blockerTx = blockerTx;
            _econ = econ;
            _wallet = wallet;
            _storageService = storageService;
            _keyService = keyService;
            _auth = auth;
            _config = config;
        }

        [HttpPost("submit")]
        public async Task<ActionResult> Submit()
        {
            Request.EnableBuffering();
            using var reader = new StreamReader(Request.Body);
            var body = await reader.ReadToEndAsync();
            Request.Body.Position = 0;

            var (ok, callerPk, err) = await _auth.ValidateAsync(Request, body);
            if (!ok) return Unauthorized(err);

            BlockchainTransaction? tx;
            try
            {
                tx = System.Text.Json.JsonSerializer.Deserialize<BlockchainTransaction>(body,
                    new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            }
            catch (System.Text.Json.JsonException ex)
            {
                return BadRequest($"Invalid transaction: {ex.Message} (fee is a whole number of D)");
            }
            if (tx == null) return BadRequest("Transaction body is required");
            if (string.IsNullOrWhiteSpace(tx.Type)) return BadRequest("Type is required");
            if (string.IsNullOrWhiteSpace(tx.From)) return BadRequest("From is required");

            if (!string.Equals(callerPk, tx.From, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(SignatureAuthHelper.NormalizePubKey(callerPk!), SignatureAuthHelper.NormalizePubKey(tx.From), StringComparison.OrdinalIgnoreCase))
            {
                return Forbid();
            }

            if (string.IsNullOrWhiteSpace(tx.Signature) ||
                !_keyService.VerifySignature(tx.From, $"{tx.Type}:{tx.From}:{tx.Timestamp}:{tx.Id}", tx.Signature))
            {
                // Accept request-auth as primary; tx.Signature optional for legacy clients
                // but From must match authenticated caller (already checked).
            }

            var normalizedType = NormalizeType(tx.Type);
            if (string.IsNullOrWhiteSpace(normalizedType))
                return BadRequest("Unsupported transaction type");

            tx.Type = normalizedType;
            if (string.IsNullOrWhiteSpace(tx.Id))
                tx.Id = Guid.NewGuid().ToString("N");
            if (tx.Timestamp <= 0)
                tx.Timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

            // TOKENOMICS_V2 §5: the sender pays the tx fee (no sponsored txs; TopUp is refused here, Central issues it).
            // The fee is taken with the sender's signature: the signed body names the tx id and the fee they agree to.
            decimal? signedFee = null;
            try
            {
                using var doc = System.Text.Json.JsonDocument.Parse(body);
                foreach (var p in doc.RootElement.EnumerateObject())
                    if (string.Equals(p.Name, "fee", StringComparison.OrdinalIgnoreCase) &&
                        decimal.TryParse(p.Value.ValueKind == System.Text.Json.JsonValueKind.String ? p.Value.GetString() : p.Value.GetRawText(),
                            System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var f))
                        signedFee = f;
            }
            catch (System.Text.Json.JsonException) { }
            var idSigned = !string.IsNullOrEmpty(tx.Id) && body.Contains($"\"{tx.Id}\"", StringComparison.Ordinal);
            var social = SocialNetworkTx.IsSocial(tx.Type);
            if (social)
            {
                // Checked before the fee is taken: the Blockers would refuse it anyway.
                var why = SocialNetworkTx.Check(tx.Type, tx.From, tx.To, body, _keyService.ValidatePublicKey);
                if (why != null) return BadRequest(new { error = why });
                if (!idSigned) return BadRequest(new { error = "The signed tx must carry its own id" });
                // Hybrid signatures: a bound key's request needs its ML-DSA signature; binding one needs a signature by it.
                var signed = SignedRequest.Of(Request, body);
                if (await PqBindings.CheckAsync(tx.From, signed) is { } pqError) return BadRequest(new { error = pqError });
                if (SocialNetworkTx.DsaOf(body) is { } dsa)
                {
                    if (!PqSignature.Verify(dsa, SignatureAuthHelper.BuildSignedMessage("POST", SocialNetworkTx.SubmitPath, signed.Timestamp, body), signed.PqSignature))
                        return BadRequest(new { error = "Setting dsa needs an ML-DSA signature by that key (X-PQ-Signature)" });
                    if (await PqBindings.GetAsync(tx.From) is { } bound && bound.Dsa != dsa)
                        return BadRequest(new { error = "This key already bound another ML-DSA key; it cannot be replaced" });
                }
            }
            // Moving one's old Central profile or follows onto the chain is free, once.
            var freeMigration = social && await _econ.IsFreeSocialMigrationAsync(tx.Type, tx.From, tx.To);
            var fee = freeMigration
                ? (Ok: true, Status: 200, Error: "", Fee: 0m, Payer: (string?)null)
                : await _econ.ChargeTxFeeAsync(tx.Type, tx.From, tx.Id, signedFee, SignedRequest.Of(Request, body), idSigned);
            if (!fee.Ok) return StatusCode(fee.Status, new { error = fee.Error, fee = fee.Fee });
            tx.Fee = (long)Math.Ceiling(fee.Fee);
            if (social && _blockerTx != null)
            {
                // On chain through every Blocker, with the user's own signed request (Central keeps no copy).
                var pq = Request.Headers["X-PQ-Signature"].ToString();
                var (sent, detail) = await _blockerTx.SubmitAsync(SocialNetworkTx.BuildSubmitBody(tx.Id, tx.Type, tx.From, tx.To, fee.Fee,
                    Request.Headers["X-Timestamp"].ToString(), body, Request.Headers["X-Signature"].ToString(), pq.Length > 0 ? pq : null));
                if (sent && SocialNetworkTx.DsaOf(body) is { } bound &&
                    long.TryParse(Request.Headers["X-Timestamp"].ToString(), out var boundAt))
                    PqBindings.Remember(tx.From, bound, boundAt);
                if (sent && freeMigration) await _econ.MarkSocialMigratedAsync(tx.Type, tx.From, tx.To);
                if (sent && tx.Type == "Unfollow" && !string.IsNullOrWhiteSpace(tx.To))
                {
                    // Gone at once from Central's old table too, and no more rekeys to this author's posts.
                    await _storageService.UnfollowUserAsync(tx.From.Trim(), tx.To.Trim());
                    await _storageService.RevokeRekeysForFollowerAsync(tx.To.Trim(), tx.From.Trim());
                }
                return Ok(new { status = sent ? "submitted" : "not_submitted", tx.Id, tx.Type, fee = fee.Fee, feePaidBy = fee.Payer, network = detail });
            }

            await _storageService.AddTransactionAsync(tx);
            return Ok(new { status = "queued", tx.Id, tx.Type, fee = fee.Fee, feePaidBy = fee.Payer });
        }

        /// <summary>
        /// A Blocker takes pending transactions off the queue (they are marked delivered, so a caller can empty
        /// the queue). Only an active registered Blocker may do it: the request is signed with the Blocker's node
        /// key (X-User-PubKey, X-Timestamp, X-Signature, the SignatureAuthHelper format) and each signed request
        /// is used once. The shared X-Internal-Token, which every node operator holds, no longer opens it.
        /// </summary>
        [HttpPost("pull")]
        public async Task<ActionResult<List<BlockchainTransaction>>> Pull([FromQuery] int limit = 50, [FromQuery] string? blockerPubKey = null)
        {
            var body = await ReadBodyAsync();
            var (ok, signer, err) = await _auth.ValidateAsync(Request, body);
            if (!ok) return Unauthorized(err);

            var blocker = (await _storageService.GetActiveBlockCreatorNodesAsync())
                .FirstOrDefault(b => SamePubKey(b.PublicKey, signer!));
            if (blocker == null) return StatusCode(403, "Only an active registered Blocker can pull transactions");
            if (!string.IsNullOrWhiteSpace(blockerPubKey) && !SamePubKey(blockerPubKey, signer!))
                return StatusCode(403, "blockerPubKey does not match the signer");

            if (limit <= 0) limit = 50;
            if (limit > 500) limit = 500;
            var txs = await _storageService.PullPendingTransactionsAsync(limit);
            return Ok(txs);
        }

        private async Task<string> ReadBodyAsync()
        {
            Request.EnableBuffering();
            using var reader = new StreamReader(Request.Body, leaveOpen: true);
            var body = await reader.ReadToEndAsync();
            Request.Body.Position = 0;
            return body;
        }

        private static bool SamePubKey(string a, string b) =>
            string.Equals(SignatureAuthHelper.NormalizePubKey(a.Trim()), SignatureAuthHelper.NormalizePubKey(b.Trim()), StringComparison.OrdinalIgnoreCase);

        private static string NormalizeType(string input)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                { "userregistration", "UserRegistration" },
                { "user_registration", "UserRegistration" },
                { "follow", "Follow" },
                { "profileupdate", "ProfileUpdate" },
                { "profile_update", "ProfileUpdate" },
                { "unfollow", "Unfollow" },
                { "createpost", "CreatePost" },
                { "create_post", "CreatePost" },
                { "react", "React" },
                { "comment", "Comment" },
                { "noderegistration", "NodeRegistration" },
                { "node_registration", "NodeRegistration" },
                { "storageoperation", "StorageOperation" },
                { "storage_operation", "StorageOperation" },
                { "transfer", "Transfer" },
                { "donate", "Donate" },
                { "topup", "TopUp" },
                { "top_up", "TopUp" }
            };

            var key = input.Trim();
            if (map.TryGetValue(key, out var normalized))
                return normalized;

            var allowed = new HashSet<string>
            {
                "UserRegistration", "Follow", "Unfollow", "CreatePost", "React", "Comment",
                "NodeRegistration", "StorageOperation", "Transfer", "Donate", "TopUp"
            };
            return allowed.Contains(input) ? input : "";
        }
    }
}
