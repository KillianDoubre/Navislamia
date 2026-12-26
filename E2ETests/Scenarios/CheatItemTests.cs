using Navislamia.Game.Services.GmCommands;
using Navislamia.LoadTest;

namespace Navislamia.E2ETests.Scenarios;

/// <summary>A modified client against what the client greys out: bound items, commands, titles, gifts of the altar.</summary>
public sealed class CheatItemTests : Scenario
{
    private const int Bound = 910002, Sword = 112101, Potion = 602001, BlessedReward = 3620026;

    [Test]
    public async Task A_bound_or_worn_item_leaves_the_bag_by_no_way()
    {
        var player = await EnterAsync(new Setup { At = (8306, 6850), Items = new[] { (Bound, 1L), (Sword, 1L) }, Character = c => c.Lv = 30 });
        await NpcTests.OpenShopAsync(player, 1007, "open_market( 'flat_sum_deva_etc' )");
        (await player.EquipAsync(player.Item(Sword), 0)).Should().Be(ResultCode.Success);
        var bound = player.Item(Bound).Handle;
        var worn = player.Item(Sword).Handle;

        foreach (var item in new[] { bound, worn })
        {
            (await player.AskAsync(252, item, (ushort)1)).Should().NotBe(ResultCode.Success, "sold");
            (await player.AskAsync(258, 0L, 0, (byte)1, item, 1L)).Should().NotBe(ResultCode.Success, "given to the altar");
            player.Mark();
            player.Send(203, item, 1);
            (await player.ExpectAsync(205, what: "the answer to the drop")).U8(11).Should().Be(0, "dropped");
        }

        (await player.AskAsync(208, (byte)1, worn, 1L)).Should().NotBe(ResultCode.Success, "destroyed on the body");
        await player.DisconnectAsync();
        var saved = await Saved.OfAsync(player);
        (saved.InBag(Bound), saved.InBag(Sword), saved.Gold).Should().Be((1, 1, 0));
    }

    [Test]
    public async Task No_staff_command_answers_a_player()
    {
        var player = await EnterAsync(new Setup { Items = new[] { (Potion, 1L) } });
        var unknown = await player.CommandAsync("/nimportequoi 5");
        var (x, y) = (player.X, player.Y);
        var (level, exp, jp) = (player.Level, player.Exp, player.Jp);

        foreach (var command in GmCommandCatalog.All.Where(c => c.Privileged))
            (await player.CommandAsync($"/{command.Name} 5"))
                .Should().Be(unknown.Replace("nimportequoi", command.Name), $"/{command.Name} is not told to exist");

        (player.Gold, player.Level, player.Exp, player.Jp, player.CountOf(Potion)).Should().Be((0, level, exp, jp, 1));
        (player.X, player.Y).Should().Be((x, y));
    }

    [Test]
    public async Task A_title_that_was_not_earned_is_not_worn()
    {
        var player = await EnterAsync();
        var strength = player.Everything(1000).Last(f => f.U8(95) == 0);

        await player.CommandAsync("/title 101");
        await player.CommandAsync("/subtitle 1 101");
        await player.ReconnectAsync();

        player.Everything(1000).Last(f => f.U8(95) == 0).Should().Equal(strength, "nothing it gives");
    }

    [Test]
    public async Task The_altar_takes_what_is_there_and_pays_its_points_once()
    {
        // 1 000 moral points buy the first reward, once.
        var player = await EnterAsync(new Setup { Gold = 15_000_000 });
        (await player.AskAsync(258, -5L, 0, (byte)0)).Should().NotBe(ResultCode.Success);
        (await player.AskAsync(258, 15_000_001L, 0, (byte)0)).Should().Be(ResultCode.NotEnoughMoney);
        (await player.AskAsync(258, 0L, int.MaxValue, (byte)0)).Should().Be(ResultCode.NotEnoughJP);
        (await player.AskAsync(259, (byte)1, (byte)0, (ushort)1)).Should().NotBe(ResultCode.Success, "no point yet");

        await CheatEconomyTests.BurstAsync(player, Enumerable.Repeat(Wire.Frame(258, 10_000_000L, 0, (byte)0), 5));
        player.Gold.Should().Be(5_000_000, "one gift only fits the purse");

        await CheatEconomyTests.BurstAsync(player, Enumerable.Repeat(Wire.Frame(259, (byte)1, (byte)0, (ushort)1), 6)
            .Append(Wire.Frame(259, (byte)1, (byte)3, ushort.MaxValue)));
        await player.DisconnectAsync();
        var saved = await Saved.OfAsync(player);
        (saved.InBag(BlessedReward), saved.Gold).Should().Be((1, 5_000_000));
    }

    [Test]
    public async Task The_months_givers_are_ranked()
    {
        var players = await EnterAsync(new Setup { Gold = 900_000_000 }, new Setup { Gold = 1_000 });
        (await players[0].AskAsync(258, 900_000_000L, 0, (byte)0)).Should().Be(ResultCode.Success);

        players[0].Mark();
        players[0].Send(5000, (byte)0);
        var ranking = await players[0].ExpectAsync(5001, what: "the ranking");
        ranking.I64(10).Should().Be(90_000 * 10_000L);
        ranking.U16(8).Should().BeInRange(1, 10);
        ranking.Length.Should().Be(20 + 41 * ranking.U16(18));
        var rows = Enumerable.Range(0, ranking.U16(18)).Select(i => ranking.Ascii(20 + 41 * i + 2, 31));
        rows.Should().Contain(players[0].Name).And.NotContain(players[1].Name);

        players[1].Mark();
        players[1].Send(5000, (byte)0);
        (await players[1].ExpectAsync(5001)).I64(10).Should().Be(0, "it gave nothing");
    }
}
