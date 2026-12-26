using Microsoft.EntityFrameworkCore;

namespace Navislamia.E2ETests.Scenarios;

/// <summary>The pass of the Hidden Village: thirty days for the account, with a ticket back.</summary>
public sealed class HiddenVillagePassTests : Scenario
{
    private const int Pass = 910000, Ticket = 910023, State = 9004;

    private static async Task ShownAsync(Player player)
    {
        await player.UntilAsync(() => player.Everything(505).Any(f => f.I32(13) == State && f.U16(17) == 1), "the state of the pass");
        await player.UntilAsync(() => player.CountOf(Ticket) == 1, "the ticket");
    }

    [Test]
    public async Task A_pass_taken_out_of_the_item_shop_opens_at_once()
    {
        var player = await EnterAsync(new Setup { At = Places.Quiet() });
        await using (var db = GameWorld.Telecaster())
        {
            var account = await db.Characters.Where(c => c.Id == player.Id).Select(c => c.AccountId).SingleAsync();
            db.PaidItems.Add(new Navislamia.Game.DataAccess.Entities.Telecaster.PaidItemEntity
                { AccountId = account, ItemCode = Pass, ItemCount = 1, RestItemCount = 1 });
            await db.SaveChangesAsync();
        }

        player.Say("/cstorage");
        var list = await player.ExpectAsync(10004, f => f.U16(7) == 1, what: "the pass in the storage of the shop");
        player.Send(10005, list.U32(9), (ushort)1);
        await player.ExpectResultAsync(10005);
        await ShownAsync(player);
        player.CountOf(Pass).Should().Be(0, "it does not go through the bag");
    }

    [Test]
    public async Task A_pass_gives_its_state_and_one_ticket_adds_up_and_comes_back_at_login()
    {
        var player = await EnterAsync(new Setup { At = Places.Quiet(), Items = new[] { (Pass, 2L) } });
        (await player.UseAsync(player.Item(Pass))).Should().Be(ResultCode.Success);
        await ShownAsync(player);
        await player.UntilAsync(() => player.CountOf(Pass) == 1, "the pass spent");
        await player.UseAsync(player.Item(Pass));
        await player.UntilAsync(() => player.CountOf(Pass) == 0, "the second pass spent");
        await player.SettleAsync();
        player.CountOf(Ticket).Should().Be(1, "one ticket whatever the passes");

        await using (var db = GameWorld.Telecaster())
        {
            var account = await db.Characters.Where(c => c.Id == player.Id).Select(c => c.AccountId).SingleAsync();
            (await db.AccountPasses.SingleAsync(p => p.AccountId == account)).ExpiresAt
                .Should().BeCloseTo(DateTime.UtcNow.AddDays(60), TimeSpan.FromMinutes(2));
        }

        await player.ReconnectAsync();
        await ShownAsync(player);
        player.Everything(505).Count(f => f.I32(13) == State && f.U16(17) == 1).Should().BeGreaterThan(0);
        await player.SettleAsync();
        player.CountOf(Ticket).Should().Be(1);
    }
}
