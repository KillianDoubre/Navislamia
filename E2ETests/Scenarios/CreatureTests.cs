namespace Navislamia.E2ETests.Scenarios;

/// <summary>Taming, formation, summoning and the pet.</summary>
public sealed class CreatureTests : Scenario
{
    private const int Control = 1801, Summon = 4001, Unsummon = 4002, Tame = 4003;

    [Test]
    public async Task A_creature_is_tamed_formed_summoned_fights_and_comes_back()
    {
        var player = await EnterAsync(new Setup { Admin = true, At = Places.TameableGround() });
        var card = await TameAsync(player);
        await FormAsync(player, card);

        var creature = await SummonAsync(player, card);
        ((byte)creature.Enter.U8(25)).Should().Be(Seen.SummonKind);
        creature.Enter.U32(64).Should().Be(player.Handle, "its master");

        // Its attack request: the hits are its own.
        // The taming emptied this ground.
        var (x, y) = Places.Ground();
        await player.WarpAsync(x, y);
        var monster = player.NearestMonster();
        await player.WarpAsync(monster.X, monster.Y);
        monster = player.NearestMonster();
        creature = player.World.Values.Single(o => o.Kind == Seen.SummonKind && o.Enter.U32(64) == player.Handle);
        player.Mark();
        player.Send(LoadTest.Frames.AttackFrame(creature.Handle, monster.Handle));
        await player.ExpectAsync(101, f => f.U32(7) == creature.Handle && f.U8(21) > 0, TimeSpan.FromSeconds(10), "the blow of the creature");

        await player.CommandAsync("/resetcd");
        player.Cast(Unsummon, card.Handle);
        await player.ExpectAsync(305, f => f.U32(7) == creature.Handle, TimeSpan.FromSeconds(15), "the creature sent back");
    }

    [Test]
    public async Task An_administrator_tames_the_card_in_the_first_slot()
    {
        const int card = 540015;
        const string refusal = "The first slot of the bag holds no empty creature card.";
        var player = await EnterAsync(new Setup { Admin = true, Items = new[] { (card, 2L) } });
        (await player.CommandAsync("/tame")).Should().Be(refusal, "the card is not in the first slot");

        var first = player.Bag.Values.Where(i => !i.InStorage).MinBy(i => i.Index)!;
        (await player.AskAsync(218, false, first.Handle, player.Item(card).Handle)).Should().Be(ResultCode.Success);
        (await player.CommandAsync("/tame")).Should().StartWith("Tamed: ");
        await player.UntilAsync(() => player.ItemsOf(card).Any(i => i.Flag >= 0x8000_0000), "the tamed card");
        player.CountOf(card).Should().Be(2, "one card of the pile is the tamed one");
        await player.CommandAsync("/tame");
        await player.UntilAsync(() => player.ItemsOf(card).Count(i => i.Flag >= 0x8000_0000) == 2, "the second card");
        (await player.CommandAsync("/tame")).Should().Be(refusal, "none is left");

        // The creature is a real one: formed and called, it comes back after a reconnection.
        await player.CommandAsync("/level 20");
        foreach (var skill in new[] { Control, Summon }) await player.CommandAsync($"/learn {skill} 1");
        await player.UntilAsync(() => SkillTests.LevelOf(player, Summon) == 1, "the creature skills");
        var tamed = player.ItemsOf(card).First(i => i.Flag >= 0x8000_0000);
        await FormAsync(player, tamed);
        await SummonAsync(player, tamed);
        await player.ReconnectAsync();
        player.ItemsOf(card).Count(i => i.Flag >= 0x8000_0000).Should().Be(2);
    }

    [Test]
    public async Task A_formation_survives_a_reconnection_and_a_held_card_never_leaves()
    {
        var player = await EnterAsync(new Setup { Admin = true, At = Places.TameableGround() });
        var card = await TameAsync(player);
        await FormAsync(player, card);

        player.Send(203, card.Handle, 1);
        (await player.ExpectAsync(205)).U8(11).Should().Be(0, "a formed card is not dropped");

        await player.ReconnectAsync();
        var formation = player.Everything(303).Last();
        formation.U32(8).Should().Be(player.Item(card.Code).Handle);
        player.Everything(301).Should().NotBeEmpty("the creature window");
    }

    [Test]
    public async Task A_monster_is_not_tamed_without_its_empty_card()
    {
        var player = await EnterAsync(new Setup { Admin = true, At = Places.TameableGround() });
        await player.CommandAsync($"/learn {Tame} 1");
        await player.UntilAsync(() => SkillTests.LevelOf(player, Tame) == 1, "the taming skill");
        var (monster, _) = await TameableAsync(player);
        await player.WalkToAsync(monster);

        player.Mark();
        player.Cast(Tame, monster.Handle);

        (await player.CastErrorAsync(Tame)).Should().NotBe(ResultCode.Success);
        await player.ExpectNothingAsync(310, what: "a taming");
    }

    [Test]
    public async Task A_pet_is_named_called_and_seen()
    {
        const int cage = 690401;
        var players = await EnterAsync(new Setup { At = (6900, 7600), Items = new[] { (cage, 1L) } }, new Setup { At = (6920, 7600) });
        var (owner, other) = (players[0], players[1]);
        await owner.UntilAsync(() => owner.Sees(other), "the other");
        Player.MarkAll(players);

        owner.Send(253, owner.Item(cage).Handle, owner.Handle, new Pad(32));
        var window = await owner.ExpectAsync(353, what: "the name window of a new pet");
        owner.Send(354, window.U32(7), new Text("Medor" + owner.Handle, 19));
        await owner.ExpectResultAsync(354);
        await Task.Delay(300);
        if (!owner.World.Values.Any(o => o.Kind == Seen.PetKind)) await owner.UseAsync(owner.Item(cage));

        await owner.UntilAsync(() => owner.World.Values.Any(o => o.Kind == Seen.PetKind), "the pet");
        await other.UntilAsync(() => other.World.Values.Any(o => o.Kind == Seen.PetKind && o.Enter.U32(64) == owner.Handle), "the pet of the other");

        // Nobody else names it nor tells it what to gather. Any card can be read, as in a trade or a booth: a cage has no skill.
        var pet = owner.World.Values.First(o => o.Kind == Seen.PetKind).Handle;
        other.Send(354, pet, new Text("Voleur", 19));
        other.Send(355, pet, 0u);
        other.Send(452, owner.Item(cage).Handle);
        (await other.ExpectAsync(451, what: "the skills of a cage")).U16(7).Should().Be(0);
        (await other.AskAsync(452, uint.MaxValue)).Should().Be(ResultCode.NotExist);
        await owner.ExpectNothingAsync(30, f => f.U32(7) == pet, what: "a name given by another");

        await owner.UseAsync(owner.Item(cage));
        await owner.ExpectAsync(350, what: "the pet put away");
        await other.UntilAsync(() => other.World.Values.All(o => o.Kind != Seen.PetKind), "the pet gone for the other");

        // A cage is not one of the items that lie on the ground. Destroyed, its pet leaves the owner's list.
        owner.Mark();
        owner.Send(203, owner.Item(cage).Handle, 1);
        (await owner.ExpectAsync(205, what: "the refusal of the drop")).U8(11).Should().Be(0);
        owner.Send(208, (byte)1, owner.Item(cage).Handle, 1L);
        (await owner.ExpectAsync(352, what: "the pet off the list")).U32(7).Should().Be(pet);
    }

    [Test]
    public async Task A_pet_gathers_what_its_filter_lets_through()
    {
        const int cage = 690401;
        var player = await EnterAsync(new Setup { Admin = true, At = Places.Ground(), Items = new[] { (cage, 1L) } });
        await player.CommandAsync("/immortal");
        player.Mark();
        player.Send(253, player.Item(cage).Handle, player.Handle, new Pad(32));
        var window = await player.ExpectAsync(353, what: "the name window of a new pet");
        player.Send(354, window.U32(7), new Text("Rex" + player.Handle, 19));
        await player.ExpectResultAsync(354);
        await Task.Delay(300);
        if (!player.World.Values.Any(o => o.Kind == Seen.PetKind)) await player.UseAsync(player.Item(cage));
        await player.UntilAsync(() => player.World.Values.Any(o => o.Kind == Seen.PetKind), "the pet");
        var pet = player.World.Values.Single(o => o.Kind == Seen.PetKind).Handle;

        // Nothing but gold and reusable items, then everything.
        player.Send(355, pet, 0u);
        await player.CommandAsync("/rate drop 20 1");
        var monster = player.NearestMonster();
        await player.WarpAsync(monster.X, monster.Y);
        pet = player.World.Values.Single(o => o.Kind == Seen.PetKind).Handle;
        player.Mark();
        await player.SlayAsync(player.NearestMonster());
        await player.UntilAsync(() => Loot(player).Any(), "something on the ground");
        await Task.Delay(2500);
        Loot(player).Should().NotBeEmpty("the filter leaves it there");
        player.Send(355, pet, 0x3fu);
        await player.ExpectAsync(210, f => f.U32(11) == pet, TimeSpan.FromSeconds(8), "the pet at work");
    }

    /// <summary>What lies near enough for a pet, gold aside.</summary>
    private static IEnumerable<Seen> Loot(Player player) =>
        player.World.Values.Where(o => o.Kind == Seen.ItemKind && player.DistanceTo(o) < 45 && Player.ResourceOf(o) != 0);

    /// <summary>The nearest tameable monster of the ground and the empty card it asks for.</summary>
    internal static async Task<(Seen Monster, int Card)> TameableAsync(Player player)
    {
        // They come back, or walk back into view.
        for (var i = 0; i < 60; i++)
        {
            if (Tameable(player) is { } found) return found;
            await Task.Delay(500);
        }

        var seen = string.Join(", ", player.Monsters.Select(m => $"{Player.ResourceOf(m)}{(player.IsDead(m.Handle) ? " dead" : "")}"));
        throw new AssertionException($"nothing to tame among [{seen}]. {player.Describe()}");
    }

    private static (Seen Monster, int Card)? Tameable(Player player)
    {
        using var arcadia = GameWorld.Arcadia();
        foreach (var monster in player.Monsters.Where(m => !player.IsDead(m.Handle)).OrderBy(player.DistanceTo))
        {
            var code = Player.ResourceOf(monster);
            var taming = arcadia.MonsterResources.Where(m => m.Id == code).Select(m => m.TamingId).FirstOrDefault();
            var card = arcadia.SummonResources.Where(s => s.Id == taming).Select(s => s.CardId).FirstOrDefault();
            if (card > 0 && Places.FightsBack(code)) return (monster, (int)card);
        }

        return null;
    }

    internal static async Task<BagItem> TameAsync(Player player)
    {
        await player.CommandAsync("/level 20");
        foreach (var skill in new[] { Control, Summon, Unsummon, Tame }) await player.CommandAsync($"/learn {skill} 1");
        await player.UntilAsync(() => SkillTests.LevelOf(player, Tame) == 1, "the creature skills");
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var (monster, code) = await TameableAsync(player);
            if (player.CountOf(code) == 0) await player.CommandAsync($"/item {code} 1");
            await player.CommandAsync("/heal");
            await player.CommandAsync("/resetcd");
            await player.WarpAsync(monster.X, monster.Y);
            (monster, var needed) = await TameableAsync(player);
            if (needed != code) continue;
            await player.CastOnAsync(Tame, monster);
            // 15 s of casting at the first level.
            await player.ExpectAsync(310, f => f.U8(7) == 0, TimeSpan.FromSeconds(20), "the start of the taming");
            player.Say("/doit");
            var end = await player.ExpectAsync(310, f => f.U8(7) is 2 or 3, what: "the end of the taming");
            if (end.U8(7) == 3)
            {
                // The kill emptied this ground.
                var (x, y) = Places.TameableGround();
                await player.WarpAsync(x, y);
                continue;
            }

            await player.UntilAsync(() => player.ItemsOf(code).Any(i => i.Flag >= 0x8000_0000), "the bound card");
            return player.ItemsOf(code).First(i => i.Flag >= 0x8000_0000);
        }

        throw new AssertionException("eight tamings failed in a row");
    }

    internal static async Task FormAsync(Player player, BagItem card)
    {
        player.Mark();
        player.Send(303, (byte)0, card.Handle, 0u, 0u, 0u, 0u, 0u);
        await player.ExpectAsync(303, f => f.U32(8) == card.Handle, what: "the formation");
    }

    internal static async Task<Seen> SummonAsync(Player player, BagItem card)
    {
        await player.CommandAsync("/heal");
        player.Mark();
        player.Cast(Summon, card.Handle);
        await player.UntilAsync(() => player.World.Values.Any(o => o.Kind == Seen.SummonKind && o.Enter.U32(64) == player.Handle),
            "the creature", TimeSpan.FromSeconds(12));
        return player.World.Values.First(o => o.Kind == Seen.SummonKind && o.Enter.U32(64) == player.Handle);
    }
}
