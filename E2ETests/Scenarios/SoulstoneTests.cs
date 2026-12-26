using Microsoft.EntityFrameworkCore;
using Navislamia.LoadTest;

namespace Navislamia.E2ETests.Scenarios;

/// <summary>The jeweller: its windows, the stones it sets and the ones it refills for lak.</summary>
public sealed class SoulstoneTests : Scenario
{
    private const int Jeweller = 1087, Sword = 102101, Stone = 805401;
    internal const string Craft = "show_soulstone_craft_window()", Repair = "show_soulstone_repair_window()";
    internal static readonly (int X, int Y) Shop = (7659, 6314);

    [Test]
    public async Task Stones_are_set_through_the_jewellers_window_and_refilled_for_lak()
    {
        var player = await EnterAsync(new Setup { At = Shop, Gold = 10_000, Items = new[] { (Sword, 1L), (Stone, 3L) }, Character = c => { c.Lv = 30; c.Chaos = 500; } });
        var (sword, stone) = (player.Item(Sword).Handle, player.Item(Stone).Handle);
        var set = Wire.Frame(260, sword, stone, 0u, 0u, 0u);

        await CheatEconomyTests.BurstAsync(player, new[] { set });
        player.CountOf(Stone).Should().Be(3, "no window was opened");

        await OpenAsync(player, Craft, 259);
        (await player.AskAsync(260, sword, stone, stone, stone, stone)).Should().NotBe(ResultCode.Success, "one identical stone too many");
        await CheatEconomyTests.BurstAsync(player, Enumerable.Repeat(set, 4));
        (player.CountOf(Stone), player.Gold).Should().Be((2, 9_900), "one opening sets the stones once");

        // Worn out by hand: only a fight of hours would empty it.
        await player.DisconnectAsync();
        await using (var db = GameWorld.Telecaster())
        {
            var row = await db.Items.SingleAsync(i => i.Id == sword);
            row.Endurance.Should().BePositive("the stone brought its own");
            row.Endurance = 0;
            await db.SaveChangesAsync();
        }

        await player.ReconnectAsync();
        var repair = Wire.Frame(262, player.Item(Sword).Handle, player.Item(Sword).Handle, 0u, 0u, 0u, 0u);
        await CheatEconomyTests.BurstAsync(player, new[] { repair });
        player.Received(Frames.Result).Should().NotContain(f => f.U16(7) == 262, "no window was opened");
        await OpenAsync(player, Repair, 261);
        player.Mark();
        player.Send(repair);
        (await player.ResultAsync(262)).Should().Be(ResultCode.Success);
        var paid = 500 - player.Properties["chaos"];
        paid.Should().BeInRange(1, 499);
        await CheatEconomyTests.BurstAsync(player, new[] { repair, repair });
        player.Properties["chaos"].Should().Be(500 - paid, "the window served once");
    }

    internal static async Task OpenAsync(Player player, string trigger, ushort window)
    {
        await player.TalkAsync(Jeweller);
        player.Mark();
        player.Choose(trigger);
        await player.ExpectAsync(window, what: "the jeweller's window");
    }
}
