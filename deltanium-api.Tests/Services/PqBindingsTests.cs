using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using DeltaniumApi.Models;
using DeltaniumApi.Services;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using NBitcoin;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;
using Xunit;

namespace deltanium_api.Tests.Services
{
    /// <summary>Central applies the Blockers' ML-DSA rule before booking: a bound key's debit needs X-PQ-Signature too.</summary>
    public class PqBindingsTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "deltanium-pq-" + Guid.NewGuid().ToString("N"));
        private const long T0 = 1_800_000_000;

        public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

        private static (string Dsa, MLDsaPrivateKeyParameters Sk) NewKey()
        {
            var g = new MLDsaKeyPairGenerator();
            g.Init(new MLDsaKeyGenerationParameters(new SecureRandom(), MLDsaParameters.ml_dsa_87));
            var kp = g.GenerateKeyPair();
            return (Convert.ToBase64String(((MLDsaPublicKeyParameters)kp.Public).GetEncoded()), (MLDsaPrivateKeyParameters)kp.Private);
        }

        private static string Sign(MLDsaPrivateKeyParameters sk, string message)
        {
            var m = Encoding.UTF8.GetBytes(NetworkScope.Scope(message));
            var s = new MLDsaSigner(MLDsaParameters.ml_dsa_87, deterministic: false);
            s.Init(true, new ParametersWithContext(sk, PqSignature.Context));
            s.BlockUpdate(m, 0, m.Length);
            return Convert.ToBase64String(s.GenerateSignature());
        }

        private static SignedRequest Transfer(string to, decimal amount, long ts, MLDsaPrivateKeyParameters? pq)
        {
            var body = $"{{\"toPublicKey\":\"{to}\",\"amount\":{amount}}}";
            var message = SignatureAuthHelper.BuildSignedMessage("POST", "/api/wallet/transfer", ts.ToString(), body);
            return new SignedRequest("POST", "/api/wallet/transfer", ts.ToString(), body, "ecdsa==", pq == null ? null : Sign(pq, message));
        }

        [Fact]
        public void The_rule_matches_the_Blockers()
        {
            var (dsa, sk) = NewKey();
            var (_, other) = NewKey();
            var b = new DsaBinding(dsa, T0);
            string? Check(SignedRequest r) => PqBindings.Check(b, SignatureAuthHelper.BuildSignedMessage(r.Method, r.Path, r.Timestamp, r.Body), r.Timestamp, r.PqSignature);
            PqBindings.Check(null, "x", "1", null).Should().BeNull();
            Check(Transfer("bob", 1, T0 + PqBindings.GraceSeconds - 1, null)).Should().BeNull();
            Check(Transfer("bob", 1, T0 + PqBindings.GraceSeconds, null)).Should().Contain("X-PQ-Signature");
            Check(Transfer("bob", 1, T0 + 3600, other)).Should().Contain("not the bound key's");
            Check(Transfer("bob", 1, T0 + 3600, sk)).Should().BeNull();
        }

        [Fact]
        public void The_ML_DSA_signature_travels_with_the_signed_request()
        {
            var (_, sk) = NewKey();
            var r = Transfer("bob", 2, T0, sk);
            var json = r.ToJson();
            json.Should().Contain("\"pqSignature\"");
            SignedRequest.FromJson(json).Should().Be(r);
            new SignedRequest("POST", "/p", "1", "{}", "s").ToJson().Should().NotContain("pqSignature");   // rows as before
            SocialNetworkTx.WithPq(new Dictionary<string, object>(), null).Should().BeEmpty();
        }

        [Fact]
        public async Task A_bound_keys_debit_without_its_ML_DSA_signature_is_not_booked()
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Economics:DataDir"] = _dir, ["Economics:EnforceFees"] = "true", ["Economics:HardCap"] = "10000000000000",
            }).Build();
            var wallet = new WalletService(config);
            await wallet.EnsureReadyAsync();
            var alice = new Key().PubKey.ToHex();
            var bob = new Key().PubKey.ToHex();
            (await wallet.ApplyMovesAsync(new[] { new LedgerMove(wallet.TreasuryKey, alice, 10m, "test") }, null)).Ok.Should().BeTrue();

            var (dsa, sk) = NewKey();
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            PqBindings.Remember(alice, dsa, now - 3600);

            var r = await wallet.TransferAsync(alice, bob, 1m, auth: Transfer(bob, 1m, now, null));
            r.Ok.Should().BeFalse();
            r.Error.Should().Contain("ML-DSA");
            (await wallet.GetBalanceAsync(alice)).Should().Be(10m);
            (await wallet.TransferAsync(alice, bob, 1m, auth: Transfer(bob, 1m, now, sk))).Ok.Should().BeTrue();
            (await wallet.GetBalanceAsync(bob)).Should().Be(1m);

            // Someone with no binding is not affected.
            (await wallet.TransferAsync(bob, alice, 0.5m, auth: Transfer(alice, 0.5m, now, null))).Ok.Should().BeTrue();
        }

        [Fact]
        public void A_profile_dsa_must_be_an_ML_DSA_87_key()
        {
            var (dsa, _) = NewKey();
            string Body(string d) => $"{{\"id\":\"p\",\"type\":\"ProfileUpdate\",\"from\":\"a\",\"data\":{{\"profile\":{{\"name\":\"A\",\"dsa\":\"{d}\"}}}}}}";
            SocialNetworkTx.Check("ProfileUpdate", "a", null, Body(dsa), _ => true).Should().BeNull();
            SocialNetworkTx.Check("ProfileUpdate", "a", null, Body(Convert.ToBase64String(new byte[10])), _ => true).Should().Contain("2592");
            SocialNetworkTx.DsaOf(Body(dsa)).Should().Be(dsa);
            SocialNetworkTx.DsaOf("{\"data\":{\"profile\":{\"name\":\"A\"}}}").Should().BeNull();
        }
    }
}
