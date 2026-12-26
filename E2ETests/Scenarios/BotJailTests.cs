using Microsoft.EntityFrameworkCore;
using Navislamia.LoadTest;

namespace Navislamia.E2ETests.Scenarios;

/// <summary>What flags a player as a bot, and what the Abyss does to them. The draw that sends them there is a unit test's.</summary>
public sealed class BotJailTests : Scenario
{
    private const int Nemesis = 5997, Coin = 602001;
    private static readonly (int X, int Y) Abyss = (186987, 160009);

    private static async Task<bool> FlaggedAsync(Player player)
    {
        await using var db = GameWorld.Telecaster();
        return await db.Characters.Where(c => c.Id == player.Id).Select(c => c.AutoUsed).SingleAsync();
    }

    private static async Task ExpectFlagAsync(Player player)
    {
        for (var i = 0; i < 30 && !await FlaggedAsync(player); i++) await Task.Delay(100);
        (await FlaggedAsync(player)).Should().BeTrue();
    }

    [Test]
    public async Task Requests_the_client_cannot_send_flag_the_account()
    {
        var players = await EnterAsync(new Setup { At = Places.Quiet(), Items = new[] { (Coin, 5L) } }, new Setup { At = Places.Quiet() },
            new Setup { At = Places.Quiet(), Items = new[] { (Coin, 5L) } });
        var (dropper, mixer, honest) = (players[0], players[1], players[2]);

        dropper.Send(203, dropper.Item(Coin).Handle, 0);
        await dropper.ExpectAsync(505, f => f.I32(13) == Nemesis && f.U16(17) > 0, what: "the state of the bots");
        await ExpectFlagAsync(dropper);
        dropper.CountOf(Coin).Should().Be(5);

        // Ten materials announced and none sent.
        mixer.Send(256, 0u, (ushort)1, (ushort)10);
        await mixer.ExpectAsync(28, what: "the reason of the disconnect");
        await mixer.UntilAsync(() => !mixer.Connected, "the end of the connection");
        await ExpectFlagAsync(mixer);

        honest.Send(203, honest.Item(Coin).Handle, 1);
        (await honest.ExpectAsync(205)).U8(11).Should().Be(1);
        await honest.SettleAsync();
        (await FlaggedAsync(honest)).Should().BeFalse();
    }

    [Test]
    public async Task The_staff_flags_a_player_and_clears_them()
    {
        var players = await EnterAsync(new Setup { Admin = true, At = Places.Quiet() }, new Setup { At = Abyss });
        var (staff, bot) = (players[0], players[1]);
        (await staff.CommandAsync($"/set_auto_user {bot.Name} 1")).Should().Be($"{bot.Name}: auto_user 1.");
        await bot.ExpectAsync(505, f => f.I32(13) == Nemesis && f.U16(17) > 0, what: "the state of the bots");
        await ExpectFlagAsync(bot);

        bot.Mark();
        bot.Send(Frames.MoveRequestFrame(bot.Handle, bot.X, bot.Y, Player.Tick(), bot.X + 5, bot.Y + 5));
        await bot.ExpectAsync(8, f => f.U32(11) == bot.Handle, what: "a short walk");

        bot.Mark();
        (await staff.CommandAsync($"/set_auto_user {bot.Name} 0")).Should().Be($"{bot.Name}: auto_user 0.");
        await bot.ExpectAsync(505, f => f.I32(13) == Nemesis && f.U16(17) == 0, what: "the end of the state");
        (await FlaggedAsync(bot)).Should().BeFalse();
        (await staff.CommandAsync("/set_auto_user Nobodyatall 1")).Should().Be("Player not found.");
    }
}
