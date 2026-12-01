using DeltaniumApi.Controllers;
using DeltaniumApi.Services;
using FluentAssertions;
using Xunit;

namespace DeltaniumApi.Tests.Services;

/// <summary>One slot at a time, for the block after the requester's tip: two Block Creators cannot fork the chain.</summary>
public class BlockSlotGateTests
{
    private const string A = "02aa", B = "02bb";
    private int _issued;

    private Func<long?, string?, Task<(object, long)>> Issue(long now) => (h, prev) =>
    {
        _issued++;
        return Task.FromResult<(object, long)>(($"slot#{_issued} {h} {prev}", now + 120));
    };

    private static Func<Task<string?>> Pick(string who) => () => Task.FromResult<string?>(who);

    [Fact]
    public async Task While_one_creator_holds_the_slot_for_a_height_nobody_else_gets_one()
    {
        var gate = new BlockSlotGate();
        var a = await gate.GrantAsync(A, 162, "id162", 1000, Pick(A), Issue(1000));
        a.Granted.Should().BeTrue();
        a.Response.Should().Be("slot#1 163 id162");
        (await gate.GrantAsync(B, 162, "id162", 1001, Pick(B), Issue(1001))).Granted.Should().BeFalse();   // the fork of 2026-12-01
        (await gate.GrantAsync(B, null, null, 1001, Pick(B), Issue(1001))).Granted.Should().BeFalse();       // nor an unbound request
        (await gate.GrantAsync(A, 162, "id162", 1002, Pick(B), Issue(1002))).Response.Should().Be("slot#1 163 id162"); // retry: same slot
        _issued.Should().Be(1);
    }

    [Fact]
    public async Task Once_the_block_exists_the_next_slot_is_for_the_next_height_and_laggards_wait()
    {
        var gate = new BlockSlotGate();
        await gate.GrantAsync(A, 162, "id162", 1000, Pick(A), Issue(1000));
        var b = await gate.GrantAsync(B, 163, "id163", 1010, Pick(B), Issue(1010));   // B has A's block 163
        b.Granted.Should().BeTrue();
        b.Response.Should().Be("slot#2 164 id163");
        gate.HighestGranted.Should().Be(163);
        (await gate.GrantAsync(A, 162, "id162", 1200, Pick(A), Issue(1200))).Granted.Should().BeFalse(); // behind 163
    }

    [Fact]
    public async Task A_slot_nobody_used_expires_and_another_creator_may_take_the_height()
    {
        var gate = new BlockSlotGate();
        await gate.GrantAsync(A, 162, "id162", 1000, Pick(A), Issue(1000));
        (await gate.GrantAsync(B, 162, "id162", 1121, Pick(B), Issue(1121))).Response.Should().Be("slot#2 163 id162");
    }

    [Fact]
    public async Task The_chosen_creator_is_still_drawn_by_weight()
    {
        var gate = new BlockSlotGate();
        (await gate.GrantAsync(A, 162, "id162", 1000, Pick(B), Issue(1000))).Granted.Should().BeFalse();
        gate.Current.Should().BeNull();
    }

    [Fact]
    public void A_bound_slot_signs_where_the_block_goes()
    {
        var p = new BlockCreatorNodeController.BlockSlotPayload
        {
            BlockerPubKey = A, IssuedAt = 1, ExpiresAt = 2, Nonce = "n", Granted = true, LedgerAnchorSeq = 5, LedgerRoot = "r", BalancesRoot = "b",
            SlotHeight = 163, PreviousId = "id162"
        };
        BlockCreatorNodeController.BlockSlotSignString(p).Should().Be("BLOCK_SLOT|02aa|1|2|n|True|5|r|b|at:163:id162");
        p.PreviousId = "";
        BlockCreatorNodeController.BlockSlotSignString(p).Should().Be("BLOCK_SLOT|02aa|1|2|n|True|5|r|b");
    }
}
