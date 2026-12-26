using Navislamia.E2ETests.Infrastructure;

namespace Navislamia.E2ETests.Scenarios;

/// <summary>The spells a monster casts because its script says so, at the second it says.</summary>
public sealed class MonsterSpellTests : Scenario
{
    private const byte Fire = 0, Casting = 1, Complete = 5, Magic = 1, AddHp = 20;

    /// <summary>Every three seconds this one aims a spell of three and a half at whoever fights it.</summary>
    private const int Sorcerer = 146001, Bolt = 9513;

    /// <summary>This one heals itself as the fight begins, then strikes everyone around every ten seconds.</summary>
    private const int Guardian = 9090019, Mend = 9550;

    [Test]
    [Tests.NeedsOfficialScripts]
    public async Task A_monster_casts_its_spell_at_whoever_fights_it()
    {
        var player = await FighterAsync();
        var monster = await SeekAsync(player, Sorcerer, 149394, 144837);
        player.Mark();
        await player.FightAsync(monster, () => Of(player, monster, Bolt).Any(f => f.U8(31) == Casting));
        var fire = await player.ExpectAsync(401, f => f.U16(7) == Bolt && f.U32(10) == monster.Handle && f.U8(31) == Fire,
            TimeSpan.FromSeconds(8), "the bolt after its three and a half seconds");
        (fire.U8(57), fire.U32(58)).Should().Be((Magic, player.Handle));
        await player.ExpectAsync(401, f => f.U16(7) == Bolt && f.U32(10) == monster.Handle && f.U8(31) == Complete, what: "the end of its spell");
    }

    [Test]
    [Tests.NeedsOfficialScripts]
    public async Task A_guardian_mends_itself_then_strikes_all_who_stand_around()
    {
        var player = await FighterAsync();
        // It may see the player first and mend itself, once for the whole fight, before the player has come beside it.
        var handles = new HashSet<uint>();
        var monster = await SeekAsync(player, Guardian, 224532, 89460, handles);
        player.Mark();
        await player.FightAsync(monster, () => Mends().Any(), TimeSpan.FromSeconds(20));
        Mends().First().Hit.Should().Be((Mend, AddHp, Mends().First().Handle), "on itself, under the handle this player knows");

        await player.FightAsync(monster, () => Hits(player, monster.Handle).Any(h => h.Target == player.Handle), TimeSpan.FromSeconds(30));

        IEnumerable<(uint Handle, (int Skill, byte Type, uint Target) Hit)> Mends() =>
            handles.SelectMany(handle => Hits(player, handle).Where(h => h.Skill == Mend).Select(h => (handle, h)));
    }

    private async Task<Player> FighterAsync()
    {
        var player = await EnterAsync(new Setup { Admin = true });
        await player.CommandAsync("/level 170");
        await player.CommandAsync("/immortal"); // its neighbours bite too
        return player;
    }

    private static IEnumerable<byte[]> Of(Player player, Seen monster, int skill) =>
        player.Received(401).Where(f => f.U16(7) == skill && f.U32(10) == monster.Handle);

    private static IEnumerable<(int Skill, byte Type, uint Target)> Hits(Player player, uint monster) => player.Everything(401)
        .Where(f => f.U32(10) == monster && f.U8(31) is 0 or 4 && f.Length >= 57 + 45)
        .SelectMany(f => Enumerable.Range(0, f.U16(55)).Select(i => ((int)f.U16(7), f.U8(57 + 45 * i), f.U32(58 + 45 * i))));

    /// <summary>
    /// The only one of its kind stands somewhere in its area: the player goes from one end of it to the other, then beside
    /// it, since a wall of the dungeon may stand between them. Each warp gives it another handle: <paramref name="handles"/>
    /// takes all of them.
    /// </summary>
    private static async Task<Seen> SeekAsync(Player player, int resource, int x, int y, HashSet<uint>? handles = null)
    {
        foreach (var dx in new[] { 0, -400, 400 })
        foreach (var dy in new[] { 0, -400, 400 })
        {
            await player.WarpAsync(x + dx, y + dy);
            await player.SettleAsync();
            if (Found() is not { } found) continue;
            handles?.Add(found.Handle);
            await player.WarpAsync((int)found.X, (int)found.Y);
            await player.UntilAsync(() => Found() is not null, "the monster, close");
            var close = Found()!;
            handles?.Add(close.Handle);
            return close;
        }

        throw new AssertionException($"No monster {resource} around {x}, {y}");

        Seen? Found() => player.Monsters.FirstOrDefault(m => Player.ResourceOf(m) == resource && !player.IsDead(m.Handle));
    }
}
