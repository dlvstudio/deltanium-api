using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using DeltaniumApi.Models;
using DeltaniumApi.Services;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Moq;
using Xunit;

namespace deltanium_api.Tests.Services
{
    public class DirectStorePaymentTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "deltanium-pay-" + Guid.NewGuid().ToString("N"));
        private readonly Mock<IStorageService> _storage = new();
        private WalletService _wallet = null!;
        private EconomicsService _econ = null!;
        private const string Alice = "alice-pk", StoreA = "store-a-pk", StoreB = "store-b-pk";

        /// <summary>A contract as a testnet Store signed it and put it on chain (numbers came back as strings).</summary>
        private const string ChainVector = @"{""content"": {""appPublicKey"": ""0231f7db8f721eb3ad1b2720dbdc7c1c8d71f122441e80d647c4cc957b1f7841be"", ""contractId"": ""4528d9215709401a8b2638e1bcea2681"", ""contractType"": ""OpenEnded"", ""createdAtUnix"": ""1795787355"", ""fileIds"": [""44f3a3f2991bd0f8a47d59f38b235a33""], ""startDateUnix"": ""1795787359"", ""status"": ""Active"", ""storageNodePublicKey"": ""028b5553d0a5a15c649a0eb29be9b7eb3923ce245c441cc15d74577f3d2b11d0b8"", ""totalFee"": ""0.0500000000"", ""totalFileSize"": ""1828""}, ""contractHash"": ""ba95b63e6c68306e3fae13b3266b1d45a95c7ba26f75009409a1b5c59fcce368"", ""appSignature"": ""MEUCIQDHCmS91eMIO5YhURM8glpNA7kWDhnCe9t75h+OcBvoigIga9410Ufb0SsEyxHwaB5XpJcbeWb2GA9cXao307r6isU="", ""storageNodeSignature"": ""MEQCIFGL6a/ZI7MuioqeYrquXxI4wO4xuM5gPBai0IVagiMxAiAU41zog4ZoaTxvMviLT5/1UzYss8DlBJmzPYhC9bxEMw==""}";

        private async Task Build()
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Economics:DataDir"] = _dir, ["Economics:EnforceFees"] = "true", ["Economics:HardCap"] = "10000000000000",
                ["Economics:Storage:MinContractFee"] = "0.1", ["Economics:Storage:PricePerGbMonth"] = "200",
            }).Build();
            _storage.Setup(s => s.GetUsersAsync()).ReturnsAsync(new List<User>());
            _storage.Setup(s => s.GetActiveNodesAsync()).ReturnsAsync(new List<StoreNode>());
            _wallet = new WalletService(config);
            _econ = new EconomicsService(_wallet, new EconDocStore(config), _storage.Object, config);
            await _wallet.EnsureReadyAsync();
            await _wallet.ApplyMovesAsync(new[] { new LedgerMove(_wallet.TreasuryKey, Alice, 10m, "test") }, null, auth: TestAuth.Signed);
        }

        public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

        [Fact]
        public void Store_contract_hash_matches_what_the_Store_signed_and_catches_tampering()
        {
            var c = JsonSerializer.Deserialize<SignedStoreContract>(ChainVector, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
            c.HashMatchesContent().Should().BeTrue();
            var tampered = JsonSerializer.Deserialize<SignedStoreContract>(ChainVector.Replace("\"totalFee\": \"", "\"totalFee\": \"9"),
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
            tampered.HashMatchesContent().Should().BeFalse();
        }

        [Fact]
        public async Task A_month_goes_straight_to_the_Store_once_and_the_next_month_costs_the_storage_used()
        {
            await Build();
            const long size = 2_060;
            (await _econ.MonthPriceAsync(Alice, "post", size, 2)).Should().Be(0.1m); // first month: the opening minimum

            (await _econ.PayStoreMonthAsync(Alice, "post", "c-a", StoreA, 0.05m, 1, 2, auth: TestAuth.Signed)).Ok.Should().BeTrue();
            (await _econ.PayStoreMonthAsync(Alice, "post", "c-b", StoreB, 0.05m, 1, 2, auth: TestAuth.Signed)).Ok.Should().BeTrue();
            (await _econ.PayStoreMonthAsync(Alice, "post", "c-a", StoreA, 0.05m, 1, 2, auth: TestAuth.Signed)).Ok.Should().BeTrue(); // same contract: once

            (await _wallet.GetBalanceAsync(Alice)).Should().Be(9.9m);
            (await _wallet.GetBalanceAsync(StoreA)).Should().Be(0.03995m);        // 79.9%, no escrow in between
            (await _wallet.GetBalanceAsync(EconAccounts.BlockerFeePool)).Should().Be(0.0001m); // 0.1% of both months to Blockers
            (await _wallet.GetBalanceAsync(EconAccounts.Escrow("post"))).Should().Be(0m);
            (await _wallet.GetLedgerAsync(StoreA, 10)).Single().RefId.Should().Be("c-a"); // matched to its contract on chain

            (await _econ.MonthPriceAsync(Alice, "post", size, 2)).Should().Be(0.0008m); // renewal: the storage used (2,060 B × 2 copies × 200 D/GB)
        }

        [Fact]
        public async Task A_month_the_owner_cannot_cover_is_refused()
        {
            await Build();
            var r = await _econ.PayStoreMonthAsync(Alice, "big", "c-big", StoreA, 50m, 1, 2, auth: TestAuth.Signed);
            r.Ok.Should().BeFalse();
            r.Status.Should().Be(402);
            (await _econ.GetStorePaymentAsync("c-big")).Should().BeNull();
        }

        [Fact]
        public async Task Reading_a_directly_paid_item_is_free()
        {
            await Build();
            _storage.Setup(s => s.GetStoredFilesAsync()).ReturnsAsync(new List<StoredFile>
            {
                new() { FileId = "img", OwnerPublicKey = Alice, StoreNodeId = "sa", FileSize = 1024L * 1024 * 1024 }
            });
            await _wallet.ApplyMovesAsync(new[] { new LedgerMove(_wallet.TreasuryKey, Alice, 1000m, "test") }, null);
            var before = await _wallet.GetBalanceAsync(Alice);
            await _econ.RecordEgressAsync("sa", StoreA, "img", 1024L * 1024 * 1024, DateTime.UtcNow);
            (await _wallet.GetBalanceAsync(Alice)).Should().Be(before); // reads are free: nothing taken without a signature
            (await _wallet.GetBalanceAsync(StoreA)).Should().Be(0m);
        }
    }
}
