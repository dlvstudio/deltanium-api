using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using MySqlConnector;

namespace DeltaniumApi.Services
{
    /// <summary>
    /// Lets one process at a time run a job. IIS starts the new process of a site before the old one has stopped
    /// (overlapped recycle, on every deploy and every periodic recycle), so for a while two copies of each background
    /// worker run. Jobs that move money (monthly settlement, auto-renew) must not run twice for the same month, or an
    /// owner pays a renewal twice. A worker tick that cannot take the lock is skipped: the other process is on it.
    /// </summary>
    public interface IJobLock
    {
        /// <summary>The lock, held until disposed; null when another process (or caller) holds it.</summary>
        Task<IAsyncDisposable?> TryAcquireAsync(string name, CancellationToken ct = default);
    }

    public static class JobLocks
    {
        /// <summary>Economics jobs: settlement, renewals, egress, bonds, repairs, term rows, LedgerRows.</summary>
        public const string Economics = "economics";
        public const string NodeLiveness = "node-liveness";
    }

    /// <summary>
    /// MySQL named lock (GET_LOCK) on a connection of its own, held for the whole job. MySQL releases it by itself if
    /// the process dies, since the connection goes with it. Lock names are server-wide, so they carry the database
    /// name: testnet and mainnet may share a MySQL server.
    /// </summary>
    public class MySqlJobLock : IJobLock
    {
        private readonly string _connectionString;

        public MySqlJobLock(string connectionString) => _connectionString = connectionString;

        public async Task<IAsyncDisposable?> TryAcquireAsync(string name, CancellationToken ct = default)
        {
            var conn = new MySqlConnection(_connectionString);
            try
            {
                await conn.OpenAsync(ct);
                var full = $"{conn.Database}:{name}";
                if (full.Length > 64) full = full[..64];
                await using var cmd = new MySqlCommand("SELECT GET_LOCK(@n, 0)", conn);
                cmd.Parameters.AddWithValue("@n", full);
                if (Convert.ToInt64(await cmd.ExecuteScalarAsync(ct) ?? 0L) == 1) return new Held(conn, full);
            }
            catch
            {
                await conn.DisposeAsync();
                throw;
            }
            await conn.DisposeAsync();
            return null;
        }

        private sealed class Held : IAsyncDisposable
        {
            private readonly MySqlConnection _conn;
            private readonly string _name;
            public Held(MySqlConnection conn, string name) { _conn = conn; _name = name; }

            public async ValueTask DisposeAsync()
            {
                try
                {
                    await using var cmd = new MySqlCommand("SELECT RELEASE_LOCK(@n)", _conn);
                    cmd.Parameters.AddWithValue("@n", _name);
                    await cmd.ExecuteScalarAsync();
                }
                catch { /* closing the connection releases it anyway */ }
                await _conn.DisposeAsync();
            }
        }
    }

    /// <summary>In-process lock for the JSON storage provider (development, tests): one process owns the files.</summary>
    public class LocalJobLock : IJobLock
    {
        private static readonly ConcurrentDictionary<string, SemaphoreSlim> Gates = new();

        public async Task<IAsyncDisposable?> TryAcquireAsync(string name, CancellationToken ct = default)
        {
            var gate = Gates.GetOrAdd(name, _ => new SemaphoreSlim(1, 1));
            return await gate.WaitAsync(0, ct) ? new Held(gate) : null;
        }

        private sealed class Held : IAsyncDisposable
        {
            private SemaphoreSlim? _gate;
            public Held(SemaphoreSlim gate) => _gate = gate;
            public ValueTask DisposeAsync() { Interlocked.Exchange(ref _gate, null)?.Release(); return ValueTask.CompletedTask; }
        }
    }
}
