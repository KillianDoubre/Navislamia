using Microsoft.EntityFrameworkCore;
using Navislamia.Game.DataAccess.Entities.Telecaster;

namespace Navislamia.E2ETests.Scenarios;

/// <summary>What a creature becomes once tamed: its skills, equipment, forms, mount, wounds and name.</summary>
public sealed class CreatureProgressTests : Scenario
{
    /// <summary>A first form with a tree, its card and its evolution.</summary>
    private const int Form = 2101, Card = 540014, NextForm = 2102;

    /// <summary>A third form that may be ridden.</summary>
    private const int Mount = 2703, MountCard = 540037, Riding = 11001;
    private const int Passive = 40041, Combo = 45102, Sword = 103101, OtherSword = 112101, Keeper = 1001;
    private static readonly (int X, int Y) AtTheKeeper = (8330, 7167);

    [Test]
    public async Task A_creature_learns_its_skills_with_its_own_points()
    {
        var (player, creature) = await CalledAsync(new Creature(Form, Card, Level: 20, Jp: 3));

        (await LearnAsync(player, creature.Handle, Combo, 2)).Should().NotBe(ResultCode.Success, "the first level comes first");
        (await LearnAsync(player, creature.Handle, Riding, 1)).Should().NotBe(ResultCode.Success, "not a skill of its tree");
        (await LearnAsync(player, creature.Handle, Combo, 1)).Should().Be(ResultCode.Success);
        (await LearnAsync(player, creature.Handle, Passive, 1)).Should().Be(ResultCode.Success);
        (await LearnAsync(player, creature.Handle, Passive, 2)).Should().Be(ResultCode.Success);
        (await LearnAsync(player, creature.Handle, Passive, 3)).Should().Be(ResultCode.NotEnoughJP);
        SkillTests.LevelOf(player, Passive, creature.Handle).Should().Be(2);
        SkillTests.LevelOf(player, Passive).Should().Be(0, "they are the creature's");

        // The card shows them, whoever holds the window.
        player.Mark();
        player.Send(452, player.Item(Card).Handle);
        var list = await player.ExpectAsync(451, what: "the skills of the card");
        list.U16(7).Should().Be(2);
        list.Length.Should().Be(9 + 5 * 2);

        await player.ReconnectAsync();
        var handle = player.Everything(301).Last().U32(11);
        SkillTests.LevelOf(player, Passive, handle).Should().Be(2, "kept with the creature");
    }

    [Test]
    public async Task A_lucky_creature_plays_its_master_s_gold()
    {
        const int koala = 3202, card = 540049, dice = 47025, stake = 50_000;
        var player = await EnterAsync(new Setup
        {
            Admin = true, At = Places.Quiet(), Gold = stake - 1,
            Creatures = new[] { new Creature(koala, card, Level: 100, Skills: (dice, 1)) }
        });
        var creature = await CreatureTests.SummonAsync(player, player.Item(card));

        player.CastBy(creature.Handle, dice, creature.Handle);
        (await player.CastErrorAsync(dice)).Should().Be(ResultCode.NotEnoughMoney);

        await player.CommandAsync("/gold 100000");
        var gold = player.Gold;
        player.Mark();
        player.CastBy(creature.Handle, dice, creature.Handle);
        await player.ExpectAsync(1001, what: "the dice", timeout: TimeSpan.FromSeconds(15));
        new long[] { 0, 5_000, 150_000, 750_000, 25_000_000 }.Should().Contain(player.Gold - gold + stake);

        gold = player.Gold;
        await player.ReconnectAsync();
        player.Gold.Should().Be(gold);
    }

    [Test]
    public async Task A_creature_fights_with_the_skills_it_learned()
    {
        var (player, creature) = await CalledAsync(new Creature(Form, Card, Level: 20, Skills: (Combo, 1)), Places.Ground());
        await player.CommandAsync("/level 20");
        var monster = player.NearestMonster();
        for (var attempt = 0; ; attempt++)
        {
            // The monster wanders: called back beside it until the order is within reach.
            await player.WarpAsync(monster.X, monster.Y);
            creature = CreatureOf(player);
            monster = player.NearestMonster();
            if (attempt == 0) await player.CommandAsync($"/hold {creature.Handle} on");
            player.Mark();
            player.CastBy(creature.Handle, Combo, monster.Handle);
            if (await player.CastErrorAsync(Combo) != ResultCode.TooFar || attempt == 5) break;
        }

        await player.ExpectAsync(401, f => f.U16(7) == Combo && f.U32(10) == creature.Handle && f.Length > 57, TimeSpan.FromSeconds(6),
            "a held creature still obeys an order");
        await Task.Delay(1500);

        await player.CommandAsync($"/hold {creature.Handle} off");
        player.Mark();
        player.CastBy(creature.Handle, Combo, monster.Handle);
        (await player.CastErrorAsync(Combo)).Should().NotBe(ResultCode.Success, "its cooldown runs");
        player.Mark();
        player.CastBy(creature.Handle, 45302, monster.Handle);
        (await player.CastErrorAsync(45302)).Should().NotBe(ResultCode.Success, "never learned");
    }

    [Test]
    public async Task A_creature_wears_one_card_weapon_and_gives_it_back()
    {
        var player = await EnterAsync(new Setup
        {
            At = AtTheKeeper, Creatures = new[] { new Creature(Form, Card, Level: 20) },
            Character = c =>
            {
                foreach (var (code, flag) in new[] { (Sword, 1), (OtherSword, 1), (Sword, 0) })
                {
                    var item = Player.NewItem(c, code);
                    item.Flag = (ItemFlag)flag;
                    c.Items.Add(item);
                }
            },
        });
        var creature = player.Everything(301).Last().U32(11);
        var card = player.ItemsOf(Sword).Single(i => i.Flag == 1);
        var plain = player.ItemsOf(Sword).Single(i => i.Flag == 0);
        var other = player.Item(OtherSword);

        (await player.AskAsync(200, (sbyte)0, plain.Handle, creature)).Should().Be(ResultCode.NotActable, "only an item in card form");
        (await player.AskAsync(200, (sbyte)2, card.Handle, creature)).Should().NotBe(ResultCode.Success, "a weapon in the slot of a jewel");
        player.Mark();
        (await player.AskAsync(200, (sbyte)0, card.Handle, creature)).Should().Be(ResultCode.Success);
        await player.ExpectAsync(287, f => f.U32(7) == card.Handle && f.U16(11) == 0 && f.U32(13) == creature, what: "the weapon in its paws");
        (await player.AskAsync(200, (sbyte)1, other.Handle, creature)).Should().NotBe(ResultCode.Success, "a second weapon");
        (await player.AskAsync(200, (sbyte)0, card.Handle, 0u)).Should().NotBe(ResultCode.Success, "the creature holds it");

        // What a creature holds never leaves the bag.
        player.Mark();
        player.Send(203, card.Handle, 1);
        (await player.ExpectAsync(205)).U8(11).Should().Be(0);

        await player.ReconnectAsync();
        creature = player.Everything(301).Last().U32(11);
        (await player.AskAsync(201, (sbyte)0, creature)).Should().Be(ResultCode.Success, "still worn after a reconnection");
        (await player.AskAsync(201, (sbyte)0, creature)).Should().Be(ResultCode.NotExist);
        player.Mark();
        player.Send(203, card.Handle, 1);
        (await player.ExpectAsync(205)).U8(11).Should().Be(1, "free again");
    }

    [Test]
    public async Task A_creature_evolves_at_its_keeper_from_its_card()
    {
        var (player, creature) = await CalledAsync(new Creature(Form, Card, Level: 50, Jp: 40, Skills: (Passive, 3)), AtTheKeeper);
        var card = player.Item(Card).Handle;

        await player.TalkAsync(Keeper);
        (await player.ChooseForPageAsync("NPC_Creature_Evolution_Menu()")).Offers($"Creature_Evolution_sub( {card} )").Should().BeTrue();
        (await player.ChooseForPageAsync($"Creature_Evolution_sub( {card} )")).Offers($"Creature_Evolution_exe( {card} )")
            .Should().BeFalse("it is still out");

        player.Mark();
        player.Cast(4002, card);
        await player.ExpectAsync(305, f => f.U32(7) == creature.Handle, TimeSpan.FromSeconds(15), "the creature sent back");
        await player.TalkAsync(Keeper);
        await player.ChooseForPageAsync("NPC_Creature_Evolution_Menu()");
        await player.ChooseForPageAsync($"Creature_Evolution_sub( {card} )");
        player.Mark();
        player.Choose($"Creature_Evolution_exe( {card} )");
        (await player.ExpectAsync(307, what: "the evolution")).I32(34).Should().Be(NextForm);

        await player.ReconnectAsync();
        var info = player.Everything(301).Last();
        info.I32(34).Should().Be(NextForm, "the new form is kept");
        SkillTests.LevelOf(player, Passive, info.U32(11)).Should().Be(3, "and what it had learned");
    }

    [Test]
    public async Task A_player_rides_its_creature_and_gets_off_it()
    {
        var (player, creature) = await CalledAsync(new Creature(Mount, MountCard, Level: 120, Skills: (Riding, 1)), Places.Ground());
        var other = await EnterAsync(new Setup { At = ((int)player.X + 20, (int)player.Y) });
        await other.UntilAsync(() => other.Sees(player) && other.World.ContainsKey(creature.Handle), "the rider and its mount");

        Player.MarkAll(player, other);
        player.Say($"/ride {creature.Handle}");
        (await player.ExpectAsync(320, what: "the mount")).U8(23).Should().Be(1);
        (await other.ExpectAsync(320, what: "the mount seen by the other")).U32(7).Should().Be(player.Handle);

        // The rider walks as fast as on foot at least, whatever the mount.
        player.Mark();
        await player.WalkAsync(player.X + 60, player.Y);
        player.Received(8).Last(f => f.U32(11) == player.Handle).U8(16).Should().BeGreaterThanOrEqualTo(17, "120 / 7 on foot");

        Player.MarkAll(player, other);
        player.Say($"/ride {creature.Handle}");
        await player.ExpectAsync(321, what: "on foot again");
        await other.ExpectAsync(321, f => f.U32(7) == player.Handle, what: "on foot again for the other");

        // Another's mount, or a creature that never learned to carry anybody.
        other.Mark();
        other.Say($"/ride {creature.Handle}");
        (await other.ExpectAsync(320)).U8(23).Should().Be(0);
    }

    [Test]
    public async Task Riding_a_nightmare_makes_a_rider_of_nightmares()
    {
        const int nightmare = 4003;
        int card;
        await using (var arcadia = GameWorld.Arcadia())
            card = (int)await arcadia.SummonResources.Where(s => s.Id == nightmare).Select(s => s.CardId ?? 0).SingleAsync();
        var (player, creature) = await CalledAsync(new Creature(nightmare, card, Level: 120, Skills: (Riding, 1)));

        player.Mark();
        player.Say($"/ride {creature.Handle}");
        (await player.ExpectAsync(320, what: "the mount")).U8(23).Should().Be(1);

        await player.UntilAsync(() => player.EverythingLines("@SYSTEM").Any(l => l.Contains("Nightmare Rider")), "the title of the rider");
    }

    [Test]
    public async Task A_creature_left_in_its_card_learns_with_its_master()
    {
        const int training = 1821;
        // Born at 60: some monsters of these grounds strike on sight, and a beginner dies before its first command.
        // The creature is called elsewhere: these monsters also stun, which ends the spell.
        var player = await EnterAsync(new Setup { Admin = true, Character = c => c.Lv = 60,
            Creatures = new[] { new Creature(Form, Card), new Creature(Mount, MountCard) } });
        await CreatureTests.SummonAsync(player, player.Item(Card));
        var first = Places.ToughGround();
        await player.WarpAsync(first.Item1, first.Item2);
        await player.UntilAsync(() => player.World.Values.Any(o => o.Kind == Seen.SummonKind), "the creature following");
        await SlayAsync(player);
        (await ExpAsync(player, Form)).Should().BeGreaterThan(0, "it stands by its master");
        (await ExpAsync(player, Mount)).Should().Be(0, "it sleeps in its card");

        await player.CommandAsync($"/learn {training} 5");
        await player.UntilAsync(() => SkillTests.LevelOf(player, training) == 5, "the training");
        var (x, y) = Places.ToughGround();
        await player.WarpAsync(x, y);
        await player.UntilAsync(() => player.World.Values.Any(o => o.Kind == Seen.SummonKind), "the creature following");
        await SlayAsync(player);
        (await ExpAsync(player, Mount)).Should().BeGreaterThan(0, "one hundredth a level");
    }

    private static async Task SlayAsync(Player player)
    {
        await player.SlayAsync(player.NearestMonster());
        await player.SettleAsync();
        await player.CommandAsync("/save");
    }

    private static async Task<long> ExpAsync(Player player, int form)
    {
        await using var db = GameWorld.Telecaster();
        return await db.Summons.Where(s => s.CharacterId == player.Id && s.SummonResourceId == form).Select(s => s.Exp).SingleAsync();
    }

    [Test]
    public async Task A_creature_that_cannot_be_ridden_carries_nobody()
    {
        var (player, creature) = await CalledAsync(new Creature(Form, Card));
        player.Mark();
        player.Say($"/ride {creature.Handle}");
        (await player.ExpectAsync(320)).U8(23).Should().Be(0);
    }

    [Test]
    public async Task The_keeper_heals_at_todays_price()
    {
        var player = await EnterAsync(new Setup { At = AtTheKeeper, Gold = 5_000, Creatures = new[] { new Creature(Form, Card, Level: 20, Hp: 0) } });
        var card = player.Item(Card).Handle;

        await player.TalkAsync(Keeper);
        await player.ChooseForPageAsync("Creature_Management_Deva()");
        var care = await player.ChooseForPageAsync($"Creature_Care_Deva( {card} )");
        var trigger = care.Menu.Single(m => m.Trigger.StartsWith("Creature_Care_RecoverEx_HP_Deva")).Trigger;
        var price = long.Parse(trigger.Split(',')[1]);
        await player.ChooseForPageAsync(trigger);
        await player.UntilAsync(() => player.Gold == 5_000 - price, "the price of the revival");

        // The page of the dead creature is closed: its triggers are no longer worth anything.
        player.Mark();
        player.Choose(trigger);
        await player.ExpectNothingAsync(1001, what: "a second payment");

        await CreatureTests.SummonAsync(player, player.Item(Card));
    }

    [Test]
    public async Task An_enhanced_card_wears_out_with_the_deaths_of_its_creature()
    {
        const int revival = 920001;
        var player = await EnterAsync(new Setup
        {
            Admin = true, At = Places.Quiet(), Items = new[] { (revival, 1L) },
            Creatures = new[] { new Creature(Form, Card, Level: 5, Hp: 1, Enhance: 5) },
        });
        var creature = await CreatureTests.SummonAsync(player, player.Item(Card));
        player.Item(Card).Durability.Should().Be(3);
        await player.CommandAsync("/immortal");
        var ground = Places.DangerousGround();
        await player.WarpAsync(ground.X, ground.Y);
        var monster = player.NearestMonster();
        await player.WarpAsync(monster.X, monster.Y);
        creature = CreatureOf(player);
        await SendToFightAsync(player, creature, player.NearestMonster(), () => player.Item(Card).Durability == 2);

        (await player.UseAsync(player.Item(revival), creature.Handle)).Should().Be(ResultCode.Success);
        await player.UntilAsync(() => player.Item(Card).Durability == 3, "the point given back", TimeSpan.FromSeconds(12));
        await player.ReconnectAsync();
        player.Item(Card).Durability.Should().Be(3);
    }

    [Test]
    [Tests.NeedsOfficialScripts]
    public async Task A_creature_is_renamed_once_for_its_price()
    {
        var player = await EnterAsync(new Setup { At = AtTheKeeper, Gold = 25_000, Creatures = new[] { new Creature(Form, Card, Level: 20) } });
        var creature = player.Everything(301).Last().U32(11);

        // Without the window, a name is not asked for.
        player.Mark();
        player.Send(323, new Text("Felix", 19));
        await player.ExpectNothingAsync(507, f => f.U32(7) == creature, what: "a name nobody asked for");
        player.Gold.Should().Be(25_000);

        await player.TalkAsync(Keeper);
        var menu = await player.ChooseForPageAsync("Creature_name_change_Menu()");
        player.Mark();
        player.Choose(menu.Menu.Single(m => m.Trigger.StartsWith("Creature_name_change_gold")).Trigger);
        (await player.ExpectAsync(322, what: "the name window")).U32(7).Should().Be(creature);

        player.Mark();
        for (var i = 0; i < 4; i++) player.Send(323, new Text("Felix" + (char)('a' + i), 19));
        await player.ExpectAsync(507, f => f.U32(7) == creature, what: "the new name");
        await player.UntilAsync(() => player.Gold == 5_000, "the price");
        await player.SettleAsync();
        player.Gold.Should().Be(5_000, "one window, one name");
        (await Saved.OfAsync(player)).Gold.Should().Be(5_000);
        using var db = GameWorld.Telecaster();
        db.Set<SummonEntity>().Single(s => s.CharacterId == player.Handle).Name.Should().Be("Felixa");
    }

    [Test]
    public async Task The_formation_window_asks_for_what_the_server_holds()
    {
        var player = await EnterAsync(new Setup { Creatures = new[] { new Creature(Form, Card), new Creature(1801, 540011) } });
        player.Mark();
        player.Send(324, (byte)1);
        var formation = await player.ExpectAsync(303, what: "the formation");
        formation.Length.Should().Be(32);
        formation.U8(7).Should().Be(1, "it opens the window");
        formation.U32(8).Should().Be(player.Item(Card).Handle);
        formation.U32(12).Should().Be(player.Item(540011).Handle);
    }

    [Test]
    public async Task A_creature_fights_in_its_masters_name()
    {
        var (player, creature) = await CalledAsync(new Creature(Form, Card, Level: 40), Places.Ground());
        await player.CommandAsync("/level 40");
        var monster = player.NearestMonster();
        await player.WarpAsync(monster.X, monster.Y);
        creature = CreatureOf(player);
        monster = player.NearestMonster();
        var exp = player.Exp;

        await SendToFightAsync(player, creature, monster, () => player.IsDead(monster.Handle));

        player.Received(101).Should().Contain(f => f.U32(7) == creature.Handle && f.U32(11) == monster.Handle);
        await player.UntilAsync(() => player.Exp > exp, "the experience of its kill");

        // Another player's creature obeys nobody else.
        var other = await EnterAsync(new Setup { At = ((int)player.X, (int)player.Y) });
        await other.UntilAsync(() => other.World.ContainsKey(creature.Handle), "the creature of the other");
        Player.MarkAll(player, other);
        other.CastBy(creature.Handle, Passive, player.Handle);
        other.Send(LoadTest.Frames.MoveRequestFrame(creature.Handle, creature.X, creature.Y, Player.Tick(), creature.X + 60, creature.Y));
        await player.ExpectNothingAsync(8, f => f.U32(11) == creature.Handle, what: "a walk ordered by another");
        (await other.AskAsync(402, creature.Handle, Combo, (byte)1, (byte)0)).Should().NotBe(ResultCode.Success);
    }

    [Test]
    public async Task A_creature_makes_an_item_out_of_another()
    {
        const int making = 45901, reagent = 800102, made = 691101;
        // 2 000 MP a cast: a creature fights at its master's level.
        var player = await EnterAsync(new Setup
        {
            Admin = true, At = Places.Quiet(), Character = c => c.Lv = 170,
            Creatures = new[] { new Creature(2103, Card, Level: 170, Enhance: 5, Skills: (making, 1)) },
        });
        var creature = await CreatureTests.SummonAsync(player, player.Item(Card));

        player.Mark();
        player.CastBy(creature.Handle, making, creature.Handle);
        (await player.CastErrorAsync(making)).Should().NotBe(ResultCode.Success, "without its reagent");
        player.CountOf(made).Should().Be(0);

        await player.CommandAsync($"/item {reagent} 2");
        player.Mark();
        for (var i = 0; i < 3; i++) player.CastBy(creature.Handle, making, creature.Handle);
        await player.UntilAsync(() => Announced(player, making).Count() == 3, "the three answers");
        Announced(player, making).Count(code => code == ResultCode.Success).Should().Be(1);
        await player.UntilAsync(() => player.CountOf(made) == 1, "the item made", TimeSpan.FromSeconds(16));
        player.CountOf(reagent).Should().Be(1, "one reagent, one item");

        await player.ReconnectAsync();
        await player.UntilAsync(() => player.World.Values.Any(o => o.Kind == Seen.SummonKind), "the creature back");
        creature = CreatureOf(player);
        player.Mark();
        player.CastBy(creature.Handle, making, creature.Handle);
        (await player.CastErrorAsync(making)).Should().Be(ResultCode.CoolTime, "an hour, whatever the reconnections");
    }

    private static IEnumerable<ResultCode> Announced(Player player, int skill) =>
        player.Received(401).Where(f => f.U16(7) == skill && f.U8(31) == 1).Select(f => (ResultCode)f.U16(52));

    [Test]
    public async Task A_second_creature_stays_a_few_seconds()
    {
        const int other = 540011;
        var player = await EnterAsync(new Setup
        {
            Admin = true, At = Places.Quiet(), Creatures = new[] { new Creature(Form, Card), new Creature(1801, other) },
        });
        var first = await CreatureTests.SummonAsync(player, player.Item(Card));
        await player.CommandAsync("/resetcd");
        player.Mark();
        player.Cast(4001, player.Item(other).Handle);
        var notice = await player.ExpectAsync(306, timeout: TimeSpan.FromSeconds(12), what: "the time of the second creature");
        notice.U32(7).Should().NotBe(first.Handle);
        notice.U32(11).Should().Be(1000, "ten seconds without Technical Creature Control");

        var gone = await player.ExpectAsync(305, timeout: TimeSpan.FromSeconds(15), what: "the second creature sent back");
        gone.U32(7).Should().Be(notice.U32(7));
        player.World.Should().ContainKey(first.Handle, "the main one stays");
    }

    /// <summary>
    /// The creature on a monster, as the client drives it: out of reach the server says so (102) and the client walks it there.
    /// </summary>
    private static async Task SendToFightAsync(Player player, Seen creature, Seen monster, Func<bool> done)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (!done())
        {
            if (watch.Elapsed > TimeSpan.FromSeconds(40)) throw new AssertionException($"the creature fought in vain. {player.Describe()}");
            var target = player.World.GetValueOrDefault(monster.Handle, monster);
            var paws = player.World.GetValueOrDefault(creature.Handle, creature);
            player.Send(LoadTest.Frames.MoveRequestFrame(creature.Handle, paws.X, paws.Y, Player.Tick(), target.X, target.Y));
            await Task.Delay(500);
            player.Send(100, creature.Handle, monster.Handle);
            for (var i = 0; i < 25 && !done(); i++) await Task.Delay(100);
        }
    }

    private async Task<(Player Player, Seen Creature)> CalledAsync(Creature creature, (int X, int Y)? at = null)
    {
        var player = await EnterAsync(new Setup { Admin = true, At = at ?? Places.Quiet(), Creatures = new[] { creature } });
        return (player, await CreatureTests.SummonAsync(player, player.Item(creature.Card)));
    }

    private static Seen CreatureOf(Player player) =>
        player.World.Values.Single(o => o.Kind == Seen.SummonKind && o.Enter.U32(64) == player.Handle);

    private static Task<ResultCode> LearnAsync(Player player, uint creature, int skill, byte level) =>
        player.AskAsync(402, creature, skill, level, (byte)0);
}
