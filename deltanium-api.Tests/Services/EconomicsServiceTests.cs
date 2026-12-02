using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using DeltaniumApi.Models;
using DeltaniumApi.Services;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Moq;
using Xunit;

namespace deltanium_api.Tests.Services
{
    /// <summary>TOKENOMICS_V2 economics on the JSON ledger (no MySQL, no network).</summary>
    public class EconomicsServiceTests : IDisposable, IAsyncLifetime
    {
        private const string Alice = "alice-pk";
        private const string Bob = "bob-pk";
        private const string StoreA = "store-a-pk";
        private const string StoreB = "store-b-pk";
        private const string Blocker = "blocker-pk";

        private readonly string _dir = Path.Combine(Path.GetTempPath(), "deltanium-econ-" + Guid.NewGuid().ToString("N"));
        private readonly Mock<IStorageService> _storage = new();
        private WalletService _wallet = null!;
        private EconomicsService _econ = null!;

        public EconomicsServiceTests()
        {
            _storage.Setup(s => s.GetUsersAsync()).ReturnsAsync(new List<User>
            {
                new() { PublicKey = Alice, Email = "a@example.test" },
                new() { PublicKey = Bob, Email = null },
            });
            _storage.Setup(s => s.IsPublicKeyRegisteredAsync(It.IsAny<string>()))
                .ReturnsAsync((string pk) => pk is Alice or Bob);
            var stores = new List<StoreNode>
            {
                new() { Id = "sa", PublicKey = StoreA, Endpoint = "http://store-a" },
                new() { Id = "sb", PublicKey = StoreB, Endpoint = "http://store-b" },
            };
            _storage.Setup(s => s.GetNodesAsync()).ReturnsAsync(stores);
            _storage.Setup(s => s.GetActiveNodesAsync()).ReturnsAsync(stores);
            _storage.Setup(s => s.GetBlockCreatorNodesAsync()).ReturnsAsync(new List<BlockCreatorNode>
            {
                new() { Id = "b1", PublicKey = Blocker, Endpoint = "http://blocker", LastSeen = DateTime.UtcNow }
            });
        }

        [Fact]
        public async Task Moving_an_old_profile_or_follow_onto_the_chain_is_free_once()
        {
            _storage.Setup(s => s.IsFollowingAsync(Alice, Bob)).ReturnsAsync(true);
            (await _econ.IsFreeSocialMigrationAsync("ProfileUpdate", Alice, null)).Should().BeTrue();   // registered at Central
            (await _econ.IsFreeSocialMigrationAsync("ProfileUpdate", "02" + new string('1', 64), null)).Should().BeFalse();
            await _econ.MarkSocialMigratedAsync("ProfileUpdate", Alice, null);
            (await _econ.IsFreeSocialMigrationAsync("ProfileUpdate", Alice, null)).Should().BeFalse();  // once
            (await _econ.IsFreeSocialMigrationAsync("Follow", Alice, Bob)).Should().BeTrue();            // in the old table
            (await _econ.IsFreeSocialMigrationAsync("Follow", Bob, Alice)).Should().BeFalse();
            (await _econ.IsFreeSocialMigrationAsync("Unfollow", Alice, Bob)).Should().BeFalse();
            await _econ.MarkSocialMigratedAsync("Follow", Alice, Bob);
            (await _econ.IsFreeSocialMigrationAsync("Follow", Alice, Bob)).Should().BeFalse();
        }

        // No blocking on async work in the constructor: with the static wallet JSON gate that deadlocked xUnit's
        // limited worker threads on 2-core CI agents.
        public Task InitializeAsync() => Build(enforceFees: true);
        public Task DisposeAsync() => Task.CompletedTask;

        private Task Build(bool enforceFees, Dictionary<string, string?>? extra = null)
        {
            var settings = new Dictionary<string, string?>
            {
                ["Economics:DataDir"] = _dir,
                ["Economics:EnforceFees"] = enforceFees ? "true" : "false",
                ["Economics:HardCap"] = "10000000000000",
            };
            if (extra != null) foreach (var kv in extra) settings[kv.Key] = kv.Value;
            var config = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
            _wallet = new WalletService(config);
            _econ = new EconomicsService(_wallet, new EconDocStore(config), _storage.Object, config);
            return _wallet.EnsureReadyAsync();
        }

        public void Dispose()
        {
            try { Directory.Delete(_dir, true); } catch { /* ignore */ }
        }

        private async Task Fund(string account, decimal amount) =>
            (await _wallet.ApplyMovesAsync(new[] { new LedgerMove(_wallet.TreasuryKey, account, amount, "test") }, null)).Ok.Should().BeTrue();

        // ---------- §2 genesis & §3 top-up ----------

        [Fact]
        public async Task Genesis_credits_whole_hard_cap_to_issuance()
        {
            (await _wallet.GetBalanceAsync(_wallet.TreasuryKey)).Should().Be(10_000_000_000_000m);
            var eco = await _wallet.GetEconomicsAsync();
            eco.CirculatingD.Should().Be(0);
            eco.DPerDlt.Should().Be(1_000_000m);
        }

        [Theory]
        [InlineData("transfer", 97_000)]
        [InlineData("card", 95_000)]
        [InlineData("paypal", 94_000)]
        public async Task TopUp_fee_depends_on_channel_and_backs_reserve_1_to_1(string channel, decimal expectedD)
        {
            var (ok, _, order) = await _wallet.CreateTopUpOrderAsync(Alice, 100_000m, channel);
            ok.Should().BeTrue();
            order!.DCredited.Should().Be(expectedD);
            order.NetworkReserveFiatVnd.Should().Be(expectedD);
            order.PlatformFiatVnd.Should().Be(100_000m - expectedD);

            (await _wallet.CompleteTopUpOrderAsync(order.Id)).Ok.Should().BeTrue();
            (await _wallet.GetBalanceAsync(Alice)).Should().Be(expectedD);
            (await _wallet.GetReserveDepositsVndAsync()).Should().Be(expectedD);
        }

        [Fact]
        public async Task TopUp_below_minimum_is_rejected()
        {
            var (ok, err, _) = await _wallet.CreateTopUpOrderAsync(Alice, 5_000m, "transfer");
            ok.Should().BeFalse();
            err.Should().Contain("10000");
        }

        // ---------- §5 fee split ----------

        [Fact]
        public async Task SettleFee_splits_storage_79_9_to_Stores_10_10_and_0_1_to_Blockers_atomically()
        {
            await Fund(Alice, 1_000m);
            (await _wallet.SettleFeeAsync(Alice, 1_000m, FeeTypes.Storage, new[] { (StoreA, 1m), (StoreB, 1m) }, "ref", "test", auth: TestAuth.Signed)).Ok.Should().BeTrue();
            (await _wallet.GetBalanceAsync(StoreA)).Should().Be(399.5m);
            (await _wallet.GetBalanceAsync(StoreB)).Should().Be(399.5m);
            (await _wallet.GetBalanceAsync(EconAccounts.BlockerFeePool)).Should().Be(1m);   // 0.1%
            (await _wallet.GetBalanceAsync(EconAccounts.NetworkFund)).Should().Be(100m);
            (await _wallet.GetBalanceAsync(EconAccounts.ProtocolOps)).Should().Be(100m);
            (await _wallet.GetBalanceAsync(Alice)).Should().Be(0m);
        }

        [Fact]
        public async Task SettleFee_with_insufficient_balance_books_nothing()
        {
            await Fund(Alice, 10m);
            (await _wallet.SettleFeeAsync(Alice, 100m, FeeTypes.Storage, new[] { (StoreA, 1m) }, null, null, auth: TestAuth.Signed)).Ok.Should().BeFalse();
            (await _wallet.GetBalanceAsync(Alice)).Should().Be(10m);
            (await _wallet.GetBalanceAsync(StoreA)).Should().Be(0m);
        }

        // ---------- §6 storage escrow & proofs ----------

        private static List<FileBlockHash> Blocks() => new() { new() { BlockId = "b0", Sha256 = new string('a', 64) } };

        [Fact]
        public async Task Quote_applies_price_replicas_and_minimum()
        {
            var big = await _econ.QuoteAsync(null, 1024L * 1024 * 1024, 2, 12); // 1 GB × 2 × 12 × 800
            big.TotalFee.Should().Be(19_200m);
            var tiny = await _econ.QuoteAsync(null, 1000, 2, 1);
            tiny.TotalFee.Should().Be(10m); // MinContractFee
        }

        [Fact]
        public async Task Escrow_is_paid_by_owner_and_returns_402_when_short()
        {
            var size = 300L * 1024 * 1024;
            var r = await _econ.OpenStorageEscrowAsync(Alice, "f1", size, new[] { "sa", "sb" }, 12, null, Blocks(), auth: TestAuth.Signed);
            r.Ok.Should().BeFalse();
            r.Status.Should().Be(402);

            await Fund(Alice, 100_000m);
            r = await _econ.OpenStorageEscrowAsync(Alice, "f1", size, new[] { "sa", "sb" }, 12, null, Blocks(), auth: TestAuth.Signed);
            r.Ok.Should().BeTrue();
            r.Escrow!.FreeTier.Should().BeFalse();
            (await _wallet.GetBalanceAsync(EconAccounts.Escrow("f1"))).Should().Be(r.Escrow.TotalFunded);
        }

        [Fact]
        public async Task Nothing_is_free_even_with_an_email_and_a_full_network_fund()
        {
            await Fund(EconAccounts.NetworkFund, 1_000m);

            // Alice has an email (the old free-tier rule) and the fund could pay: she still pays, or is refused.
            var r = await _econ.OpenStorageEscrowAsync(Alice, "post1", 1024 * 1024, new[] { "sa", "sb" }, 12, null, Blocks(), auth: TestAuth.Signed);
            r.Ok.Should().BeFalse();
            r.Status.Should().Be(402);
            var like = await _econ.OpenStorageEscrowAsync(Alice, "like1", 600, new[] { "sa", "sb" }, 12, null, null, social: true, auth: TestAuth.Signed);
            like.Ok.Should().BeFalse();
            like.Status.Should().Be(402);
            (await _wallet.GetBalanceAsync(EconAccounts.NetworkFund)).Should().Be(1_000m);

            await Fund(Alice, 100m);
            r = await _econ.OpenStorageEscrowAsync(Alice, "post1", 1024 * 1024, new[] { "sa", "sb" }, 12, null, Blocks(), auth: TestAuth.Signed);
            r.Ok.Should().BeTrue();
            r.Escrow!.FreeTier.Should().BeFalse();
            r.Escrow.PayerAccount.Should().Be(Alice);
            like = await _econ.OpenStorageEscrowAsync(Alice, "like1", 600, new[] { "sa", "sb" }, 12, null, null, social: true, auth: TestAuth.Signed);
            like.Ok.Should().BeTrue();
            like.Escrow!.Social.Should().BeTrue(); // a label only
            like.Escrow.PayerAccount.Should().Be(Alice);
            like.Escrow.TotalFunded.Should().Be(_econ.MinContractFee);
        }

        [Theory]
        [InlineData(2_108L, 1, 2, false)]          // small post: the minimum contract fee
        [InlineData(2_086_124L, 2, 0, false)]      // 2 MB image on two Stores
        [InlineData(600L, 1, 2, true)]             // reaction: billed like any item
        public async Task Quoted_charge_is_exactly_what_registering_takes(long size, int stores, int replicas, bool social)
        {
            await Build(enforceFees: true, new() { ["Economics:Storage:MinContractFee"] = "1" });
            await Fund(Alice, 100m);
            var storeIds = new[] { "sa", "sb" }.Take(stores).ToArray();

            var charge = await _econ.QuoteChargeAsync(Alice, size, storeIds.Length, replicas, 12, social);
            var r = await _econ.OpenStorageEscrowAsync(Alice, "item1", size, storeIds, 12, null, Blocks(), social, replicas, auth: TestAuth.Signed);

            r.Ok.Should().BeTrue();
            (100m - await _wallet.GetBalanceAsync(Alice)).Should().Be(charge.OwnerPays);
            r.Escrow!.StoreNodeIds.Count.Should().Be(stores);
            charge.OwnerPays.Should().Be(Math.Round(Math.Max(1m, _econ.MonthlyStorageFee(size, charge.Replicas) * 12), 4, MidpointRounding.AwayFromZero));
            (charge.OwnerPays * 10_000m % 1m).Should().Be(0m); // whole 0.0001 D
        }

        [Fact]
        public async Task Legacy_escrow_is_never_renewed_from_the_wallet_and_ends_on_delete()
        {
            await Build(enforceFees: true, new()
            {
                ["Economics:Storage:MinContractFee"] = "0.1",
                ["Economics:Storage:PricePerGbMonth"] = "200",
            });
            await Fund(Alice, 100m);
            const long image = 2_086_124, post = 2_108;

            var ci = await _econ.QuoteChargeAsync(Alice, image, 2, 0, 1, social: false);
            var cp = await _econ.QuoteChargeAsync(Alice, post, 1, 2, 1, social: false);
            ci.OwnerPays.Should().Be(0.7771m);         // 2,086,124 B × 2 copies × 200 D/GB, one month
            cp.OwnerPays.Should().Be(0.1m);            // the minimum, first month only
            cp.Quote.RenewalFee.Should().Be(0.0008m);  // then the storage actually used

            var ri = await _econ.OpenStorageEscrowAsync(Alice, "img", image, new[] { "sa", "sb" }, 1, "AutoRenew", Blocks(), auth: TestAuth.Signed);
            var rp = await _econ.OpenStorageEscrowAsync(Alice, "post", post, new[] { "sa" }, 1, "AutoRenew", Blocks(), replicas: 2, auth: TestAuth.Signed);
            ri.Ok.Should().BeTrue(); rp.Ok.Should().BeTrue();
            var paid = 100m - 0.7771m - 0.1m;
            (await _wallet.GetBalanceAsync(Alice)).Should().Be(paid);

            // The month ends: nothing is taken from the wallet (no signature), the item goes into grace.
            await _econ.SettleDueAsync(ri.Escrow!.StartAt.AddMonths(1).AddMinutes(1));
            (await _wallet.GetBalanceAsync(Alice)).Should().Be(paid);
            (await _econ.GetEscrowAsync("img"))!.Status.Should().Be("Grace");

            (await _econ.StopRenewalAsync(Alice, new[] { "img", "post", "not-mine" })).Should().Be(2);
            (await _econ.StopRenewalAsync(Bob, new[] { "img" })).Should().Be(0);
            await _econ.SettleDueAsync(ri.Escrow.StartAt.AddMonths(2).AddMinutes(2));
            var ledger = await _wallet.GetLedgerAsync(Alice, 50);
            ledger.Count(l => l.Kind == "escrow:renew").Should().Be(0);
            (await _econ.GetEscrowAsync("img"))!.Status.Should().Be("Closed");
        }

        [Fact]
        public async Task A_like_is_billed_like_any_item()
        {
            await Build(enforceFees: true, new() { ["Economics:Storage:MinContractFee"] = "1" });
            await Fund(Alice, 10m);

            var charge = await _econ.QuoteChargeAsync(Alice, 600, 1, 2, 12, social: true);
            charge.OwnerPays.Should().Be(1m);
            (await _econ.QuoteChargeAsync(null, 600, 1, 2, 12, social: true)).OwnerPays.Should().Be(1m); // no owner given

            var like = await _econ.OpenStorageEscrowAsync(Alice, "like1", 600, new[] { "sa" }, 12, null, null, social: true, replicas: 2, auth: TestAuth.Signed);
            like.Ok.Should().BeTrue();
            like.Escrow!.PayerAccount.Should().Be(Alice);
            (await _wallet.GetBalanceAsync(Alice)).Should().Be(9m);
        }

        [Fact]
        public async Task Store_that_never_passed_a_challenge_is_dropped_without_slashing()
        {
            await Fund(Alice, 1_000_000m);
            await Fund(StoreA, 100_000m);
            await Fund(StoreB, 100_000m);
            (await _econ.DepositBondAsync(StoreA, 100_000m, auth: TestAuth.Signed)).Ok.Should().BeTrue();
            (await _econ.DepositBondAsync(StoreB, 100_000m, auth: TestAuth.Signed)).Ok.Should().BeTrue();

            // The uploader registered hashes that match nothing on sb: it fails every challenge from day one.
            var open = await _econ.OpenStorageEscrowAsync(Alice, "junk", 1024L * 1024 * 1024, new[] { "sa", "sb" }, 1, null, Blocks(), auth: TestAuth.Signed);
            var e = open.Escrow!;
            for (var i = 0; i < 10; i++)
            {
                await _econ.RecordProofAsync(e, "sa", i != 0, "miss", e.StartAt.AddDays(1)); // passed before, then 10% misses
                await _econ.RecordProofAsync(e, "sb", false, "hash mismatch", e.StartAt.AddDays(1));
            }
            await _econ.SettleDueAsync(e.StartAt.AddMonths(1).AddMinutes(1));

            (await _econ.GetBondAsync(StoreB)).Should().Be(100_000m); // never verified: not slashed
            (await _econ.GetBondAsync(StoreA)).Should().Be(100_000m); // verified and 90% pass: paid pro rata, not slashed
            (await _wallet.GetBalanceAsync(StoreB)).Should().Be(0m);
            (await _econ.GetEscrowAsync("junk"))!.FailedNodeIds.Should().Contain("sb");
        }

        [Fact]
        public async Task Social_tx_is_not_sponsored_and_topup_cannot_be_submitted()
        {
            await Fund(EconAccounts.NetworkFund, 1_000m);
            var r = await _econ.ChargeTxFeeAsync("React", Bob, "tx-react", 1m, TestAuth.Signed); // Bob has no D: refused, the fund pays nothing
            r.Ok.Should().BeFalse();
            r.Status.Should().Be(402);
            (await _wallet.GetBalanceAsync(EconAccounts.NetworkFund)).Should().Be(1_000m);

            var topup = await _econ.ChargeTxFeeAsync("TopUp", Bob, "tx-topup", 1m, TestAuth.Signed);
            topup.Ok.Should().BeFalse();
            topup.Status.Should().Be(403);
        }

        [Fact]
        public async Task Escrow_is_unfunded_while_fees_are_not_enforced()
        {
            await Build(enforceFees: false);
            var r = await _econ.OpenStorageEscrowAsync(Alice, "f-off", 300L * 1024 * 1024, new[] { "sa" }, 12, null, Blocks(), auth: TestAuth.Signed);
            r.Ok.Should().BeTrue();
            r.Escrow!.TotalFunded.Should().Be(0);
        }

        [Fact]
        public async Task Monthly_settlement_pays_passing_nodes_and_holds_back_failing_ones()
        {
            await Fund(Alice, 1_000_000m);
            await Fund(StoreB, 100_000m);
            (await _econ.DepositBondAsync(StoreB, 100_000m, auth: TestAuth.Signed)).Ok.Should().BeTrue();

            var size = 1024L * 1024 * 1024; // 1 GB → 1,600 D / month for 2 replicas
            var open = await _econ.OpenStorageEscrowAsync(Alice, "f2", size, new[] { "sa", "sb" }, 1, null, Blocks(), auth: TestAuth.Signed);
            open.Ok.Should().BeTrue();
            var e = open.Escrow!;
            for (var i = 0; i < 10; i++)
            {
                await _econ.RecordProofAsync(e, "sa", true, null, e.StartAt.AddDays(1));
                await _econ.RecordProofAsync(e, "sb", i < 5, "miss", e.StartAt.AddDays(1)); // 50% → fail
            }

            (await _econ.SettleDueAsync(e.StartAt.AddMonths(1).AddMinutes(1))).Should().Be(1);

            (await _wallet.GetBalanceAsync(StoreA)).Should().Be(639.2m); // 800 × 79.9%
            (await _wallet.GetBalanceAsync(StoreB)).Should().Be(0m);
            (await _econ.GetBondAsync(StoreB)).Should().Be(100_000m); // no slashing until inspector nodes (a bond moves only with its node's signature)
            var after = await _econ.GetEscrowAsync("f2");
            after!.FailedNodeIds.Should().Contain("sb");
            after.Status.Should().Be("Closed");
            // Unreleased share of the failed node was refunded to the owner on close.
            (await _wallet.GetBalanceAsync(EconAccounts.Escrow("f2"))).Should().Be(0m);
        }

        private Task MonthlyPricing() => Build(enforceFees: true, new()
        {
            ["Economics:Storage:MinContractFee"] = "0.1",
            ["Economics:Storage:PricePerGbMonth"] = "200",
            ["Economics:Storage:ConvertPrepaidBefore"] = "2100-01-01",
        });

        [Fact]
        public async Task Old_prepaid_contract_ends_into_grace_instead_of_billing_the_wallet()
        {
            await MonthlyPricing();
            await Fund(Alice, 100m);
            const long image = 2_086_124;
            var kept = await _econ.OpenStorageEscrowAsync(Alice, "old-kept", image, new[] { "sa", "sb" }, 12, "TimeFixed", Blocks(), auth: TestAuth.Signed);
            var gone = await _econ.OpenStorageEscrowAsync(Alice, "old-gone", image, new[] { "sa", "sb" }, 12, "TimeFixed", Blocks(), auth: TestAuth.Signed);
            kept.Ok.Should().BeTrue(); gone.Ok.Should().BeTrue();
            (await _econ.StopRenewalAsync(Alice, new[] { "old-gone" })).Should().Be(1); // deleted by the owner
            var balance = await _wallet.GetBalanceAsync(Alice);

            var end = kept.Escrow!.StartAt.AddMonths(12).AddMinutes(1);
            await _econ.SettleDueAsync(end);

            var k = (await _econ.GetEscrowAsync("old-kept"))!;
            k.Status.Should().Be("Grace");
            k.Months.Should().Be(12);
            var g = (await _econ.GetEscrowAsync("old-gone"))!;
            g.Status.Should().Be("Closed");
            g.EndedAt.Should().Be(end);
            (await _wallet.GetBalanceAsync(Alice)).Should().Be(balance);
        }

        [Fact]
        public async Task Wallet_warning_shows_grace_and_due_renewals_with_the_exact_shortfall()
        {
            await MonthlyPricing();
            await Fund(Alice, 0.9m);
            const long image = 2_086_124;
            var a = await _econ.OpenStorageEscrowAsync(Alice, "a", image, new[] { "sa", "sb" }, 1, "AutoRenew", Blocks(), auth: TestAuth.Signed);
            a.Ok.Should().BeTrue();                    // 0.9 − 0.7771 = 0.1229 left
            var start = a.Escrow!.StartAt;

            var soon = await _econ.GetRenewalStatusAsync(Alice, start.AddDays(25));
            soon.DueCount.Should().Be(1);
            soon.DueFee.Should().Be(0.7771m);
            soon.Shortfall.Should().Be(0.7771m - 0.1229m);
            (await _econ.GetRenewalStatusAsync(Alice, start.AddDays(10))).DueCount.Should().Be(0);

            await _econ.SettleDueAsync(start.AddMonths(1).AddMinutes(1));
            var grace = await _econ.GetRenewalStatusAsync(Alice, start.AddMonths(1).AddMinutes(2));
            grace.GraceCount.Should().Be(1);
            grace.GraceFee.Should().Be(0.7771m);
            grace.GraceUntil.Should().Be(start.AddMonths(1).AddMinutes(1).AddDays(30));
            grace.Shortfall.Should().Be(0.6542m);
        }

        [Fact]
        public async Task Stores_get_expired_items_to_delete_only_after_the_waiting_days()
        {
            await MonthlyPricing();
            await Fund(Alice, 0.5m);                   // one copy: 0.3886 D a month, so the first renewal fails
            var a = await _econ.OpenStorageEscrowAsync(Alice, "a", 2_086_124, new[] { "sa" }, 1, "AutoRenew", Blocks(), replicas: 1, auth: TestAuth.Signed);
            a.Ok.Should().BeTrue();
            var start = a.Escrow!.StartAt;
            await _econ.SettleDueAsync(start.AddMonths(1).AddMinutes(1));       // renewal fails: grace
            var expiredAt = start.AddMonths(1).AddDays(31);
            await _econ.SettleDueAsync(expiredAt);
            (await _econ.GetEscrowAsync("a"))!.Status.Should().Be("Expired");

            (await _econ.EndedForNodeAsync("sa", expiredAt.AddDays(6))).Should().BeEmpty();
            var due = await _econ.EndedForNodeAsync("sa", expiredAt.AddDays(7));
            due.Select(e => e.Id).Should().Equal("a");
            due[0].Blocks.Select(b => b.BlockId).Should().Equal("b0");
            (await _econ.EndedForNodeAsync("sb", expiredAt.AddDays(7))).Should().BeEmpty(); // not held there
            _storage.Verify(s => s.DeactivateStoredFileAsync("a"), Times.Once);
        }

        [Fact]
        public async Task Reactions_on_an_ended_post_stop_renewing_when_its_Store_reports_them()
        {
            await MonthlyPricing();
            await Fund(Alice, 10m);
            await Fund(Bob, 10m);
            var post = await _econ.OpenStorageEscrowAsync(Alice, "post", 2_108, new[] { "sa" }, 1, "AutoRenew", Blocks(), auth: TestAuth.Signed);
            var like = await _econ.OpenStorageEscrowAsync(Bob, "like", 500, new[] { "sa" }, 1, "AutoRenew", Blocks(), auth: TestAuth.Signed);
            var elsewhere = await _econ.OpenStorageEscrowAsync(Bob, "like2", 500, new[] { "sb" }, 1, "AutoRenew", Blocks(), auth: TestAuth.Signed);
            var now = post.Escrow!.StartAt.AddDays(1);

            (await _econ.StopRenewalOfChildrenAsync("sa", "post", new[] { "like" }, now)).Should().Be(0); // post still active
            await _econ.StopRenewalAsync(Alice, new[] { "post" });
            await _econ.SettleDueAsync(post.Escrow.StartAt.AddMonths(1).AddMinutes(1));
            var ended = (await _econ.GetEscrowAsync("post"))!.EndedAt!.Value;

            (await _econ.StopRenewalOfChildrenAsync("sa", "post", new[] { "like", "like2" }, ended.AddDays(1))).Should().Be(0);
            (await _econ.StopRenewalOfChildrenAsync("sa", "post", new[] { "like", "like2" }, ended.AddDays(7))).Should().Be(1);
            (await _econ.GetEscrowAsync("like"))!.RenewalStopped.Should().BeTrue();
            (await _econ.GetEscrowAsync("like2"))!.RenewalStopped.Should().BeFalse(); // held by another Store
        }

        private async Task<List<(string FileId, string Status, long DeleteAfter)>> TermRows() =>
            (await _wallet.GetLedgerAsync(EconAccounts.Escrow("a"), 200)).OrderBy(l => l.CreatedAt) // oldest first
                .Select(l => StorageTermRow.Parse(l.Kind, l.RefId)).Where(t => t != null).Select(t => t!.Value)
                .ToList();

        [Fact]
        public async Task Storage_terms_are_booked_as_zero_ledger_rows_on_register_renewal_and_end()
        {
            await MonthlyPricing();
            await Fund(Alice, 0.9m);
            var a = await _econ.OpenStorageEscrowAsync(Alice, "a", 2_086_124, new[] { "sa", "sb" }, 1, "AutoRenew", Blocks(), auth: TestAuth.Signed);
            a.Ok.Should().BeTrue();
            var start = a.Escrow!.StartAt;
            long U(DateTime t) => StorageTermRow.Unix(t);

            // Booked with the payment, in the same ledger: a Store reads it from LedgerRows.
            (await TermRows()).Should().Equal(("a", "active", U(start.AddMonths(1).AddDays(30 + 7))));
            var row = (await _wallet.GetLedgerAsync(EconAccounts.Escrow("a"), 200)).Single(l => l.Kind == "term:active");
            row.Amount.Should().Be(0m);
            row.FromPublicKey.Should().BeNull();
            (await _econ.RecordTermRowsAsync()).Should().Be(0); // booked with the payment: the sweep has nothing to add

            await _econ.SettleDueAsync(start.AddMonths(1).AddMinutes(1)); // 0.1229 D left: renewal fails
            (await TermRows()).Last().Status.Should().Be("grace");

            var expiredAt = start.AddMonths(1).AddDays(31);
            await _econ.SettleDueAsync(expiredAt);
            (await TermRows()).Last().Should().Be(("a", "ended", U(expiredAt.AddDays(7))));

            // Zero rows move nothing: the anchored balances still match the live wallet.
            (await _econ.CreateAnchorAsync(Blocker)).LiveMismatchAccounts.Should().Be(0);
        }

        [Fact]
        public async Task Two_processes_sweeping_at_once_book_each_term_once()
        {
            await MonthlyPricing();
            await Fund(Alice, 10m);
            (await _econ.OpenStorageEscrowAsync(Alice, "a", 2_108, new[] { "sa" }, 1, "AutoRenew", Blocks(), auth: TestAuth.Signed)).Ok.Should().BeTrue();
            // An IIS recycle overlaps the old and new process: both run the first worker tick.
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Economics:DataDir"] = _dir, ["Economics:EnforceFees"] = "true", ["Economics:HardCap"] = "10000000000000",
                ["Economics:Storage:MinContractFee"] = "0.1", ["Economics:Storage:PricePerGbMonth"] = "200",
                ["Economics:Storage:ConvertPrepaidBefore"] = "2100-01-01",
            }).Build();
            var other = new EconomicsService(_wallet, new EconDocStore(config), _storage.Object, config);
            await Task.WhenAll(_econ.RecordTermRowsAsync(), other.RecordTermRowsAsync());
            await Task.WhenAll(_econ.RecordTermRowsAsync(), other.RecordTermRowsAsync());
            (await TermRows()).Should().HaveCount(1); // booked at registration; the sweeps add nothing
        }

        [Fact]
        public async Task Deleted_items_get_a_stopped_term_row()
        {
            await MonthlyPricing();
            await Fund(Alice, 10m);
            var a = await _econ.OpenStorageEscrowAsync(Alice, "a", 2_108, new[] { "sa" }, 1, "AutoRenew", Blocks(), auth: TestAuth.Signed);
            await _econ.StopRenewalAsync(Alice, new[] { "a" });
            (await TermRows()).Last().Should().Be(("a", "stopped", StorageTermRow.Unix(a.Escrow!.StartAt.AddMonths(1).AddDays(7))));
        }

        [Fact]
        public void Term_rows_parse_back_and_ignore_other_rows()
        {
            var e = new StorageTermRow.Entry("629ef0abd51305072a0ed8ea64d770c5", "active", 1798365437, 1801562237);
            StorageTermRow.Parse(StorageTermRow.Kind(e), StorageTermRow.RefId(e)).Should().Be((e.FileId, "active", 1801562237L));
            StorageTermRow.Kind(e).Length.Should().BeLessOrEqualTo(32);
            StorageTermRow.RefId(e).Length.Should().BeLessOrEqualTo(64);
            StorageTermRow.Parse("escrow:fund", e.FileId).Should().BeNull();
        }

        [Fact]
        public async Task AutoRenew_takes_nothing_from_the_wallet_then_grace_and_expiry()
        {
            await Fund(Alice, 2_000m);
            var size = 1024L * 1024 * 1024; // 800 D / month, single replica
            var open = await _econ.OpenStorageEscrowAsync(Alice, "f3", size, new[] { "sa" }, 1, "AutoRenew", Blocks(), auth: TestAuth.Signed);
            open.Ok.Should().BeTrue();
            var start = open.Escrow!.StartAt;
            var after = await _wallet.GetBalanceAsync(Alice);

            await _econ.SettleDueAsync(start.AddMonths(1).AddMinutes(1));
            var e = await _econ.GetEscrowAsync("f3");
            e!.Months.Should().Be(1);
            e.Status.Should().Be("Grace");
            (await _wallet.GetBalanceAsync(Alice)).Should().Be(after);

            await _econ.SettleDueAsync(start.AddMonths(1).AddDays(31));
            (await _econ.GetEscrowAsync("f3"))!.Status.Should().Be("Expired");
        }

        // ---------- §7 bandwidth ----------

        [Fact]
        public async Task Reads_are_counted_but_never_billed()
        {
            await Fund(Alice, 1_000_000m);
            var size = 100L * 1024 * 1024;
            (await _econ.OpenStorageEscrowAsync(Alice, "f4", size, new[] { "sa" }, 12, null, Blocks(), auth: TestAuth.Signed)).Ok.Should().BeTrue();
            var before = await _wallet.GetBalanceAsync(Alice);
            await _econ.RecordEgressAsync("sa", StoreA, "f4", 1024L * 1024 * 1024, DateTime.UtcNow); // 1 GiB
            (await _wallet.GetBalanceAsync(Alice)).Should().Be(before);
            (await _wallet.GetBalanceAsync(StoreA)).Should().Be(0m);
        }


        // ---------- §8 bonds ----------

        [Fact]
        public async Task Bond_deposit_requires_registered_node_and_withdrawal_waits()
        {
            await Fund(Alice, 1_000m);
            (await _econ.DepositBondAsync(Alice, 100m, auth: TestAuth.Signed)).Ok.Should().BeFalse();

            await Fund(StoreA, 200_000m);
            (await _econ.DepositBondAsync(StoreA, 150_000m, auth: TestAuth.Signed)).Ok.Should().BeTrue();
            (await _econ.RequiredBondAsync(StoreA)).Should().Be(100_000m);

            var (ok, _, wd) = await _econ.RequestBondWithdrawalAsync(StoreA, 50_000m, auth: TestAuth.Signed);
            ok.Should().BeTrue();
            (await _econ.ProcessBondWithdrawalsAsync(DateTime.UtcNow)).Should().Be(0);
            (await _econ.ProcessBondWithdrawalsAsync(wd!.UnlockAt.AddMinutes(1))).Should().Be(1);
            (await _econ.GetBondAsync(StoreA)).Should().Be(100_000m);
        }

        [Fact]
        public async Task Enforced_bonds_exclude_unbonded_blockers()
        {
            await Build(enforceFees: true, new() { ["Economics:Bond:Enforce"] = "true" });
            var nodes = new List<BlockCreatorNode> { new() { PublicKey = Blocker, LastSeen = DateTime.UtcNow } };
            (await _econ.PickBlockerAsync(nodes)).Should().BeNull();
            await Fund(Blocker, 500_000m);
            (await _econ.DepositBondAsync(Blocker, 500_000m, auth: TestAuth.Signed)).Ok.Should().BeTrue();
            (await _econ.PickBlockerAsync(nodes))!.PublicKey.Should().Be(Blocker);
        }

        // ---------- §9 creator economy ----------

        [Fact]
        public async Task Subscription_pays_creator_90_percent_and_gates_epoch()
        {
            await Fund(Bob, 10_000m);
            await _econ.SetPlanAsync(Alice, 1_000m);
            var (ok, _, _, sub) = await _econ.SubscribeAsync(Bob, Alice, 2, 2_000m, TestAuth.Signed);
            ok.Should().BeTrue();
            (await _wallet.GetBalanceAsync(Alice)).Should().Be(1_800m);
            (await _wallet.GetBalanceAsync(Bob)).Should().Be(8_000m);

            var now = EconomicsService.Epoch(DateTime.UtcNow);
            (await _econ.IsSubscribedAsync(Bob, Alice, now)).Should().BeTrue();
            (await _econ.IsSubscribedAsync(Bob, Alice, EconomicsService.NextEpoch(now))).Should().BeTrue();
            (await _econ.IsSubscribedAsync(Bob, Alice, sub!.PaidThroughEpoch == now ? EconomicsService.NextEpoch(now) : EconomicsService.NextEpoch(EconomicsService.NextEpoch(now)))).Should().BeFalse();
            (await _econ.ListSubscribersAsync(Alice)).Should().ContainSingle(s => s.SubscriberPublicKey == Bob);
        }

        [Theory]
        [InlineData("subscribers:2026-11", true)]
        [InlineData("subscribers:2026-13", false)]
        [InlineData("followers:2026", false)]
        [InlineData("subscribers-v2:2026-11", true)]   // PRE v2: per-tag author keys
        [InlineData("followers-v2:2026-11", false)]
        public void Subscriber_tag_parsing(string tag, bool expected) =>
            EconomicsService.TryParseSubscriberTag(tag, out _).Should().Be(expected);

        [Fact]
        public async Task Any_key_may_be_tipped_without_registering_but_not_a_malformed_one()
        {
            await Fund(Bob, 1_000m);
            (await _econ.TipAsync(Bob, "nobody", 100m, null, auth: TestAuth.Signed)).Status.Should().Be(400);
            var fresh = new NBitcoin.Key().PubKey.ToHex();                 // a key that never registered anywhere
            (await _econ.TipAsync(Bob, fresh, 100m, "post-1", auth: TestAuth.Signed)).Ok.Should().BeTrue();
            (await _wallet.GetBalanceAsync(fresh)).Should().Be(90m);
        }

        // ---------- §4 redemption & reserve ----------

        [Fact]
        public async Task Redemption_requires_kyc_and_returns_D_to_issuance()
        {
            var (_, _, order) = await _wallet.CreateTopUpOrderAsync(Alice, 1_000_000m, "transfer");
            await _wallet.CompleteTopUpOrderAsync(order!.Id); // 970,000 D, reserve 970,000 VND
            await _wallet.TransferAsync(Alice, StoreA, 200_000m, auth: TestAuth.Signed);

            (await _econ.RequestRedemptionAsync(StoreA, 200_000m, auth: TestAuth.Signed)).Status.Should().Be(403);
            await _econ.SetPayeeAsync(StoreA, true, "node", "VCB-123");
            (await _econ.RequestRedemptionAsync(StoreA, 50_000m, auth: TestAuth.Signed)).Status.Should().Be(400); // below minimum

            var (ok, _, _, req) = await _econ.RequestRedemptionAsync(StoreA, 200_000m, auth: TestAuth.Signed);
            ok.Should().BeTrue();
            req!.Status.Should().Be("pending");
            req.PayoutVnd.Should().Be(198_000m);

            var issuanceBefore = await _wallet.GetBalanceAsync(_wallet.TreasuryKey);
            (await _econ.MarkRedemptionPaidAsync(req.Id, null)).Ok.Should().BeFalse(); // needs Super Admin's signature
            (await _econ.MarkRedemptionPaidAsync(req.Id, null, "sa-signature")).Ok.Should().BeTrue();
            (await _wallet.GetLedgerAsync(EconAccounts.ProtocolOps, 20)).Where(e => e.Kind == "redeem:fee").Should().OnlyContain(e => e.Auth != null && e.Auth.Contains("SUPERADMIN"));
            (await _wallet.GetBalanceAsync(_wallet.TreasuryKey)).Should().Be(issuanceBefore + 198_000m);
            (await _wallet.GetBalanceAsync(EconAccounts.ProtocolOps)).Should().Be(2_000m);
        }

        [Fact]
        public async Task Rejected_redemption_refunds_payee()
        {
            await Fund(StoreA, 150_000m);
            await _econ.SetPayeeAsync(StoreA, true, "node", null);
            var (_, _, _, req) = await _econ.RequestRedemptionAsync(StoreA, 150_000m, auth: TestAuth.Signed);
            (await _econ.RejectRedemptionAsync(req!.Id, "bank details wrong")).Ok.Should().BeTrue();
            (await _wallet.GetBalanceAsync(StoreA)).Should().Be(150_000m);
        }

        // ---------- every debit of a user's D needs their signature ----------

        [Fact]
        public async Task Nothing_takes_a_users_D_without_their_signed_request()
        {
            await Fund(Alice, 1_000m);
            await Fund(EconAccounts.NetworkFund, 100m);
            (await _wallet.TransferAsync(Alice, Bob, 10m)).Error.Should().Contain("owner's signed request");
            (await _wallet.SettleFeeAsync(Alice, 10m, FeeTypes.Storage, new[] { (StoreA, 1m) }, "c", "x")).Ok.Should().BeFalse();
            (await _econ.TipAsync(Alice, Bob, 5m, null)).Ok.Should().BeFalse();
            (await _econ.ChargeTxFeeAsync("Follow", Alice, "t-nosig")).Status.Should().Be(402); // no signed fee
            (await _econ.ChargeTxFeeAsync("Follow", Alice, "t-low", 0.5m, TestAuth.Signed)).Status.Should().Be(402);
            (await _econ.ChargeTxFeeAsync("Follow", Alice, "t-id", 1m, TestAuth.Signed, idSigned: false)).Status.Should().Be(400);
            (await _wallet.GetBalanceAsync(Alice)).Should().Be(1_000m);
            // System accounts need no user signature.
            (await _wallet.ApplyMovesAsync(new[] { new LedgerMove(EconAccounts.NetworkFund, Bob, 1m, "grant", null) }, null)).Ok.Should().BeTrue();
        }

        [Fact]
        public async Task A_signed_debit_keeps_the_request_on_each_of_its_rows_and_only_there()
        {
            await Fund(Alice, 100m);
            (await _wallet.SettleFeeAsync(Alice, 10m, FeeTypes.Storage, new[] { (StoreA, 1m) }, "c-1", "x", auth: TestAuth.Signed)).Ok.Should().BeTrue();
            var rows = (await _wallet.GetLedgerAsync(Alice, 20)).Where(e => e.RefId == "c-1").ToList();
            rows.Should().NotBeEmpty();
            rows.Should().OnlyContain(e => e.FromPublicKey == Alice && e.Auth != null && e.Auth.Contains("test-signature"));
            (await _wallet.GetLedgerAsync(Alice, 20)).Where(e => e.FromPublicKey != Alice)
                .Should().NotBeEmpty().And.OnlyContain(e => e.Auth == null); // her top-up came from a system account
        }

        [Fact]
        public async Task Subscription_takes_only_the_amount_the_subscriber_signed()
        {
            await Fund(Bob, 10_000m);
            await _econ.SetPlanAsync(Alice, 1_000m);
            (await _econ.SubscribeAsync(Bob, Alice, 2, 1_000m, TestAuth.Signed)).Status.Should().Be(409); // price is 2,000
            (await _econ.SubscribeAsync(Bob, Alice, 2, null, TestAuth.Signed)).Status.Should().Be(409);
            (await _wallet.GetBalanceAsync(Bob)).Should().Be(10_000m);
        }

        [Fact]
        public async Task Slashing_waits_for_inspectors_and_leaves_the_bond_alone()
        {
            await Fund(StoreA, 200_000m);
            (await _econ.DepositBondAsync(StoreA, 100_000m, TestAuth.Signed)).Ok.Should().BeTrue();
            (await _econ.SlashAsync(StoreA, 10m, "test", null)).Should().BeNull();
            (await _econ.GetBondAsync(StoreA)).Should().Be(100_000m);
        }

        // ---------- §5 tx fees ----------

        [Fact]
        public async Task Every_tx_is_paid_by_its_sender()
        {
            await Fund(EconAccounts.NetworkFund, 100m);
            await Fund(Alice, 100m);

            var follow = await _econ.ChargeTxFeeAsync("Follow", Alice, "t1", 1m, TestAuth.Signed);
            follow.Ok.Should().BeTrue();
            follow.Payer.Should().Be(Alice);
            (await _wallet.GetBalanceAsync(Alice)).Should().Be(99m);
            (await _wallet.GetBalanceAsync(EconAccounts.NetworkFund)).Should().Be(100.1m); // gets its 10% share, pays nothing

            var transfer = await _econ.ChargeTxFeeAsync("Transfer", Alice, "t2", 1m, TestAuth.Signed);
            transfer.Payer.Should().Be(Alice);
            (await _wallet.GetBalanceAsync(Alice)).Should().Be(98m);
            (await _wallet.GetBalanceAsync(EconAccounts.BlockerFeePool)).Should().Be(1.6m);

            (await _econ.PayoutBlockerPoolAsync(Blocker)).Should().Be(1.6m);
            (await _wallet.GetBalanceAsync(Blocker)).Should().Be(1.6m);
        }

        // ---------- §11 anchors ----------

        [Fact]
        public async Task Anchor_roots_are_reproducible_from_published_entries()
        {
            await Fund(Alice, 5m);
            var a1 = await _econ.CreateAnchorAsync(Blocker);
            a1.Seq.Should().Be(1);
            a1.EntryCount.Should().Be(2); // genesis + fund

            var (anchor, entries) = await _econ.GetAnchorEntriesAsync(1);
            EconomicsService.MerkleRoot(entries.Select(EconomicsService.LedgerLeaf)).Should().Be(anchor!.LedgerRoot);

            (await _econ.CreateAnchorAsync(Blocker)).Seq.Should().Be(1); // nothing new → same anchor
            await Fund(Bob, 1m);
            var a2 = await _econ.CreateAnchorAsync(Blocker);
            a2.Seq.Should().Be(2);
            a2.EntryCount.Should().Be(1);
            a2.LedgerRoot.Should().NotBe(a1.LedgerRoot);
        }
    }
}
