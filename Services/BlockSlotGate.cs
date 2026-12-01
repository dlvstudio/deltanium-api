using System;
using System.Threading;
using System.Threading.Tasks;

namespace DeltaniumApi.Services
{
    /// <summary>
    /// One block slot at a time. A slot is granted for the block after the tip the Block Creator signed (height and
    /// previous id), and no other Block Creator gets one until that block exists (someone reports a tip at its height)
    /// or the slot expires. Two Block Creators can then never both build a block for the same place in the chain.
    /// Creators behind the highest height already granted are refused until they catch up.
    /// Kept in memory: a Central restart forgets the open slot (at most one overlap right after a restart).
    /// </summary>
    public class BlockSlotGate
    {
        public sealed record Lease(string Holder, long? Height, string? PreviousId, long ExpiresAt, object Response);

        private readonly SemaphoreSlim _gate = new(1, 1);
        private Lease? _lease;
        private long _granted = -1;   // highest height a block was granted (and made) for

        public Lease? Current => _lease;
        public long HighestGranted => _granted;

        /// <param name="tipHeight">The requester's tip, when it signed it (null: an older Block Creator, not bound).</param>
        /// <param name="pick">Chooses the Block Creator for a new slot (weighted by bond and uptime).</param>
        /// <param name="issue">Makes the granted response for (height, previous id) and returns it with its expiry.</param>
        public async Task<(bool Granted, object? Response)> GrantAsync(string requester, long? tipHeight, string? tipId, long now,
            Func<Task<string?>> pick, Func<long?, string?, Task<(object Response, long ExpiresAt)>> issue)
        {
            await _gate.WaitAsync();
            try
            {
                var open = _lease != null && now <= _lease.ExpiresAt;
                if (tipHeight != null)
                {
                    // Someone has the block the open slot was for: the slot is used.
                    if (open && _lease!.Height is { } h && tipHeight >= h)
                    {
                        _granted = Math.Max(_granted, h);
                        _lease = null; open = false;
                    }
                    if (tipHeight < _granted) return (false, null);   // behind: catch up first
                }
                if (open)
                {
                    if (!string.Equals(_lease!.Holder, requester, StringComparison.OrdinalIgnoreCase)) return (false, null);
                    // The holder asking again from the same tip (a retry) gets the same slot.
                    if (tipHeight != null && _lease.Height == tipHeight + 1 && _lease.PreviousId == tipId) return (true, _lease.Response);
                    if (tipHeight != null) return (false, null);
                }
                var picked = await pick();
                if (!string.Equals(picked, requester, StringComparison.OrdinalIgnoreCase)) return (false, null);
                long? height = tipHeight + 1;
                var (response, expiresAt) = await issue(height, tipHeight != null ? tipId : null);
                _lease = new Lease(requester, height, tipHeight != null ? tipId : null, expiresAt, response);
                return (true, response);
            }
            finally { _gate.Release(); }
        }
    }
}
