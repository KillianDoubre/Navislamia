using Navislamia.E2ETests.Infrastructure;

namespace Navislamia.E2ETests.Scenarios;

/// <summary>Each family of spells, cast at real monsters: what it does is read in the hits the client draws.</summary>
public sealed class SpellTests : Scenario
{
    private const byte Damage = 0, Magic = 1, Result = 10, AddHp = 20, Rebirth = 23, Rush = 30, Chain = 41;
    private const int Sword = 103101, Shield = 210210102;

    [Test]
    public async Task The_spells_of_the_magicians_land_as_they_should()
    {
        var player = await CasterAsync();
        await ExpectHitsAsync(player, 3014, 1, Magic, AddHp);
        await ExpectHitsAsync(player, 3017, 1, Magic);
        await ExpectHitsAsync(player, 3004, 3, Magic);
        await ExpectHitsAsync(player, 45423, 5, Magic);
        await ExpectHitsAsync(player, 3027, 3, Magic);
        await ExpectHitsAsync(player, 3033, 1, Magic);
        await ExpectHitsAsync(player, 3030, 1, Magic);
    }

    [Test]
    public async Task The_spells_that_change_a_fight_without_wounding()
    {
        var player = await CasterAsync();
        // Hate drawn, hate forgotten around.
        await ExpectHitsAsync(player, 2635, 1, Result);
        await ExpectHitsAsync(player, 2637, 1, Result);

        // This one feeds on a mark, left here by the blows of a player under a state that puts it.
        await player.CommandAsync("/buff 145241 1 400");
        var isMarked = false;
        // One blow in ten: a monster may die before it.
        for (var i = 0; i < 5 && !isMarked; i++)
        {
            var marked = await PreyAsync(player);
            await player.FightAsync(marked, () => (isMarked = player.Received(505).Any(f => f.U32(7) == marked.Handle
                && f.I32(13) == 145222 && f.U16(17) > 0)) || player.IsDead(marked.Handle), TimeSpan.FromSeconds(120));
        }

        isMarked.Should().BeTrue("the mark of the state");
        await ExpectHitsAsync(player, 45323, 2, Result, Magic);

        // The chain leaps from its target to the ones around.
        await ExpectHitsAsync(player, 31312, 1, Chain);

        await LearnAsync(player, 41506);
        var prey = await PreyAsync(player);
        // The monster may resist it: several tries.
        for (var i = 0; i < 8 && !player.Received(505).Any(f => f.U32(7) == prey.Handle && f.U16(17) > 0); i++)
        {
            await player.CommandAsync("/resetcd");
            await player.CommandAsync("/heal");
            await player.CastOnAsync(41506, prey);
            await player.UntilAsync(() => player.Received(401).Any(f => f.U32(10) == player.Handle && f.U8(31) == 5), "the end of the cast");
        }

        player.Received(505).Should().Contain(f => f.U32(7) == prey.Handle && f.U16(17) > 0, "the state of the spell on the monster");
    }

    [Test]
    public async Task The_blows_of_the_fighters_land_as_they_should()
    {
        var player = await CasterAsync();
        await player.CommandAsync($"/item {Sword} 1");
        await player.CommandAsync($"/item {Shield} 1");
        (await player.EquipAsync(player.Item(Sword), 0)).Should().Be(ResultCode.Success);
        (await player.EquipAsync(player.Item(Shield), 1)).Should().Be(ResultCode.Success);

        await ExpectHitsAsync(player, 2014, 2, Damage);
        await ExpectHitsAsync(player, 2068, 1, Damage);
        await ExpectHitsAsync(player, 2638, 2, 100f, Rush, Damage);
        await ExpectHitsAsync(player, 3814, 1, Damage);
        await ExpectHitsAsync(player, 2019, 2, 100f, Rush, Damage);
    }

    [Test]
    public async Task A_burning_ground_wounds_again_and_again()
    {
        var player = await CasterAsync();
        await LearnAsync(player, 3185);
        var monster = await PreyAsync(player);
        await player.CastOnAsync(3185, monster);
        // The monster comes to strike: the player stands in the flames, or it would leave them.
        await player.UntilAsync(() => Fires(player, 3185).Any(), "the flames");
        var flames = Fires(player, 3185).First();
        await player.WalkAsync(flames.F32(18), flames.F32(22));
        await player.UntilAsync(() => Fires(player, 3185).Count(f => f.U16(55) > 0) >= 3, "three burns", TimeSpan.FromSeconds(15));
    }

    [Test]
    public async Task A_dead_companion_is_raised_where_they_lie()
    {
        var players = await EnterAsync(new Setup { Admin = true, At = (6700, 7480) }, new Setup { Admin = true, At = (6720, 7480) });
        var (healer, friend) = (players[0], players[1]);
        await healer.CommandAsync("/level 60");
        await LearnAsync(healer, 3205);
        await healer.UntilAsync(() => healer.Sees(friend), "the friend");

        healer.Mark();
        healer.Cast(3205, friend.Handle);
        (await healer.CastErrorAsync(3205)).Should().NotBe(ResultCode.Success, "a living player is not raised");

        friend.Say("/die");
        await friend.UntilAsync(() => friend.Hp == 0, "the death");
        await healer.CommandAsync("/resetcd");
        healer.Mark();
        healer.Cast(3205, friend.Handle);
        (await healer.CastErrorAsync(3205)).Should().Be(ResultCode.Success);
        var fire = await healer.ExpectAsync(401, f => f.U16(7) == 3205 && f.U8(31) == 0 && f.U16(55) > 0, TimeSpan.FromSeconds(8), "the resurrection");
        (fire.U8(57), fire.U32(58)).Should().Be((Rebirth, friend.Handle));
        await friend.UntilAsync(() => friend.Hp > 0, "the friend alive");
        friend.Hp.Should().BeLessThan(friend.Properties["max_hp"], "part of their life only");
    }

    [Test]
    public async Task A_cure_takes_the_harm_away()
    {
        var player = await CasterAsync();
        await LearnAsync(player, 3209);
        await player.CommandAsync("/buff 6003 1 60");
        player.Mark();
        player.Cast(3209, player.Handle);
        await player.ExpectAsync(505, f => f.U32(7) == player.Handle && f.I32(13) == 6003 && f.U16(17) == 0, TimeSpan.FromSeconds(5), "the harm gone");
    }

    [Test]
    public async Task Harm_and_comfort_come_beat_after_beat()
    {
        var player = await EnterAsync(new Setup { Admin = true, At = (6700, 7560) });
        await player.CommandAsync("/level 60");
        player.Mark();
        await player.CommandAsync("/buff 147122 5 10");
        var harm = await player.ExpectAsync(406, f => f.U32(11) == player.Handle && f.I32(15) == 147122, TimeSpan.FromSeconds(6), "the harm");
        harm.U16(21).Should().Be(1, "it is taken from the life");
        harm.I32(23).Should().BeGreaterThan(0);
        await player.UntilAsync(() => player.Hp == harm.I32(27) || player.Hp < player.Properties["max_hp"], "the life lost");

        player.Mark();
        await player.CommandAsync("/buff 201061 3 20");
        var comfort = await player.ExpectAsync(406, f => f.I32(15) == 201061, TimeSpan.FromSeconds(8), "the comfort");
        comfort.U32(11).Should().Be(player.Handle);
        comfort.I32(23).Should().BeGreaterThan(0);
    }

    [Test]
    public async Task Energy_is_gathered_up_to_what_the_body_holds()
    {
        var player = await EnterAsync(new Setup { Admin = true, At = (6700, 7640) });
        await player.CommandAsync("/level 60");
        await player.CommandAsync("/learn 1082 2");
        await LearnAsync(player, 2631);
        for (var gathered = 1; gathered <= 2; gathered++)
        {
            player.Mark();
            player.Cast(2631, player.Handle);
            var energy = await player.ExpectAsync(515, f => f.U32(7) == player.Handle, TimeSpan.FromSeconds(5), "the energy");
            energy.U16(11).Should().Be((ushort)gathered);
            await player.CommandAsync("/resetcd");
        }

        player.Mark();
        player.Cast(2631, player.Handle);
        await player.ExpectNothingAsync(515, f => f.U16(11) > 2, TimeSpan.FromSeconds(3), "more than the body holds");

        await player.ReconnectAsync();
        await player.UntilAsync(() => player.Everything(515).LastOrDefault()?.U16(11) == 2, "the energy kept");
    }

    [Test]
    public async Task A_meal_is_eaten_sitting_and_ends_when_the_player_stands_up()
    {
        const int meal = 609065, state = 4074;
        var player = await EnterAsync(new Setup { At = Places.Quiet(), Items = new[] { (meal, 2L) }, Character = c => c.Lv = 40 });
        player.Say("/sitdown");
        await player.SettleAsync();
        player.Mark();
        (await player.UseAsync(player.Item(meal))).Should().Be(ResultCode.Success);
        (await player.ExpectAsync(505, f => f.U32(7) == player.Handle && f.I32(13) == state, what: "the meal")).U32(19).Should().NotBe(0);

        player.Mark();
        player.Say("/standup");
        await player.ExpectAsync(505, f => f.U32(7) == player.Handle && f.I32(13) == state && f.U32(19) == 0, what: "the end of the meal");
    }

    [Test]
    public async Task A_trap_springs_under_the_enemy_that_walks_on_it()
    {
        var player = await CasterAsync();
        await LearnAsync(player, 2662);
        await LearnAsync(player, 3014);
        // Laid first, then a monster is drawn onto it: waiting for one that strolls there would be up to chance.
        for (var attempt = 1; ; attempt++)
        {
            var prey = await PreyAsync(player);
            await player.CommandAsync("/resetcd");
            player.Mark();
            player.Cast(2662, player.Handle);
            await player.ExpectAsync(401, f => f.U16(7) == 2662 && f.U32(10) == player.Handle && f.U8(31) == 5, what: "the trap laid");
            if (!Types(Fires(player, 2662)).Any(t => t is Damage or Magic)) player.Cast(3014, prey.Handle);
            try
            {
                await player.UntilAsync(() => Types(Fires(player, 2662)).Any(t => t is Damage or Magic), "the trap", TimeSpan.FromSeconds(10));
                break;
            }
            catch (AssertionException) when (attempt < 4)
            {
                // Out of reach of the spell, or behind a wall: another one.
                await player.WalkToAsync(await PreyAsync(player));
            }
        }

        // Set where no one stands, it waits; the walls of a town are no place for a monster.
        await player.CommandAsync("/resetcd");
        await player.WarpAsync(Places.DevaTown.X, Places.DevaTown.Y);
        await player.CommandAsync("/heal");
        player.Mark();
        player.Cast(2662, player.Handle);
        await player.ExpectAsync(401, f => f.U16(7) == 2662 && f.U32(10) == player.Handle && f.U8(31) == 5, what: "the trap laid");
        await Task.Delay(1_500);
        Types(Fires(player, 2662)).Should().NotContain(new[] { Damage, Magic });
    }

    [Test]
    public async Task The_dead_feed_the_living_and_are_burnt_only_once()
    {
        var player = await CasterAsync();
        foreach (var skill in new[] { 3212, 3803, 3035 }) await LearnAsync(player, skill);

        var prey = await PreyAsync(player);
        await player.WalkToAsync(prey);
        player.Cast(3212, prey.Handle);
        (await player.CastErrorAsync(3212)).Should().Be(ResultCode.NotActable, "it is alive");

        await player.SlayAsync(prey);
        player.Mark();
        player.Cast(3212, prey.Handle);
        await player.UntilAsync(() => Fires(player, 3212).Any(f => f.U16(55) > 0), "the meal", TimeSpan.FromSeconds(6));
        Fires(player, 3212).Single(f => f.U16(55) > 0).U32(58).Should().Be(player.Handle);
        await player.UntilAsync(() => player.Received(9).Any(f => f.U32(7) == prey.Handle), "nothing left of the body");

        foreach (var blast in new[] { 3803, 3035 })
        {
            await Task.Delay(TimeSpan.FromSeconds(3)); // the common delay of the last spell
            var body = await PreyAsync(player);
            await player.WalkToAsync(body);
            await player.SlayAsync(body); // and everything in view with it: the blast finds no one, but it burns the body
            player.Mark();
            player.Cast(blast, body.Handle);
            await player.ExpectAsync(401, f => f.U16(7) == blast && f.U32(10) == player.Handle && f.U8(31) is 0 or 4,
                TimeSpan.FromSeconds(6), $"the blast {blast}");
            await player.UntilAsync(() => player.Received(9).Any(f => f.U32(7) == body.Handle), "nothing left of the body");
        }

        // The body is gone: the same spell on it finds nothing.
        await player.CommandAsync("/resetcd");
        player.Mark();
        player.Cast(3035, prey.Handle);
        (await player.CastErrorAsync(3035)).Should().NotBe(ResultCode.Success);
    }

    [TestCase(64001, 164001, true)]
    [TestCase(41502, 164003, false)]
    public async Task A_creature_lends_its_strength_to_its_master(int skill, int state, bool givenUp)
    {
        var player = await EnterAsync(new Setup { Admin = true, At = Places.Quiet(), Creatures = new[] { new Creature(2101, 540014, Level: 10) } });
        await player.CommandAsync("/level 60");
        await LearnAsync(player, skill);
        await player.CommandAsync("/heal");
        player.Mark();
        player.Cast(skill, player.Handle);
        (await player.CastErrorAsync(skill)).Should().NotBe(ResultCode.Success, "no creature is out");

        var card = player.ItemsOf(540014).Single();
        var creature = await CreatureTests.SummonAsync(player, card);
        await player.CommandAsync("/heal");
        await player.CommandAsync("/resetcd");
        await Task.Delay(TimeSpan.FromSeconds(2)); // the end of the summoning
        player.Mark();
        player.Cast(skill, player.Handle);
        await player.ExpectAsync(505, f => f.U32(7) == player.Handle && f.I32(13) == state && f.U16(17) > 0, what: $"the strength of {skill}");
        await player.ExpectAsync(401, f => f.U16(7) == skill && f.U8(31) == 5, what: "the end of the spell");
        player.World.ContainsKey(creature.Handle).Should().Be(!givenUp);
        if (!givenUp) return;

        // Its strength is in its master: it cannot be called back before it leaves them.
        await player.CommandAsync("/resetcd");
        player.Mark();
        player.Cast(4001, card.Handle);
        (await player.CastErrorAsync(4001)).Should().Be(ResultCode.NotActable);
    }

    private async Task<Player> CasterAsync()
    {
        // Armed in town: the neighbours of these monsters bite at once.
        var player = await EnterAsync(new Setup { Admin = true });
        await player.CommandAsync("/level 60");
        await player.CommandAsync("/immortal");
        var (x, y) = Places.ToughGround();
        await player.WarpAsync(x, y);
        return player;
    }

    private static async Task LearnAsync(Player player, int skill)
    {
        await player.CommandAsync($"/learn {skill} 1");
        await player.UntilAsync(() => SkillTests.LevelOf(player, skill) == 1, $"the skill {skill}");
    }

    private static async Task<Seen> PreyAsync(Player player)
    {
        await player.UntilAsync(() => player.Monsters.Any(m => !player.IsDead(m.Handle)), "a living monster", TimeSpan.FromSeconds(30));
        return player.NearestMonster();
    }

    private static IEnumerable<byte[]> Fires(Player player, int skill) => player.Received(401)
        .Where(f => f.U16(7) == skill && f.U32(10) == player.Handle && f.U8(31) is 0 or 4);

    private static byte[] Types(IEnumerable<byte[]> fires) =>
        fires.SelectMany(f => Enumerable.Range(0, f.U16(55)).Select(i => f.U8(57 + 45 * i))).ToArray();

    /// <summary>Learns the skill, casts it at a monster and waits for its hits.</summary>
    private static Task ExpectHitsAsync(Player player, int skill, int count, params byte[] types) =>
        ExpectHitsAsync(player, skill, count, 10f, types);

    /// <summary>A rush needs room before it, and a clear way: the server refuses it through a wall.</summary>
    private static async Task RushAsync(Player player, int skill, float within)
    {
        var tried = new HashSet<uint>();
        while (true)
        {
            var prey = player.Monsters.Where(m => !player.IsDead(m.Handle) && !tried.Contains(m.Handle) && player.DistanceTo(m) > within * 0.75)
                .MinBy(player.DistanceTo);
            prey.Should().NotBeNull("a monster away from the player");
            tried.Add(prey!.Handle);
            try
            {
                await player.CastOnAsync(skill, prey, within: within);
                return;
            }
            catch (AssertionException refused) when (tried.Count < 5 && refused.Message.Contains(nameof(ResultCode.NotActable)))
            {
            }
        }
    }

    private static async Task ExpectHitsAsync(Player player, int skill, int count, float within, params byte[] types)
    {
        await LearnAsync(player, skill);
        await player.CommandAsync("/heal");
        await PreyAsync(player);
        if (within <= 10)
        {
            await player.CastOnAsync(skill, player.NearestMonster(), within: within);
        }
        else
        {
            await RushAsync(player, skill, within);
        }

        var seen = Array.Empty<byte>();
        try
        {
            await player.UntilAsync(() => (seen = Types(Fires(player, skill))).Length >= count && types.All(seen.Contains),
                $"{count} hits of the types {string.Join(",", types)} from {skill}", TimeSpan.FromSeconds(9));
        }
        catch (AssertionException missing)
        {
            throw new AssertionException($"{skill} hit {seen.Length} times ({string.Join(",", seen)}): {missing.Message}");
        }

        // Nothing else starts before the end of the gesture.
        await player.ExpectAsync(401, f => f.U16(7) == skill && f.U32(10) == player.Handle && f.U8(31) == 5, what: "the end of the spell");
        await player.CommandAsync("/resetcd");
    }
}
