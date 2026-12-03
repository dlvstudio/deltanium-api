using System;
using System.Globalization;
using System.Linq;
using System.Text.Json;

namespace DeltaniumApi.Services
{
    /// <summary>
    /// Profiles and follows are on chain, not at Central: ProfileUpdate, Follow and Unfollow are the user's own signed
    /// POST /api/tx/submit. Central charges the tx fee and forwards it to every Blocker with the signed request in
    /// data.auth; each Blocker checks the key signed exactly this and indexes it (GET /api/social/...).
    /// </summary>
    public static class SocialNetworkTx
    {
        public const string SubmitPath = "/api/tx/submit";
        public const int MaxName = 64, MaxBio = 500, MaxAvatar = 200;

        /// <summary>ML-KEM encapsulation key sizes (FIPS 203): k × 384 bytes of t̂ plus the 32-byte seed ρ.
        /// The App publishes ML-KEM-1024 (k = 4); ML-KEM-768 (k = 3) keys published before 2026-12-03 stay valid.</summary>
        public const int Kem768PublicKeyBytes = 1184, Kem1024PublicKeyBytes = 1568;

        /// <summary>Null when [kem] is a well-formed ML-KEM-1024 (or ML-KEM-768) encapsulation key in base64, else why
        /// not. Checks the length and the FIPS 203 §7.2 modulus check (every 12-bit coefficient of t̂ is below q = 3329).</summary>
        public static string? CheckKem(string kem)
        {
            byte[] ek;
            try { ek = Convert.FromBase64String(kem); } catch (FormatException) { return "kem is not base64"; }
            if (ek.Length != Kem1024PublicKeyBytes && ek.Length != Kem768PublicKeyBytes)
                return $"kem must be {Kem1024PublicKeyBytes} bytes (ML-KEM-1024) or {Kem768PublicKeyBytes} (ML-KEM-768), not {ek.Length}";
            for (var i = 0; i < ek.Length - 32; i += 3)
            {
                var c0 = ek[i] | ((ek[i + 1] & 0x0F) << 8);
                var c1 = (ek[i + 1] >> 4) | (ek[i + 2] << 4);
                if (c0 >= 3329 || c1 >= 3329) return "kem is not a valid ML-KEM key (coefficient not below q)";
            }
            return null;
        }

        public static bool IsSocial(string type) => type is "ProfileUpdate" or "Follow" or "Unfollow";

        /// <summary>The same content rules the Blockers apply, checked before the fee is taken.</summary>
        public static string? Check(string type, string from, string? to, string body, Func<string, bool> isPublicKey)
        {
            JsonElement b;
            try { b = JsonDocument.Parse(body).RootElement; } catch (JsonException) { return "body is not JSON"; }
            if (type == "ProfileUpdate")
            {
                JsonElement? Obj(JsonElement o, string n) => o.ValueKind == JsonValueKind.Object
                    ? o.EnumerateObject().Where(p => string.Equals(p.Name, n, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.Object)
                        .Select(p => (JsonElement?)p.Value).FirstOrDefault() : null;
                var p = Obj(b, "data") is { } d ? Obj(d, "profile") : null;
                if (p == null) return "a ProfileUpdate needs data.profile";
                string S(string n) => p.Value.EnumerateObject().Where(x => string.Equals(x.Name, n, StringComparison.OrdinalIgnoreCase))
                    .Select(x => x.Value.ValueKind == JsonValueKind.String ? x.Value.GetString() ?? "" : "").FirstOrDefault() ?? "";
                if (S("name").Trim().Length > MaxName) return $"name is longer than {MaxName}";
                if (S("bio").Trim().Length > MaxBio) return $"bio is longer than {MaxBio}";
                if (S("avatar").Trim().Length > MaxAvatar) return $"avatar is longer than {MaxAvatar}";
                var dob = S("birthDate").Trim();
                if (dob.Length > 0 && !DateTime.TryParseExact(dob, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
                    return "birthDate must be yyyy-MM-dd";
                var kem = S("kem").Trim();
                if (kem.Length > 0 && CheckKem(kem) is { } kemError) return kemError;
                return null;
            }
            if (string.IsNullOrWhiteSpace(to) || !isPublicKey(to.Trim())) return "to must be a public key";
            if (string.Equals(to.Trim(), from.Trim(), StringComparison.OrdinalIgnoreCase)) return "a key cannot follow itself";
            return null;
        }

        public static object BuildSubmitBody(string id, string type, string from, string? to, decimal fee, string timestamp,
            string requestBody, string userSignature) => new
        {
            id,
            type,
            from,
            to,
            data = new System.Collections.Generic.Dictionary<string, object>
            {
                ["auth"] = new System.Collections.Generic.Dictionary<string, object>
                {
                    ["method"] = "POST", ["path"] = SubmitPath, ["timestamp"] = timestamp, ["body"] = requestBody
                }
            },
            timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            fee = fee.ToString("F10", CultureInfo.InvariantCulture),
            signature = userSignature,
            signPayload = SignatureAuthHelper.BuildSignedMessage("POST", SubmitPath, timestamp, requestBody)
        };
    }
}
