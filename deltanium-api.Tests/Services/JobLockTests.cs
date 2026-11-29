using System.Threading.Tasks;
using DeltaniumApi.Services;
using deltanium_api.Tests.Helpers;
using FluentAssertions;
using Xunit;

namespace deltanium_api.Tests.Services
{
    public class JobLockTests
    {
        [Fact]
        public async Task Local_lock_is_held_by_one_caller_at_a_time()
        {
            IJobLock locks = new LocalJobLock();
            var name = "test-" + System.Guid.NewGuid().ToString("N");
            var first = await locks.TryAcquireAsync(name);
            first.Should().NotBeNull();
            (await new LocalJobLock().TryAcquireAsync(name)).Should().BeNull(); // another worker instance, same process
            await first!.DisposeAsync();
            await using var again = await locks.TryAcquireAsync(name);
            again.Should().NotBeNull();
        }

        [Fact]
        public async Task RealMysql_lock_is_held_by_one_connection_at_a_time()
        {
            var cs = RealMysql.TryGetConnectionString();
            if (cs == null) return; // needs a local MySQL (DELTANIUM_MYSQL_CS)
            var name = "test-" + System.Guid.NewGuid().ToString("N")[..12];
            var a = new MySqlJobLock(cs);
            var held = await a.TryAcquireAsync(name);
            held.Should().NotBeNull();
            (await new MySqlJobLock(cs).TryAcquireAsync(name)).Should().BeNull(); // the other IIS process
            await held!.DisposeAsync();
            await using var again = await new MySqlJobLock(cs).TryAcquireAsync(name);
            again.Should().NotBeNull();
        }
    }
}
