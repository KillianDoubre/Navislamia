using Navislamia.LoadTest;

namespace Navislamia.E2ETests.Scenarios;

/// <summary>The items that move a player, carry one, or cast something for it.</summary>
public sealed class TravelItemTests : Scenario
{
    private const int ReturnFeather = 910006, ReturnBackFeather = 910009, Recall = 910007, RecallAll = 910008;
    private const int Mount = 540017, MountSlot = 22, Snowball = 2000176, Bomb = 2010737, Cure = 608301, HoneyBag = 609019, Honey = 609017;
    private const int CoinBag = 690321, Coin = 690303;
    private static readonly TimeSpan Spell = TimeSpan.FromSeconds(15);

    [Test]
    public async Task A_feather_goes_home_and_the_one_it_leaves_comes_back()
    {
        var ground = Places.Ground();
        var player = await EnterAsync(new Setup { Admin = true, At = ground, Items = new[] { (ReturnFeather, 1L) } });
        await player.CommandAsync("/immortal");
        var (x, y) = (player.X, player.Y);

        // A cancelled spell keeps the feather.
        player.Mark();
        (await player.UseAsync(player.Item(ReturnFeather))).Should().Be(ResultCode.Success);
        player.Send(150, player.Handle);
        await player.ExpectNothingAsync(12, during: TimeSpan.FromSeconds(5), what: "a warp");
        player.CountOf(ReturnFeather).Should().Be(1);

        player.Mark();
        (await player.UseAsync(player.Item(ReturnFeather))).Should().Be(ResultCode.Success);
        await player.ExpectAsync(12, timeout: Spell, what: "the way home");
        await player.UntilAsync(() => player.CountOf(ReturnFeather) == 0 && player.CountOf(ReturnBackFeather) == 1, "the feather back");
        Distance(player, x, y).Should().BeGreaterThan(1_000);
        await player.SettleAsync();

        player.Mark();
        (await player.UseAsync(player.Item(ReturnBackFeather))).Should().Be(ResultCode.Success);
        await player.ExpectAsync(12, timeout: Spell, what: "the way back");
        await player.UntilAsync(() => player.CountOf(ReturnBackFeather) == 0, "the feather spent");
        Distance(player, x, y).Should().BeLessThan(5);
    }

    [Test]
    public async Task A_recall_feather_asks_the_member_who_may_refuse()
    {
        var ground = Places.Ground();
        var players = await EnterAsync(new Setup { At = ground, Items = new[] { (Recall, 2L), (RecallAll, 1L) } },
            new Setup { At = Places.DevaTown }, new Setup { At = Places.DevaTown });
        var (caller, member, stranger) = (players[0], players[1], players[2]);
        (await caller.UseAsync(caller.Item(Recall), member.Handle)).Should().NotBe(ResultCode.Success, "no party");
        await Player.FormPartyAsync(caller, member);
        (await caller.UseAsync(caller.Item(Recall), stranger.Handle)).Should().NotBe(ResultCode.Success, "not of the party");
        caller.CountOf(Recall).Should().Be(2);

        // Nobody moves before the answer, and the answer is worth one trip to where the feather was used.
        Player.MarkAll(member, stranger);
        (await caller.UseAsync(caller.Item(Recall), member.Handle)).Should().Be(ResultCode.Success);
        var window = await member.ExpectAsync(3003, what: "the call");
        window.Ascii(13, window.U16(7)).Should().Be("recall_feather_confirm_window");
        var (x, y) = (caller.X, caller.Y);
        await member.ExpectNothingAsync(12, during: TimeSpan.FromSeconds(1), what: "a warp without an answer");
        var trigger = window.Ascii(13 + window.U16(7) + window.U16(9), window.U16(11));
        stranger.Choose(trigger);
        member.Choose(trigger.Replace($"{(int)x}", $"{(int)x + 900}"));
        await member.ExpectNothingAsync(12, during: TimeSpan.FromSeconds(1), what: "a warp to a place nobody offered");
        member.Mark();
        member.Choose(trigger);
        await member.ExpectAsync(12, what: "the trip");
        await member.SettleAsync();
        Distance(member, x, y).Should().BeLessThan(60);
        stranger.Received(12).Should().BeEmpty();
        caller.CountOf(Recall).Should().Be(1);

        await member.WalkAsync(member.X + 60, member.Y);
        member.Mark();
        member.Choose(trigger);
        await member.ExpectNothingAsync(12, during: TimeSpan.FromSeconds(1), what: "a second trip");

        member.Mark();
        (await caller.UseAsync(caller.Item(RecallAll))).Should().Be(ResultCode.Success);
        await member.ExpectAsync(3003, what: "the call to the whole party");
    }

    [Test]
    public async Task A_rented_mount_carries_its_rider_until_it_gets_off()
    {
        var ground = Places.Ground();
        var players = await EnterAsync(new Setup { Admin = true, At = ground, Items = new[] { (Mount, 1L) } }, new Setup { At = ground });
        var (rider, witness) = (players[0], players[1]);
        await rider.CommandAsync("/immortal");
        var speed = await SpeedAsync(rider);

        Player.MarkAll(rider, witness);
        (await rider.UseAsync(rider.Item(Mount))).Should().Be(ResultCode.Success);
        var riding = await rider.ExpectAsync(505, f => f.U32(7) == rider.Handle && f.U16(17) > 0, what: "the riding state");
        riding.U32(19).Should().Be(uint.MaxValue, "a mount has no end");
        await witness.ExpectAsync(505, f => f.U32(7) == rider.Handle && f.I32(13) == riding.I32(13), what: "the mount seen");
        await rider.UntilAsync(() => rider.Item(Mount).Wear == MountSlot, "the mount worn");
        (await SpeedAsync(rider)).Should().BeGreaterThan(speed);

        // Neither blows nor spells from the saddle.
        rider.Mark();
        rider.Send(Frames.AttackFrame(rider.Handle, rider.NearestMonster().Handle));
        (await rider.ExpectAsync(102)).I32(15).Should().Be((int)ResultCode.AccessDenied);

        await Task.Delay(TimeSpan.FromSeconds(10.2)); // The mount's own cooldown.
        rider.Mark();
        (await rider.UseAsync(rider.Item(Mount))).Should().Be(ResultCode.Success);
        await rider.ExpectAsync(505, f => f.U32(7) == rider.Handle && f.I32(13) == riding.I32(13) && f.U16(17) == 0, what: "off the mount");
        (await SpeedAsync(rider)).Should().Be(speed);
        rider.CountOf(Mount).Should().Be(1, "a rented mount is not spent");
    }

    [Test]
    public async Task Taking_the_mount_off_its_slot_gets_the_rider_off()
    {
        var player = await EnterAsync(new Setup { At = Places.Ground(), Items = new[] { (Mount, 1L) } });
        var speed = await SpeedAsync(player);
        (await player.UseAsync(player.Item(Mount))).Should().Be(ResultCode.Success);
        await player.UntilAsync(() => player.Item(Mount).Wear == MountSlot, "the mount worn");
        player.Mark();
        (await player.UnequipAsync(MountSlot)).Should().Be(ResultCode.Success);
        await player.ExpectAsync(505, f => f.U32(7) == player.Handle && f.U16(17) == 0, what: "off the mount");
        (await SpeedAsync(player)).Should().Be(speed);
    }

    [Test]
    public async Task Thrown_items_hit_what_they_are_thrown_at_and_nothing_else()
    {
        var player = await EnterAsync(new Setup { Admin = true, At = Places.Ground(), Items = new[] { (Snowball, 3L), (Bomb, 2L) } });
        await player.CommandAsync("/immortal");

        (await player.UseAsync(player.Item(Snowball), 0x7FFFFFFF)).Should().NotBe(ResultCode.Success, "nobody there");
        player.CountOf(Snowball).Should().Be(3);

        var monster = player.NearestMonster();
        await player.WalkToAsync(monster, 30);
        player.Mark();
        (await player.UseAsync(player.Item(Snowball), monster.Handle)).Should().Be(ResultCode.Success);
        await player.ExpectAsync(505, f => f.U32(7) == monster.Handle && f.U16(17) > 0, timeout: Spell, what: "the snow on the monster");
        player.CountOf(Snowball).Should().Be(2);

        monster = player.NearestMonster();
        await player.WalkToAsync(monster, 10);
        player.Mark();
        (await player.UseAsync(player.Item(Bomb), monster.Handle)).Should().Be(ResultCode.Success);
        await player.ExpectAsync(401, f => f.U32(10) == player.Handle && f.U8(31) is 0 or 4 && f.U16(55) > 0, timeout: Spell, what: "the blast");
        player.CountOf(Bomb).Should().Be(1);
        (await player.UseAsync(player.Item(Bomb), monster.Handle)).Should().NotBe(ResultCode.Success, "a minute between two");
        player.CountOf(Bomb).Should().Be(1);
    }

    [Test]
    public async Task A_bag_gives_all_it_holds()
    {
        var player = await EnterAsync(new Setup { Items = new[] { (HoneyBag, 2L), (CoinBag, 1L) } });
        (await player.UseAsync(player.Item(HoneyBag))).Should().Be(ResultCode.Success);
        (await player.UseAsync(player.Item(CoinBag))).Should().Be(ResultCode.Success);
        await player.UntilAsync(() => player.CountOf(Honey) == 5 && player.CountOf(Coin) == 500, "the content of the bags");
        await player.ReconnectAsync();
        (player.CountOf(HoneyBag), player.CountOf(Honey), player.CountOf(CoinBag), player.CountOf(Coin)).Should().Be((1, 5, 0, 500));
    }

    private static double Distance(Player player, float x, float y) => Math.Sqrt(Math.Pow(player.X - x, 2) + Math.Pow(player.Y - y, 2));

    /// <summary>The speed the server echoes on a step.</summary>
    private static async Task<byte> SpeedAsync(Player player)
    {
        player.Mark();
        player.Send(Frames.MoveRequestFrame(player.Handle, player.X, player.Y, Player.Tick(), player.X + 3, player.Y));
        var echo = await player.ExpectAsync(8, f => f.U32(11) == player.Handle && f.U16(17) > 0, what: "the echo of the step");
        await Task.Delay(300);
        return echo.U8(16);
    }
}
