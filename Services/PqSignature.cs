using System;
using System.Text;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace DeltaniumApi.Services
{
    /// <summary>
    /// The quantum-safe half of a user's request signature: ML-DSA-87 (FIPS 204, category 5), next to the secp256k1
    /// ECDSA signature over the same request.
    ///
    /// The App signs the same text as ECDSA (<c>METHOD + PATH + TIMESTAMP + sha256hex(BODY)</c>, network-scoped) with
    /// pure ML-DSA-87 and the FIPS 204 context <see cref="Context"/>, and sends it base64 in <c>X-PQ-Signature</c>. Its
    /// ML-DSA key comes from the recovery phrase and is published as <c>dsa</c> in the key's on-chain profile. Once bound,
    /// the key's requests need both signatures (<see cref="PqBindings"/>).
    /// </summary>
    public static class PqSignature
    {
        public const int PublicKeyBytes = 2592, SignatureBytes = 4627;
        public static readonly byte[] Context = Encoding.ASCII.GetBytes("deltanium/request v1");

        /// <summary>True when <paramref name="signatureBase64"/> is <paramref name="dsaBase64"/>'s ML-DSA-87 signature over
        /// the network-scoped <paramref name="message"/>. Never throws.</summary>
        public static bool Verify(string? dsaBase64, string message, string? signatureBase64) =>
            VerifyRaw(dsaBase64, Encoding.UTF8.GetBytes(NetworkScope.Scope(message)), signatureBase64, Context);

        /// <summary>Pure ML-DSA-87 verification of raw bytes with a FIPS 204 context (tests use it with NIST's vectors).</summary>
        public static bool VerifyRaw(string? dsaBase64, byte[] message, string? signatureBase64, byte[] context)
        {
            try
            {
                if (string.IsNullOrEmpty(dsaBase64) || string.IsNullOrEmpty(signatureBase64)) return false;
                var pk = Convert.FromBase64String(dsaBase64);
                var sig = Convert.FromBase64String(signatureBase64);
                if (pk.Length != PublicKeyBytes || sig.Length != SignatureBytes) return false;
                var signer = new MLDsaSigner(MLDsaParameters.ml_dsa_87, deterministic: false);
                signer.Init(false, new ParametersWithContext(MLDsaPublicKeyParameters.FromEncoding(MLDsaParameters.ml_dsa_87, pk), context));
                signer.BlockUpdate(message, 0, message.Length);
                return signer.VerifySignature(sig);
            }
            catch
            {
                return false;
            }
        }

        /// <summary>Null when <paramref name="dsa"/> is a base64 ML-DSA-87 public key of the right size, else why not.</summary>
        public static string? CheckPublicKey(string dsa)
        {
            byte[] pk;
            try { pk = Convert.FromBase64String(dsa); } catch (FormatException) { return "dsa is not base64"; }
            return pk.Length == PublicKeyBytes ? null : $"dsa must be {PublicKeyBytes} bytes (ML-DSA-87), not {pk.Length}";
        }
    }
}
