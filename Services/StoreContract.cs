using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace DeltaniumApi.Services
{
    /// <summary>
    /// A storage contract signed by the App (the item's owner) and a Store, as the Store returns it after signing
    /// (POST /api/storage/contracts/sign): its content, the content's hash and both signatures over that hash. It is
    /// the same contract the Store puts on chain as its StorageOperation, so a payment Central books for it can be
    /// matched on chain by its contractId.
    /// </summary>
    public class SignedStoreContract
    {
        public JsonElement Content { get; set; }
        public string ContractHash { get; set; } = "";
        public string AppSignature { get; set; } = "";
        /// <summary>Not needed by Central: the Store signs after Central (with Central's signature).</summary>
        public string StorageNodeSignature { get; set; } = "";

        string S(string name) => Content.ValueKind == JsonValueKind.Object && Content.TryGetProperty(name, out var v)
            ? (v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ToString()) : "";
        long L(string name) => long.TryParse(S(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var x) ? x : 0;

        public string ContractId => S("contractId");
        public string ContractType => S("contractType");
        public string AppPublicKey => S("appPublicKey");
        public string StorageNodePublicKey => S("storageNodePublicKey");
        public string Status => S("status");
        public long CreatedAtUnix => L("createdAtUnix");
        public long StartDateUnix => L("startDateUnix");
        public long? EndDateUnix => Content.ValueKind == JsonValueKind.Object && Content.TryGetProperty("endDateUnix", out var v) &&
                                    v.ValueKind != JsonValueKind.Null ? L("endDateUnix") : null;
        public long TotalFileSize => L("totalFileSize");
        public decimal TotalFee => decimal.TryParse(S("totalFee"), NumberStyles.Number, CultureInfo.InvariantCulture, out var f) ? f : -1m;

        public List<string> FileIds => Content.ValueKind == JsonValueKind.Object && Content.TryGetProperty("fileIds", out var v) &&
                                       v.ValueKind == JsonValueKind.Array
            ? v.EnumerateArray().Select(x => x.GetString() ?? "").ToList()
            : new List<string>();

        /// <summary>
        /// The Store's canonical hash (Models/StorageContract.ComputeContractHash in the Store): the content as a
        /// key-sorted JSON object, totalFee as an F10 string, fileIds sorted, numbers as numbers.
        /// </summary>
        public string ComputeHash(string? status = null)
        {
            var fileIds = FileIds;
            fileIds.Sort(StringComparer.Ordinal);
            var dict = new SortedDictionary<string, object>(StringComparer.Ordinal)
            {
                ["appPublicKey"] = AppPublicKey,
                ["contractId"] = ContractId,
                ["contractType"] = ContractType,
                ["createdAtUnix"] = CreatedAtUnix,
                ["fileIds"] = fileIds,
                ["startDateUnix"] = StartDateUnix,
                ["status"] = status ?? (string.IsNullOrEmpty(Status) ? "Active" : Status),
                ["storageNodePublicKey"] = StorageNodePublicKey,
                ["totalFee"] = TotalFee.ToString("F10", CultureInfo.InvariantCulture),
                ["totalFileSize"] = TotalFileSize
            };
            if (EndDateUnix is { } end) dict["endDateUnix"] = end;
            var json = JsonSerializer.Serialize(dict, new JsonSerializerOptions { WriteIndented = false });
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json))).ToLowerInvariant();
        }

        /// <summary>
        /// The Store hashes (and both parties sign) the content while its status is still PendingAppApproval, then
        /// returns it marked Active: the hash matches the content under either status.
        /// </summary>
        public bool HashMatchesContent() =>
            !string.IsNullOrEmpty(ContractHash) &&
            (string.Equals(ComputeHash("PendingAppApproval"), ContractHash, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(ComputeHash(), ContractHash, StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// A paid month: TimeFixed, start..end at most a calendar month (32 days with slack). fileIds[0] is the item (the
        /// owner's row), the rest its readers' rows. Note: fileIds keep the Store's order here (only the hash sorts).
        /// </summary>
        public bool IsMonthly => string.Equals(ContractType, "TimeFixed", StringComparison.OrdinalIgnoreCase) &&
                                 EndDateUnix is { } e && e > StartDateUnix && e - StartDateUnix <= 32L * 86400 && FileIds.Count >= 1;
    }
}
