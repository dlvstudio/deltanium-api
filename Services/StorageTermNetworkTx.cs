using System;
using System.Globalization;

namespace DeltaniumApi.Services
{
    /// <summary>
    /// Storage terms on chain, as rows of the wallet ledger (LedgerRows), not a tx type of their own.
    ///
    /// Each time what a Store must know about an item changes, Central books one 0 D row:
    /// <c>kind = "term:{status}"</c>, <c>to = "escrow:{fileId}"</c>, <c>refId = "{fileId}:{deleteAfter}"</c> (unix seconds).
    /// The row moves no D, is anchored and published like every other row, and is signed by Central with its
    /// LedgerRows tx. A Store keeps the latest row per fileId and deletes the item once now ≥ deleteAfter.
    /// Statuses: active (paid), grace (renewal unpaid, still kept), stopped (deleted by the owner, runs out the paid
    /// month), ended (Expired / Closed / Lost). How long it is paid is in the money rows (escrow:fund / escrow:renew).
    /// Before 2026-11-28 terms were published as StorageTerm txs; those stay on chain as history.
    /// </summary>
    public static class StorageTermRow
    {
        public const string KindPrefix = "term:";

        public sealed record Entry(string FileId, string Status, long PaidUntil, long DeleteAfter);

        public static string Kind(Entry e) => KindPrefix + e.Status;

        public static string RefId(Entry e) => $"{e.FileId}:{e.DeleteAfter.ToString(CultureInfo.InvariantCulture)}";

        /// <summary>Reads a published row back: null when it is not a term row.</summary>
        public static (string FileId, string Status, long DeleteAfter)? Parse(string? kind, string? refId)
        {
            if (kind == null || !kind.StartsWith(KindPrefix, StringComparison.Ordinal) || string.IsNullOrEmpty(refId)) return null;
            var i = refId.LastIndexOf(':');
            if (i <= 0 || !long.TryParse(refId[(i + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var deleteAfter)) return null;
            return (refId[..i], kind[KindPrefix.Length..], deleteAfter);
        }

        public static long Unix(DateTime t) =>
            new DateTimeOffset(t.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(t, DateTimeKind.Utc) : t.ToUniversalTime()).ToUnixTimeSeconds();
    }
}
