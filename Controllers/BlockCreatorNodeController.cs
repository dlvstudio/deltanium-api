using System.Collections.Generic;
using System.Threading.Tasks;
using DeltaniumApi.Models;
using DeltaniumApi.Services;
using DeltaniumApi.Services.Dltp;
using Microsoft.AspNetCore.Mvc;
using System.Linq;
using System;
using System.IO;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

namespace DeltaniumApi.Controllers
{
    [ApiController]
    [Route("api/[controller]")]
    public class BlockCreatorNodeController : ControllerBase
    {
        private readonly KeyService _keyService;
        private readonly BlockSlotGate _slots;
        private static readonly BlockSlotGate SharedSlots = new();
        private readonly IStorageService _storageService;

        public class NodeRegistrationRequest
        {
            /// <summary>HTTPS endpoint (optional when TcpEndpoint is given).</summary>
            public string? Endpoint { get; set; }
            /// <summary>DLTP endpoint tcps://host:port (optional when Endpoint is given).</summary>
            public string? TcpEndpoint { get; set; }
            public string Voucher { get; set; }
            public string PublicKey { get; set; }
            /// <summary>Unix seconds; with Signature, proof that the registrant holds the node key.</summary>
            public long Timestamp { get; set; }
            /// <summary>Node key signature (base64 DER) over NodeRegistrationService.RegistrationMessage.</summary>
            public string? Signature { get; set; }
        }

        public class NodeRegistrationResponse
        {
            public string Id { get; set; }
            public string PublicKey { get; set; }
            public string Endpoint { get; set; }
            public string? TcpEndpoint { get; set; }
        }

        public class DecisionRequest
        {
            public string TxId { get; set; } = string.Empty;
            public string BlockerPubKey { get; set; } = string.Empty;
        }

        public class DecisionPayload
        {
            public string TxId { get; set; } = string.Empty;
            public string BlockerPubKey { get; set; } = string.Empty;
            public bool Selected { get; set; }
            public long IssuedAt { get; set; }
            public long ExpiresAt { get; set; }
            public string Nonce { get; set; } = string.Empty;
        }

        public class DecisionResponse
        {
            public DecisionPayload Decision { get; set; } = new DecisionPayload();
            public string Signature { get; set; } = string.Empty;
            public string CentralPublicKey { get; set; } = string.Empty;
            /// <summary>Central's signed statement of the API build that decided this tx; the Blocker stores it in the tx.</summary>
            public VersionAttestation? Version { get; set; }
        }

        /// <summary>Message format shared with the Blocker (Core/VersionAttestation.cs).</summary>
        public record VersionAttestation(string Service, string Version, string Commit, string PublicKey, string Signature)
        {
            public static string Message(string txId, string service, string version, string commit) =>
                $"DELTANIUM-TX-VERSION\n{txId}\n{service}\n{version}\n{commit}";
        }

        private readonly EconomicsService _econ;
        private readonly IWalletService _wallet;
        private readonly IConfiguration? _config;

        public BlockCreatorNodeController(KeyService keyService, IStorageService storageService,
            EconomicsService econ, IWalletService wallet, IConfiguration? config = null, BlockSlotGate? slots = null)
        {
            _slots = slots ?? SharedSlots;
            _keyService = keyService;
            _storageService = storageService;
            _econ = econ;
            _wallet = wallet;
            _config = config;
        }

        public class DeactivateRequest
        {
            public string PublicKey { get; set; } = "";
            public string? Reason { get; set; }
        }

        /// <summary>
        /// Admin: take a Block Creator out of selection and tx submission (key rotation, compromised key,
        /// retired node). The record is kept, marked inactive, so its old blocks still verify. Same admin
        /// auth as the wallet admin endpoints: X-SuperAdmin-Request-Signature + X-Timestamp, or X-Admin-Token.
        /// </summary>
        [HttpPost("admin/deactivate")]
        public async Task<IActionResult> AdminDeactivate()
        {
            Request.EnableBuffering();
            string body;
            using (var reader = new StreamReader(Request.Body, leaveOpen: true)) body = await reader.ReadToEndAsync();
            Request.Body.Position = 0;
            if (AdminDenied(body) is { } denied) return denied;

            var req = System.Text.Json.JsonSerializer.Deserialize<DeactivateRequest>(body,
                new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (req == null || string.IsNullOrWhiteSpace(req.PublicKey)) return BadRequest("publicKey required");

            var node = await _storageService.GetBlockCreatorNodeByPublicKeyAsync(req.PublicKey.Trim());
            if (node == null) return NotFound("Block Creator not found");
            if (!node.IsActive) return Ok(new { node.Id, node.PublicKey, node.Endpoint, isActive = false, note = "already inactive" });

            node.IsActive = false;
            await _storageService.UpdateBlockCreatorNodeAsync(node);
            Console.WriteLine($"[ADMIN] Block Creator {node.PublicKey} ({node.Endpoint}) deactivated: {req.Reason}");
            return Ok(new { node.Id, node.PublicKey, node.Endpoint, isActive = false });
        }

        /// <summary>Admin sets a Block Creator's HTTPS and/or DLTP endpoint.</summary>
        [HttpPost("admin/endpoints")]
        public async Task<IActionResult> AdminSetEndpoints()
        {
            Request.EnableBuffering();
            string body;
            using (var reader = new StreamReader(Request.Body, leaveOpen: true)) body = await reader.ReadToEndAsync();
            Request.Body.Position = 0;
            if (AdminDenied(body) is { } denied) return denied;

            var req = System.Text.Json.JsonSerializer.Deserialize<StoreNodeController.NodeEndpointsRequest>(body,
                new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true });
            if (req == null || string.IsNullOrWhiteSpace(req.PublicKey)) return BadRequest("publicKey required");
            var node = await _storageService.GetBlockCreatorNodeByPublicKeyAsync(req.PublicKey.Trim());
            if (node == null) return NotFound("Block Creator not found");
            var r = StoreNodeController.ApplyEndpoints(node.Endpoint, node.TcpEndpoint, req);
            if (!r.Ok) return BadRequest(r.Error);
            node.Endpoint = r.Https;
            node.TcpEndpoint = r.Tcp;
            await _storageService.UpdateBlockCreatorNodeAsync(node);
            return Ok(new { node.Id, node.PublicKey, endpoint = r.Https, tcpEndpoint = r.Tcp });
        }

        /// <summary>The Block Creator sets or clears its own DLTP endpoint, signed with its node key (see StoreNodeController.SelfEndpoints).</summary>
        [HttpPost("self/endpoints")]
        public async Task<IActionResult> SelfEndpoints()
        {
            Request.EnableBuffering();
            string body;
            using (var reader = new StreamReader(Request.Body, leaveOpen: true)) body = await reader.ReadToEndAsync();
            Request.Body.Position = 0;
            if (HttpContext.RequestServices.GetService(typeof(SignatureAuthHelper)) is not SignatureAuthHelper auth)
                return StatusCode(500, "auth unavailable");
            var (ok, signer, err) = await auth.ValidateAsync(Request, body, requireRegisteredUser: false);
            if (!ok) return Unauthorized(err);
            var node = await _storageService.GetBlockCreatorNodeByPublicKeyAsync(signer!.Trim());
            if (node == null || !node.IsActive) return NotFound("not an active registered Block Creator");
            var r = StoreNodeController.ApplySelfEndpoint(node.Endpoint, node.TcpEndpoint, body, HttpContext?.Connection.RemoteIpAddress);
            if (!r.Ok) return BadRequest(r.Error);
            if (r.Tcp != node.TcpEndpoint)
            {
                node.TcpEndpoint = r.Tcp;
                await _storageService.UpdateBlockCreatorNodeAsync(node);
            }
            return Ok(new { node.Id, node.PublicKey, endpoint = node.Endpoint, tcpEndpoint = r.Tcp });
        }

        private IActionResult? AdminDenied(string body)
        {
            if (Request.Headers.TryGetValue("X-SuperAdmin-Request-Signature", out var saSig) &&
                Request.Headers.TryGetValue("X-Timestamp", out var tsHeader) &&
                long.TryParse(tsHeader.FirstOrDefault(), out var ts))
            {
                if ((DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeSeconds(ts)).Duration() > SignatureAuthHelper.MaxClockSkew)
                    return Unauthorized("Admin timestamp expired");
                var message = SignatureAuthHelper.BuildSignedMessage(Request.Method, $"{Request.Path}{Request.QueryString}", tsHeader.First()!, body);
                var superPk = _keyService.GetSuperAdminPublicKey();
                if (!_keyService.VerifySignature(superPk, message, saSig.FirstOrDefault() ?? ""))
                    return Unauthorized("Invalid Super Admin request signature");
                if (!SignatureAuthHelper.TryConsumeSignature("superadmin:" + superPk, message))
                    return Unauthorized("Request already used (replayed signature)");
                return null;
            }

            var adminToken = _config?["InternalApi:AdminToken"] is { Length: > 0 } t ? t : Environment.GetEnvironmentVariable("ADMIN_API_TOKEN");
            if (!string.IsNullOrWhiteSpace(adminToken) && Request.Headers.TryGetValue("X-Admin-Token", out var gotAdmin) &&
                System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(
                    System.Text.Encoding.UTF8.GetBytes(gotAdmin.FirstOrDefault() ?? ""), System.Text.Encoding.UTF8.GetBytes(adminToken)))
                return null;

            return Unauthorized("Admin authorization required (X-SuperAdmin-Request-Signature or X-Admin-Token)");
        }

        /// <summary>
        /// Canonical string Central signs for a block slot. Anchor fields are appended only when present
        /// so blockers running the pre-anchor format keep verifying.
        /// </summary>
        public static string BlockSlotSignString(BlockSlotPayload p)
        {
            var s = $"BLOCK_SLOT|{p.BlockerPubKey}|{p.IssuedAt}|{p.ExpiresAt}|{p.Nonce}|{p.Granted}";
            if (!string.IsNullOrEmpty(p.LedgerRoot))
                s += $"|{p.LedgerAnchorSeq}|{p.LedgerRoot}|{p.BalancesRoot}";
            if (!string.IsNullOrEmpty(p.PreviousId))
                s += $"|at:{p.SlotHeight}:{p.PreviousId}";
            return s;
        }

        /// <summary>
        /// Ask to join (see NodeRegistrationService): signed with the node key, checked voucher, then 202 with the
        /// registration fee to pay. The node becomes active after the Super Admin approves the fee and it answers.
        /// </summary>
        [HttpPost("register")]
        public async Task<IActionResult> Register([FromBody] NodeRegistrationRequest request)
        {
            if (HttpContext?.RequestServices.GetService(typeof(NodeRegistrationService)) is not NodeRegistrationService regs)
                return StatusCode(500, "registration unavailable");
            var r = await regs.SubmitAsync("blocker", request.Endpoint, request.TcpEndpoint, request.Voucher, request.PublicKey,
                request.Timestamp, request.Signature, HttpContext.Connection.RemoteIpAddress);
            if (r.Registration == null) return StatusCode(r.Status, r.Error);
            var config = (Microsoft.Extensions.Configuration.IConfiguration)HttpContext.RequestServices.GetService(typeof(Microsoft.Extensions.Configuration.IConfiguration))!;
            return StatusCode(202, NodeRegistrationController.PublicView(r.Registration, config));
        }

        [HttpPost("decision")]
        public async Task<ActionResult<DecisionResponse>> GetDecision([FromBody] DecisionRequest request)
        {
            if (string.IsNullOrWhiteSpace(request.TxId))
                return BadRequest("TxId is required");
            if (string.IsNullOrWhiteSpace(request.BlockerPubKey))
                return BadRequest("BlockerPubKey is required");

            var nodes = await _storageService.GetActiveBlockCreatorNodesAsync();
            if (nodes.Count == 0)
                return BadRequest("No active blockers");

            // Any active Block Creator may take the tx into its pool. (This was a coin flip per request: with two Block
            // Creators both could lose it and the tx was lost.) Blocks stay single-writer through BlockSlotGate, and a
            // Blocker drops a tx from its pool once a peer's block holds it, so a tx cannot land twice.
            var isSelected = nodes.Any(n => string.Equals(n.PublicKey, request.BlockerPubKey, StringComparison.OrdinalIgnoreCase));

            var issuedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var expiresAt = issuedAt + 60;
            var payload = new DecisionPayload
            {
                TxId = request.TxId,
                BlockerPubKey = request.BlockerPubKey,
                Selected = isSelected,
                IssuedAt = issuedAt,
                ExpiresAt = expiresAt,
                Nonce = Guid.NewGuid().ToString("N")
            };

            var toSign = $"DECISION|{payload.TxId}|{payload.BlockerPubKey}|{payload.Selected}|{payload.IssuedAt}|{payload.ExpiresAt}|{payload.Nonce}";
            var signature = _keyService.SignDecision(toSign);

            var centralPublicKey = _keyService.GetCentralPublicKey();
            return new DecisionResponse
            {
                Decision = payload,
                Signature = signature,
                CentralPublicKey = centralPublicKey,
                Version = new VersionAttestation("api", BuildInfo.Version, BuildInfo.Commit, centralPublicKey,
                    _keyService.SignDecision(VersionAttestation.Message(payload.TxId, "api", BuildInfo.Version, BuildInfo.Commit)))
            };
        }

        [HttpGet("decision-key")]
        public ActionResult GetDecisionKey()
        {
            return Ok(new { publicKey = _keyService.GetCentralPublicKey() });
        }

        public class BlockSlotRequest
        {
            public string BlockerPubKey { get; set; } = string.Empty;
            /// <summary>The Block Creator's chain tip, signed with its node key (with Timestamp): the slot is for the block after it.</summary>
            public long? TipHeight { get; set; }
            public string? TipId { get; set; }
            public long Timestamp { get; set; }
            public string? Signature { get; set; }
        }

        /// <summary>What a Block Creator signs to ask for the slot after its tip (network-scoped).</summary>
        public static string SlotRequestMessage(string publicKey, long tipHeight, string tipId, long timestamp) =>
            $"BLOCK_SLOT_REQUEST|{publicKey.Trim()}|{tipHeight}|{tipId}|{timestamp}";

        public class BlockSlotPayload
        {
            public string BlockerPubKey { get; set; } = string.Empty;
            public long IssuedAt { get; set; }
            public long ExpiresAt { get; set; }
            public string Nonce { get; set; } = string.Empty;
            public bool Granted { get; set; }
            /// <summary>TOKENOMICS_V2 §11: wallet ledger anchor to embed in the block (granted slots only).</summary>
            public long LedgerAnchorSeq { get; set; }
            public string LedgerRoot { get; set; } = string.Empty;
            public string BalancesRoot { get; set; } = string.Empty;
            /// <summary>The block this slot is for: its height and the id of the block it extends (empty: not bound).</summary>
            public long SlotHeight { get; set; }
            public string PreviousId { get; set; } = string.Empty;
        }

        public class BlockSlotResponse
        {
            public BlockSlotPayload Payload { get; set; } = new BlockSlotPayload();
            public string Signature { get; set; } = string.Empty;
            public string CentralPublicKey { get; set; } = string.Empty;
        }

        /// <summary>Request authorization to create the next block. Central signs the slot grant; Blocker must verify the signature with trusted Central pubkey.</summary>
        [HttpPost("block-slot")]
        public async Task<ActionResult<BlockSlotResponse>> RequestBlockSlot([FromBody] BlockSlotRequest request)
        {
            if (string.IsNullOrWhiteSpace(request.BlockerPubKey))
                return BadRequest("BlockerPubKey is required");

            var nodes = await _storageService.GetActiveBlockCreatorNodesAsync();
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

            // A signed tip binds the slot to the block after it; unsigned requests (older Block Creators) are not bound.
            long? tipHeight = null;
            string? tipId = null;
            if (request.TipHeight != null && !string.IsNullOrWhiteSpace(request.TipId) && !string.IsNullOrWhiteSpace(request.Signature))
            {
                if (!nodes.Any(n => string.Equals(n.PublicKey, request.BlockerPubKey, StringComparison.OrdinalIgnoreCase)))
                    return Unauthorized("Not an active Block Creator");
                if (Math.Abs(now - request.Timestamp) > 120)
                    return Unauthorized("Slot request timestamp too far from now");
                if (!_keyService.VerifySignature(request.BlockerPubKey,
                        SlotRequestMessage(request.BlockerPubKey, request.TipHeight.Value, request.TipId!, request.Timestamp), request.Signature!))
                    return Unauthorized("Bad slot request signature");
                tipHeight = request.TipHeight;
                tipId = request.TipId!.Trim();
            }

            await _wallet.EnsureReadyAsync();
            var (granted, response) = await _slots.GrantAsync(request.BlockerPubKey, tipHeight, tipId, now,
                async () => (await _econ.PickBlockerAsync(nodes))?.PublicKey,   // v2 §8: weighted by (bond + 1) × uptime
                async (height, previousId) =>
                {
                    var payload = NewSlotPayload(request.BlockerPubKey, granted: true);
                    if (previousId != null) { payload.SlotHeight = height!.Value; payload.PreviousId = previousId; }
                    // v2 §11 phase A: anchor the wallet ledger into this block; §5: pay pending tx fees to this blocker.
                    var anchor = await _econ.CreateAnchorAsync(request.BlockerPubKey);
                    payload.LedgerAnchorSeq = anchor.Seq;
                    payload.LedgerRoot = anchor.LedgerRoot;
                    payload.BalancesRoot = anchor.BalancesRoot;
                    await _econ.PayoutBlockerPoolAsync(request.BlockerPubKey);
                    return (Signed(payload), payload.ExpiresAt);
                });
            return granted ? (BlockSlotResponse)response! : Signed(NewSlotPayload(request.BlockerPubKey, granted: false));
        }

        private static BlockSlotPayload NewSlotPayload(string blocker, bool granted)
        {
            var issuedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            return new BlockSlotPayload
            {
                BlockerPubKey = blocker, IssuedAt = issuedAt, ExpiresAt = issuedAt + 120, Nonce = Guid.NewGuid().ToString("N"), Granted = granted
            };
        }

        private BlockSlotResponse Signed(BlockSlotPayload payload) => new()
        {
            Payload = payload,
            Signature = _keyService.SignDecision(BlockSlotSignString(payload)),
            CentralPublicKey = _keyService.GetCentralPublicKey()
        };

        [HttpGet("list")]
        public async Task<ActionResult<List<BlockCreatorNode>>> ListNodes()
        {
            // Only Block Creators that answered recently (see NodeOnline).
            return NodeOnline.Filter(await _storageService.GetActiveBlockCreatorNodesAsync(), n => n.LastSeen, _config);
        }
    }
}











