namespace Navislamia.E2ETests.Scenarios;

/// <summary>A secret dungeon: the key monster somewhere in its area, the portal its death opens, and the way out.</summary>
public sealed class SecretDungeonTests : Scenario
{
    private const int Carbuncle = 10070016, Portal = 70191;

    /// <summary>The boxes where the Carbuncle of the area may stand.</summary>
    private static readonly (int Left, int Top, int Right, int Bottom)[] Boxes =
    {
        (218495, 59094, 218852, 59430), (220303, 63086, 220723, 63435), (224615, 61172, 224953, 61512), (222423, 59335, 222753, 59731),
        (224084, 56787, 224988, 57695), (222083, 56712, 222773, 57034), (221512, 61994, 222780, 62506)
    };

    [Test]
    public async Task The_key_monster_opens_a_portal_that_everybody_may_take()
    {
        var players = await EnterAsync(new Setup { Admin = true }, new Setup { Admin = true });
        var (hunter, companion) = (players[0], players[1]);
        foreach (var player in players)
        {
            await player.CommandAsync("/level 150");
            await player.CommandAsync("/immortal");
        }

        var key = await FindAsync(hunter);
        await hunter.WarpAsync(key.X, key.Y);
        await companion.WarpAsync(key.X, key.Y);
        key = hunter.Monsters.First(m => Player.ResourceOf(m) == Carbuncle);
        await hunter.SlayAsync(key);

        foreach (var player in players)
        {
            await DungeonTests.UseAsync(player, Portal);
            await DungeonTests.ConfirmAsync(player);
            await player.ExpectAsync(12, timeout: TimeSpan.FromSeconds(12), what: "the secret dungeon");
            await player.SettleAsync();
            player.Layer.Should().Be(0, "a secret dungeon is shared");
            player.X.Should().BeInRange(112_896, 129_024);
        }

        hunter.Sees(companion).Should().BeTrue();

        // Nobody waits at the entrance: the guardians stand further in.
        await hunter.WarpAsync(121_947, 26_900);
        await hunter.UntilAsync(() => hunter.Monsters.Any(), "the monsters of the dungeon");
    }

    private static async Task<Seen> FindAsync(Player player)
    {
        // The first round may start before the server has put the monster down.
        for (var round = 0; round < 3; round++)
        foreach (var box in Boxes)
        {
            for (var x = box.Left + 150; x < box.Right + 300; x += 600)
            for (var y = box.Top + 150; y < box.Bottom + 300; y += 600)
            {
                await player.WarpAsync(x, y);
                await player.SettleAsync();
                if (player.Monsters.FirstOrDefault(m => Player.ResourceOf(m) == Carbuncle && !player.IsDead(m.Handle)) is { } key) return key;
            }
        }

        throw new AssertionException("no key monster in any of its boxes");
    }
}
