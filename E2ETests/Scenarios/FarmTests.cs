namespace Navislamia.E2ETests.Scenarios;

/// <summary>The creature farm.</summary>
public sealed class FarmTests : Scenario
{
    private const int Farmer = 11467, Ticket = 710005;

    [Test]
    public async Task A_creature_is_left_at_the_farm_and_taken_back()
    {
        var player = await EnterAsync(new Setup { Admin = true, At = Places.TameableGround(), Items = new[] { (Ticket, 20L) } });
        var card = await CreatureTests.TameAsync(player);
        await player.WarpAsync(140205, 102858);

        (await player.TalkAsync(Farmer)).Offers("show_creature_farm_window()").Should().BeTrue();
        (await player.ChooseForPageAsync("show_creature_farm_window()")).Type.Should().Be(9, "the farm window");
        (await FarmAsync(player)).Should().BeEmpty();

        // The farmer asks for an exact price; any other count is refused and spends nothing.
        var price = 0;
        for (var count = 1; count <= 12 && price == 0; count++)
        {
            player.Mark();
            player.Send(6002, card.Handle, 1, 0, player.Item(Ticket).Handle, count);
            if ((await player.ExpectAsync(6003, what: "the answer of the farmer")).U8(7) == 1) price = count;
            else player.CountOf(Ticket).Should().Be(20);
        }

        price.Should().BeGreaterThan(0);
        await player.UntilAsync(() => player.CountOf(Ticket) == 20 - price && !player.Bag.ContainsKey(card.Handle), "the card at the farm");
        (await FarmAsync(player)).Should().ContainSingle();

        // It stays there through a reconnection.
        await player.ReconnectAsync();
        player.Bag.Should().NotContainKey(card.Handle);
        (await FarmAsync(player)).Should().ContainSingle();

        player.Mark();
        player.Send(6004, card.Handle);
        (await player.ExpectAsync(6005, what: "the creature given back")).U8(7).Should().Be(1);
        await player.UntilAsync(() => player.Bag.ContainsKey(card.Handle), "the card in the bag");
        (await FarmAsync(player)).Should().BeEmpty();
    }

    [Test]
    public async Task An_enhanced_creature_is_left_nursed_once_a_day_and_taken_back()
    {
        var player = await FarmerAsync(new Creature(2101, 540014, Level: 5, Enhance: 1));
        var card = player.Item(540014);
        card.Durability.Should().Be(15);

        (await AnswerAsync(player, 6006, 6007, card.Handle)).Should().Be(0, "not at the farm");
        await LeaveAtTheFarmAsync(player, card.Handle, tickets: 20);

        var other = await FarmerAsync(new Creature(2101, 540014));
        (await AnswerAsync(other, 6006, 6007, card.Handle)).Should().Be(0, "another's creature");
        (await AnswerAsync(other, 6004, 6005, card.Handle)).Should().Be(0, "another's creature");
        (await FarmAsync(other)).Should().BeEmpty();

        var gifts = player.CountOf(710009);
        var nursed = await AnswerAsync(player, 6006, 6007, card.Handle);
        nursed.Should().BeOneOf(1, 2);
        await player.UntilAsync(() => player.CountOf(710009) == gifts + (nursed == 2 ? 1 : 0), "the gift of the day");
        (await AnswerAsync(player, 6006, 6007, card.Handle)).Should().Be(0, "once a day");
        using (var db = GameWorld.Telecaster())
        {
            // The hours of a stay, paid once whatever the number of requests.
            var stay = db.CreatureFarms.Single(f => f.CharacterId == player.Handle);
            stay.RegistrationTime = DateTime.UtcNow.AddHours(-1.5);
            stay.NursingTime = DateTime.UtcNow.AddDays(-2);
            db.SaveChanges();
        }

        player.Mark();
        for (var i = 0; i < 6; i++) player.Send(6006, card.Handle);
        await player.UntilAsync(() => player.Received(6007).Count() == 6, "the answers of the farmer");
        player.Received(6007).Count(f => f.U8(7) != 0).Should().Be(1, "one gift a day");
        player.Mark();

        // At the farm, the card is out of the bag: no other way takes it.
        player.Mark();
        player.Send(303, (byte)0, card.Handle, 0u, 0u, 0u, 0u, 0u);
        (await player.ExpectAsync(303, what: "the formation")).U32(8).Should().Be(0);
        player.Mark();
        player.Send(203, card.Handle, 1);
        (await player.ExpectAsync(205)).U8(11).Should().Be(0);

        for (var i = 0; i < 4; i++) player.Send(6004, card.Handle);
        await player.UntilAsync(() => player.Bag.ContainsKey(card.Handle), "the card in the bag");
        await player.SettleAsync();
        player.Received(6005).Count(f => f.U8(7) == 1).Should().Be(1, "it comes back once");
        player.Item(540014).Durability.Should().Be(15);
        using var after = GameWorld.Telecaster();
        after.Set<Navislamia.Game.DataAccess.Entities.Telecaster.SummonEntity>().Single(s => s.CharacterId == player.Handle)
            .Exp.Should().BeInRange(137_700, 137_700 + 5_000, "one hour, not four");
    }

    [Test]
    public async Task The_window_of_the_farm_sells_its_tickets()
    {
        var player = await FarmerAsync(new Creature(2101, 540014));
        player.Mark();
        player.Send(6008);
        var market = await player.ExpectAsync(250, what: "the market of the farm");
        market.U32(7).Should().Be(0);
        market.U16(11).Should().BeGreaterThan(0);
    }

    /// <summary>A player of level 60 in front of the farmer, the creature unformed.</summary>
    private async Task<Player> FarmerAsync(Creature creature)
    {
        var player = await EnterAsync(new Setup { Admin = true, At = (140205, 102858), Items = new[] { (Ticket, 20L) }, Creatures = new[] { creature } });
        await player.CommandAsync("/level 60");
        player.Mark();
        player.Send(303, (byte)0, 0u, 0u, 0u, 0u, 0u, 0u);
        await player.ExpectAsync(303, f => f.U32(8) == 0, what: "an empty formation");
        return player;
    }

    private static async Task<int> LeaveAtTheFarmAsync(Player player, uint card, int tickets)
    {
        for (var count = 1; count <= tickets; count++)
        {
            player.Mark();
            player.Send(6002, card, 1, 0, player.Item(Ticket).Handle, count);
            if ((await player.ExpectAsync(6003, what: "the answer of the farmer")).U8(7) != 1) continue;
            await player.UntilAsync(() => player.CountOf(Ticket) == tickets - count && !player.Bag.ContainsKey(card), "the card at the farm");
            return count;
        }

        throw new AssertionException("the farmer refused the creature");
    }

    private static async Task<int> AnswerAsync(Player player, ushort request, ushort answer, uint card)
    {
        player.Mark();
        player.Send(request, card);
        return (await player.ExpectAsync(answer)).U8(7);
    }

    /// <summary>The slots of the farm window.</summary>
    private static async Task<byte[][]> FarmAsync(Player player)
    {
        player.Mark();
        player.Send(6000);
        var frame = await player.ExpectAsync(6001, what: "the farm");
        frame.Length.Should().Be(8 + 120 * frame.U8(7));
        return frame.Skip(8).Chunk(120).ToArray();
    }
}
