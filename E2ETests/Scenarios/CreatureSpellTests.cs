using Navislamia.Game.Network.Packets.Enums;

namespace Navislamia.E2ETests.Scenarios;

/// <summary>One spell of every family the creatures' own trees hold, cast by a creature through to the end of its gesture.</summary>
public sealed class CreatureSpellTests : Scenario
{
    private const int Rush = 45309;
    internal const int Form = 1012, Card = 540005;
    private const byte Casting = 1, Cancelled = 3, Complete = 5;

    // Magic (231, 232, 239, 240, 241, 261, 262, 271, 273), then physical (30001, 30002, 30004, 30009, 30011, 30016, 30020)
    // and the steps of 310.
    [TestCase(45207, 45107, 45216, 45423, 45507, 45515, 45521, 45520)]
    [TestCase(45211, 45226, 45309, 45411, 45513, 45111, 47021, 47011)]
    public async Task A_creature_strikes_with_every_kind_of_blow(params int[] skills)
    {
        var (player, creature) = await CalledAsync(Places.ToughGround(), skills);
        await player.CommandAsync("/immortal");
        await StrikeWithAllAsync(player, creature, skills);
    }

    [Test]
    public async Task A_creature_strikes_only_what_its_spell_is_made_for()
    {
        // The deathblow only takes a dying monster of one group; the other blow feeds on a mark nobody left.
        const int deathblow = 47026, onAMark = 45321, group = 8;
        var (player, creature) = await CalledAsync(Places.ToughGround(), deathblow, onAMark);
        await player.CommandAsync("/immortal");
        var prey = player.NearestMonster();
        await player.WarpAsync(prey.X, prey.Y);
        prey = player.NearestMonster();
        (await CastAsync(player, CreatureOf(player), deathblow, prey.Handle)).Outcome.Should().Be(nameof(ResultCode.LimitRace));
        (await CastAsync(player, CreatureOf(player), onAMark, prey.Handle)).Outcome.Should().BeOneOf(nameof(ResultCode.NotActable), nameof(ResultCode.TooFar));

        var (x, y) = Places.GroundOfGroup(group);
        await player.WarpAsync(x, y);
        // Other monsters stroll among those of the group.
        var kind = Places.MonstersOfGroup(group);
        Seen OfTheGroup() => player.Monsters.Where(m => kind.Contains(Player.ResourceOf(m))).MinBy(player.DistanceTo)!;
        prey = OfTheGroup();
        await player.WarpAsync(prey.X, prey.Y);
        (await CastAsync(player, CreatureOf(player), deathblow, OfTheGroup().Handle)).Outcome
            .Should().Be(nameof(ResultCode.NotActable), "it is in full health");
    }

    private static async Task StrikeWithAllAsync(Player player, Seen creature, params int[] skills)
    {
        var failed = new List<string>();
        foreach (var skill in skills)
        {
            var hits = 0;
            var outcome = "";
            for (var attempt = 0; attempt < 10; attempt++)
            {
                var prey = player.Monsters.Where(m => !player.IsDead(m.Handle)).MinBy(player.DistanceTo);
                if (prey is null) break;
                // A rush (30004) needs a run-up.
                await player.WarpAsync(prey.X + (skill == Rush ? 90 : 0), prey.Y);
                creature = CreatureOf(player);
                prey = player.Monsters.Where(m => !player.IsDead(m.Handle)).MinBy(player.DistanceTo) ?? prey;
                // A spell that missed is cast again: not after its own cool time.
                if (attempt > 0) await player.CommandAsync("/resetcd");
                (outcome, hits) = await CastAsync(player, creature, skill, prey.Handle);
                if (outcome.Length == 0 && hits > 0) break;
            }

            if (outcome.Length > 0 || hits == 0) failed.Add($"{skill}: {(outcome.Length > 0 ? outcome : "no hit")}");
        }

        ResourceTableTests.Nothing(failed);
    }

    // 353, 501, 502, 508, 521, 522, 301, 302, 701, 702, 30601.
    [TestCase(47017, 45108, 47020, 45508, 46011, 46031)]
    [TestCase(45714, 46008, 45012, 47002, 45307)]
    public async Task A_creature_helps_with_every_kind_of_spell(params int[] skills)
    {
        var (player, creature) = await CalledAsync(Places.DevaTown, skills);
        var failed = new List<string>();
        foreach (var skill in skills)
        {
            var (outcome, _) = await CastAsync(player, creature, skill, player.Handle);
            var onItself = outcome.Length > 0 ? (await CastAsync(player, creature, skill, creature.Handle)).Outcome : "";
            if (onItself.Length > 0) failed.Add($"{skill}: {outcome} on its master, {onItself} on itself");
        }

        ResourceTableTests.Nothing(failed);
    }

    [Test]
    public async Task A_creature_raises_the_dead_and_feeds_on_the_corpses()
    {
        const int raise = 45408, feed = 47006;
        var at = Places.ToughGround();
        var (player, creature) = await CalledAsync(at, raise, feed);
        var friend = await EnterAsync(new Setup { Admin = true, At = at, Character = c => c.Lv = 60 });
        await player.UntilAsync(() => player.Sees(friend) && friend.Sees(player), "each other");
        await Player.FormPartyAsync(player, friend);
        friend.Say("/die");
        await friend.UntilAsync(() => friend.Hp == 0, "its death");
        var (outcome, _) = await CastAsync(player, creature, raise, friend.Handle);
        outcome.Should().BeEmpty("a creature raises a member of the party of its master");
        await friend.UntilAsync(() => friend.Hp > 0, "the friend on its feet");

        // The creature of a dead master obeys no longer.
        player.Say("/die");
        await player.UntilAsync(() => player.Hp == 0, "the death of the master");
        player.Mark();
        player.CastBy(creature.Handle, raise, player.Handle);
        await player.ExpectNothingAsync(401, f => f.U32(10) == creature.Handle, TimeSpan.FromSeconds(2), "a spell of the creature");
        (await player.AskAsync(513, player.Handle, (sbyte)0)).Should().Be(ResultCode.Success);
        await player.UntilAsync(() => player.Hp > 0, "the master on its feet");
        await player.WarpAsync(at.X, at.Y);
        await player.UntilAsync(() => player.World.Values.Any(s => s.Kind == Seen.SummonKind && s.Enter.U32(64) == player.Handle), "its creature");

        var prey = player.NearestMonster();
        await player.WarpAsync(prey.X, prey.Y);
        creature = CreatureOf(player);
        prey = player.NearestMonster();
        (await CastAsync(player, creature, feed, prey.Handle)).Outcome.Should().NotBeEmpty("it lives");
        await player.CommandAsync("/doit");
        await player.UntilAsync(() => player.IsDead(prey.Handle), "a corpse");
        (await CastAsync(player, creature, feed, prey.Handle)).Outcome.Should().BeEmpty();
    }

    /// <summary>A creature called where nothing disturbs the call, then taken where it has to act.</summary>
    private async Task<(Player Player, Seen Creature)> CalledAsync((int X, int Y) at, params int[] skills)
    {
        var player = await EnterAsync(new Setup
        {
            Admin = true, At = Places.Quiet(), Items = new[] { (691207, 5L), (691211, 5L), (691228, 5L) },
            Creatures = new[] { new Creature(Form, Card, Level: 100, Skills: skills.Select(id => (id, (byte)1)).ToArray()) }
        });
        await player.CommandAsync("/level 100");
        await CreatureTests.SummonAsync(player, player.Item(Card));
        await player.WarpAsync(at.X, at.Y);
        return (player, CreatureOf(player));
    }

    private static Seen CreatureOf(Player player) => player.World.Values.Single(s => s.Kind == Seen.SummonKind && s.Enter.U32(64) == player.Handle);

    /// <summary>Casts and waits for the end: what went wrong, empty when nothing did, and how many hits were announced.</summary>
    private static async Task<(string Outcome, int Hits)> CastAsync(Player player, Seen creature, int skill, uint target)
    {
        for (var attempt = 0; ; attempt++)
        {
            player.Mark();
            player.CastBy(creature.Handle, skill, target);
            byte[][] Of() => player.Received(401).Where(f => f.U16(7) == skill && f.U32(10) == creature.Handle).ToArray();
            try
            {
                await player.UntilAsync(() => Of().Any(f => f.U8(31) is Complete or Cancelled || f.U8(31) == Casting && f.U16(52) != 0),
                    $"the end of {skill}", TimeSpan.FromSeconds(15));
            }
            catch (AssertionException)
            {
                return ("it never ended", 0);
            }

            var frames = Of();
            var refusal = frames.Where(f => f.U8(31) == Casting).Select(f => (ResultCode)f.U16(52)).FirstOrDefault(code => code != ResultCode.Success);
            if (refusal is (ResultCode.NotActable or ResultCode.CoolTime) && attempt < 4)
            {
                // The common delay of the spell before.
                await Task.Delay(500);
                continue;
            }

            if (refusal != ResultCode.Success) return (refusal.ToString(), 0);
            if (frames.Any(f => f.U8(31) == Cancelled)) return ("cancelled", 0);
            return ("", frames.Where(f => f.U8(31) is 0 or 4).Sum(f => (int)f.U16(55)));
        }
    }
}
