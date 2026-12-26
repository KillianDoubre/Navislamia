namespace Navislamia.E2ETests.Scenarios;

/// <summary>The HuntaHolic merchant that sells boxes for talent points, and what the periodic save keeps.</summary>
public sealed class HuntaholicShopTests : Scenario
{
    private const int Merchant = 10022, SmallBox = 1100703;
    private const long Price = 20_000;

    [Test]
    public async Task A_box_is_bought_with_talent_points_that_are_there()
    {
        var player = await EnterAsync(new Setup { At = (6600, 7110), Character = c => c.Jp = 110_000 });

        await CounterAsync(player);
        player.Mark();
        player.Choose("hunterholic_jpbox_sell(3)");
        await player.LineAsync("@SCRIPT", "@91000273");

        await CounterAsync(player);
        player.Mark();
        player.Choose("hunterholic_jpbox_sell(1)");
        await player.LineAsync("@SCRIPT", "@91000272");
        await player.SettleAsync();
        (player.Jp, player.CountOf(SmallBox)).Should().Be((110_000 - Price, 1));

        await CounterAsync(player);
        await CheatEconomyTests.BurstAsync(player, Enumerable.Repeat(Wire.Frame(3001, Said("hunterholic_jpbox_sell(1)")), 10));
        player.Jp.Should().Be(110_000 - Price * player.CountOf(SmallBox)).And.BeGreaterThanOrEqualTo(0);

        var (jp, boxes) = (player.Jp, player.CountOf(SmallBox));
        await player.DisconnectAsync();
        var saved = await Saved.OfAsync(player);
        (saved.Jp, saved.InBag(SmallBox)).Should().Be((jp, boxes));
    }

    [Test]
    public async Task A_character_in_the_world_is_saved_from_time_to_time()
    {
        var player = await EnterAsync(new Setup { Admin = true, At = Places.Ground() });
        await player.CommandAsync("/exp 100");
        await player.WalkAsync(player.X + 60, player.Y);
        var walked = player.X;

        async Task<bool> SavedAsync()
        {
            await using var db = GameWorld.Telecaster();
            var row = await db.Characters.FindAsync((long)player.Id);
            return row!.Exp == player.Exp && MathF.Abs(row.Position![0] - walked) < 30;
        }

        var limit = DateTime.UtcNow.AddSeconds(40);
        while (!await SavedAsync())
        {
            if (DateTime.UtcNow > limit) throw new AssertionException("nothing was saved while the player was in the world");
            await Task.Delay(500);
        }

        (await player.AskAsync(204, player.Handle, 0u)).Should().NotBe(ResultCode.Success, "still in the world");
    }

    private static object[] Said(string trigger)
    {
        var bytes = System.Text.Encoding.ASCII.GetBytes(trigger);
        return new object[] { (ushort)bytes.Length, bytes };
    }

    private static async Task CounterAsync(Player player)
    {
        await player.TalkAsync(Merchant);
        await player.ChooseForPageAsync("huntaholic_market()");
        var page = await player.ChooseForPageAsync("hunterholic_jpbox()");
        page.Offers("hunterholic_jpbox_sell(1)").Should().BeTrue();
    }
}
