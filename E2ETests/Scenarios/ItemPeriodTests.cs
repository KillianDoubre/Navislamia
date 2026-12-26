using Microsoft.EntityFrameworkCore;
using Navislamia.Game.DataAccess.Entities.Telecaster;

namespace Navislamia.E2ETests.Scenarios;

/// <summary>The items of limited duration: wherever they are held, they leave when their time is over.</summary>
public sealed class ItemPeriodTests : Scenario
{
    /// <summary>A buff of ten seconds of life, and a ticket whose thirty hours only pass in the game.</summary>
    private const int Brief = 900100, InGame = 910012;
    private const int Cage = 690401, StorageTicket = 608410, Stored = 602001;
    private const int Form = 2101, Card = 540014;

    [Test]
    public async Task What_runs_out_leaves_the_body_the_creature_the_pet_and_the_storage()
    {
        var player = await EnterAsync(new Setup
        {
            Admin = true, At = Places.Quiet(), Items = new[] { (Cage, 1L), (StorageTicket, 1L), (Stored, 1L) },
            Creatures = new[] { new Creature(Form, Card, Level: 5) },
        });
        await CreatureTests.SummonAsync(player, player.Item(Card));
        player.Send(253, player.Item(Cage).Handle, player.Handle, new Pad(32));
        var window = await player.ExpectAsync(353, what: "the name of the pet");
        player.Send(354, window.U32(7), new Text("Rex" + player.Handle, 19));
        await player.ExpectResultAsync(354);
        await Task.Delay(300);
        if (!player.World.Values.Any(o => o.Kind == Seen.PetKind)) await player.UseAsync(player.Item(Cage));
        await player.UntilAsync(() => player.World.Values.Any(o => o.Kind == Seen.PetKind), "the pet");
        (await player.UseAsync(player.Item(StorageTicket))).Should().Be(ResultCode.Success);
        await player.ExpectAsync(211, what: "the storage");
        player.Send(212, player.Item(Stored).Handle, (byte)0, 1L);
        await player.UntilAsync(() => player.Item(Stored).InStorage, "one item stored");
        player.Send(212, 0u, (byte)4, 0L);

        var worn = player.Bag.Values.Where(i => i.Worn).ToArray();
        worn.Should().NotBeEmpty("the starter gear");
        var held = worn.Select(i => i.Handle).Concat(new[] { player.Item(Card).Handle, player.Item(Cage).Handle }).ToArray();
        await EndAsync(player, DateTime.UtcNow.AddSeconds(3));
        player.Mark();
        // Any change of the bag has it read again.
        await player.CommandAsync($"/item {Brief}");

        await player.UntilAsync(() => held.All(handle => !player.Bag.ContainsKey(handle)), "nothing left", TimeSpan.FromSeconds(8));
        await player.ExpectAsync(305, what: "the creature sent back");
        player.World.Values.Should().NotContain(o => o.Kind == Seen.PetKind || o.Kind == Seen.SummonKind);
        await player.LineAsync("@SYSTEM", $"ITEM_EXPIRE|{Card}");
        await player.LineAsync("@SYSTEM", $"ITEM_EXPIRE|{Cage}");
        player.Received(287).Select(f => f.U32(7)).Should().Contain(worn.Select(i => i.Handle), "taken off first");
        await player.ExpectAsync(303, f => f.U32(8) == 0, what: "its place in the formation is free");

        // The brief one ends by itself, ten seconds after it was made.
        await player.LineAsync("@SYSTEM", $"ITEM_EXPIRE|{Brief}", TimeSpan.FromSeconds(14));
        player.CountOf(Brief).Should().Be(0);

        await player.CommandAsync("/resetcd");
        await player.CommandAsync($"/item {StorageTicket}");
        player.Mark();
        (await player.UseAsync(player.Item(StorageTicket))).Should().Be(ResultCode.Success);
        await player.ExpectAsync(211, what: "the storage");
        await player.SettleAsync();

        await CheatEconomyTests.LeaveAsync(player);
        var saved = await Saved.OfAsync(player);
        saved.Storage.Should().BeEmpty();
        saved.Worn.Should().BeEmpty();
    }

    [Test]
    public async Task An_in_game_clock_stops_with_its_owner()
    {
        const int life = 108_000;
        var player = await EnterAsync(new Setup { Admin = true, At = Places.Quiet() });
        await player.CommandAsync($"/item {InGame}");
        await player.UntilAsync(() => player.CountOf(InGame) == 1, "the ticket");
        TimeLeft(player, InGame).Should().BeInRange(life - 5, life);

        await CheatEconomyTests.LeaveAsync(player);
        var (left, end) = await ClockAsync(player);
        left.Should().BeInRange(life - 30, life);
        end.Should().BeNull("it stands still");

        await player.ReconnectAsync();
        TimeLeft(player, InGame).Should().BeInRange(left - 5, left);
        (await ClockAsync(player)).End.Should().NotBeNull();
    }

    /// <summary><c>remain_time</c> of the last record of the item.</summary>
    private static int TimeLeft(Player player, int code) => player.Everything(207)
        .SelectMany(f => Enumerable.Range(0, f.U16(7)).Select(i => (Code: f.I32(9 + 85 * i + 4), Left: f.I32(9 + 85 * i + 54))))
        .Last(record => record.Code == code).Left;

    private static async Task<(int Left, DateTime? End)> ClockAsync(Player player)
    {
        await using var db = GameWorld.Telecaster();
        var item = await db.Items.AsNoTracking().SingleAsync(i => i.CharacterId == player.Id && i.ItemResourceId == InGame);
        return (item.RemainingTime, item.ExpiresAt);
    }

    private static async Task EndAsync(Player player, DateTime end)
    {
        await using var db = GameWorld.Telecaster();
        var account = await db.Characters.Where(c => c.Id == player.Id).Select(c => c.AccountId).SingleAsync();
        await db.Items.Where(i => i.CharacterId == player.Id || i.AccountId == account)
            .ExecuteUpdateAsync(set => set.SetProperty(i => i.ExpiresAt, end));
    }
}
