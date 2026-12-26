namespace Navislamia.E2ETests.Scenarios;

/// <summary>
/// The consumables that change a name, a look, a job, a purse or a place. The rule of all of them: one that cannot do its
/// work is refused and stays in the bag, and one unit never does its work twice.
/// </summary>
public sealed class ConsumableTests : Scenario
{
    private const int NameTicket = 930040, NameTicketKeepingFriends = 930042;
    private const int CompanionTicket = 910022, Coupon = 806809, Purse = 3620022, BigPurse = 3620030, Points = 3620020;
    private const int Dye = 960052, OtherDye = 960022, Hairstyle = 960056;
    private const int HealingScroll = 608001, Stamina = 2900500, StaminaSaver = 900000;
    private const int ResetSkills = 920000, ResetJob = 920007, ResetAll = 920008;
    private const int CreatureName = 920004, CreatureReset = 920006, TamingScroll = 491008;
    private const int StorageTicket = 608410, AuctionTicket = 608411, MarketTicket = 608412;
    private const int UnknownSpell = 3800203, NoEffect = 960061;

    [Test]
    public async Task A_name_ticket_renames_and_a_refused_name_keeps_it()
    {
        var players = await EnterAsync(new Setup { At = (6900, 7650), Items = new[] { (NameTicket, 1L), (NameTicketKeepingFriends, 1L) } },
            new Setup { At = (6920, 7650) });
        var (player, friend) = (players[0], players[1]);
        await friend.UntilAsync(() => friend.Sees(player), "the other");
        friend.Say($"/add_friend {player.Name}");
        await friend.UntilAsync(() => friend.EverythingLines("@FRIEND").Any(l => l.Contains(player.Name)), "a friend");

        foreach (var (name, line) in new[] { ("abc", "@128"), ("", "@128"), (player.Name, "@118"), (friend.Name, "@18") })
        {
            player.Mark();
            (await player.UseAsync(player.Item(NameTicketKeepingFriends), name: name)).Should().NotBe(ResultCode.Success);
            (await player.LineAsync("@NOTICE")).Should().Be(line);
        }

        player.CountOf(NameTicketKeepingFriends).Should().Be(1);
        friend.Mark();
        var second = Player.NewName();
        (await player.UseAsync(player.Item(NameTicketKeepingFriends), name: second)).Should().Be(ResultCode.Success);
        (await friend.ExpectAsync(30, f => f.U32(7) == player.Handle, what: "the new name above the head")).Ascii(11, 19).Should().Be(second);
        await friend.UntilAsync(() => friend.EverythingLines("@FRIEND").Any(l => l.StartsWith("FLIST|") && l.Contains(second)),
            "the friend list follows this ticket");
        player.CountOf(NameTicketKeepingFriends).Should().Be(0);

        // The other ticket leaves the lists. Two requests at once rename once and spend one.
        var third = Player.NewName();
        friend.Mark();
        var frame = Wire.Frame(253, player.Item(NameTicket).Handle, player.Handle, new Text(third, 32));
        await CheatEconomyTests.BurstAsync(player, Enumerable.Repeat(frame, 4));
        player.Received(0).Count(f => f.U16(7) == 253 && f.U16(9) == (ushort)ResultCode.Success).Should().Be(1);
        await friend.UntilAsync(() => friend.EverythingLines("@FRIEND").Last(l => l.StartsWith("FLIST|")) is var list
            && !list.Contains(second) && !list.Contains(third), "off the list");

        player.TakeName(third);
        await player.ReconnectAsync();
        player.CountOf(NameTicket).Should().Be(0);
    }

    [Test]
    public async Task A_companion_ticket_joins_a_companion_and_nobody_else()
    {
        var players = await EnterAsync(new Setup { At = (6900, 7700), Items = new[] { (CompanionTicket, 3L) } },
            new Setup { At = Places.Quiet() });
        var (player, other) = (players[0], players[1]);

        (await player.UseAsync(player.Item(CompanionTicket), name: other.Name)).Should().Be(ResultCode.AccessDenied, "a stranger");
        (await player.UseAsync(player.Item(CompanionTicket), name: "Nobodyhere")).Should().Be(ResultCode.AccessDenied);
        (await player.UseAsync(player.Item(CompanionTicket), name: player.Name)).Should().Be(ResultCode.AccessDenied);
        player.CountOf(CompanionTicket).Should().Be(3);

        await Player.FormPartyAsync(player, other);
        (await player.UseAsync(player.Item(CompanionTicket), name: other.Name)).Should().Be(ResultCode.Success);
        await player.UntilAsync(() => player.Sees(other), "the companion");
        player.CountOf(CompanionTicket).Should().Be(2);
    }

    [Test]
    public async Task A_companion_ticket_never_enters_a_private_room()
    {
        var players = await EnterAsync(new Setup { At = (6900, 7750), Items = new[] { (CompanionTicket, 1L) } },
            new Setup { Admin = true, At = (6920, 7750) });
        var (player, other) = (players[0], players[1]);
        await Player.FormPartyAsync(player, other);

        // A HuntaHolic lobby is closed to it.
        await other.WarpAsync(83719, 2544);
        (await player.UseAsync(player.Item(CompanionTicket), name: other.Name)).Should().Be(ResultCode.TargetInHuntaholic);
        player.CountOf(CompanionTicket).Should().Be(1);
    }

    [Test]
    public async Task A_hair_item_is_worn_seen_and_kept()
    {
        var players = await EnterAsync(new Setup { At = (6900, 7800), Items = new[] { (Dye, 2L), (OtherDye, 1L), (Hairstyle, 1L) } },
            new Setup { At = (6920, 7800) });
        var (player, other) = (players[0], players[1]);
        await other.UntilAsync(() => other.Sees(player), "the other");
        Player.MarkAll(players);

        (await player.UseAsync(player.Item(Dye))).Should().Be(ResultCode.Success);
        (await other.ExpectAsync(220, f => f.U32(7) == player.Handle, what: "the new colour")).I32(15).Should().Be(3);
        (await player.UseAsync(player.Item(Dye))).Should().Be(ResultCode.AccessDenied, "the colour already worn");
        player.CountOf(Dye).Should().Be(1);

        Player.MarkAll(players);
        (await player.UseAsync(player.Item(OtherDye))).Should().Be(ResultCode.Success);
        (await other.ExpectAsync(220, f => f.U32(7) == player.Handle)).I32(19).Should().Be(2815);
        Player.MarkAll(players);
        (await player.UseAsync(player.Item(Hairstyle))).Should().Be(ResultCode.Success);
        var style = await other.ExpectAsync(220, f => f.U32(7) == player.Handle);
        (style.U32(11), style.I32(19)).Should().Be((701u, 2815), "the new cut keeps the colour");

        // Somebody who arrives sees it, and it is there at the next login.
        var late = await EnterAsync(new Setup { At = (6910, 7810) });
        await late.UntilAsync(() => late.Sees(player), "the player");
        using (var telecaster = GameWorld.Telecaster())
        {
            var saved = telecaster.Characters.Single(c => c.Id == player.Id);
            (saved.Models[1], saved.HairColorIndex, saved.HairColorRgb).Should().Be((701, 0, 2815));
        }

        await player.ReconnectAsync();
    }

    [Test]
    public async Task A_purse_a_coupon_and_a_point_ticket_pay_once()
    {
        var player = await EnterAsync(new Setup
        {
            At = (6900, 7850), Gold = 9_999_500_000, Items = new[] { (Purse, 1L), (BigPurse, 1L), (Coupon, 2L), (Points, 1L) }
        });
        (await player.UseAsync(player.Item(BigPurse))).Should().Be(ResultCode.TooMuchMoney);
        player.CountOf(BigPurse).Should().Be(1, "the full purse keeps it");
        var gold = player.Gold;
        (await player.UseAsync(player.Item(Purse))).Should().Be(ResultCode.Success);
        await player.UntilAsync(() => player.Gold > gold, "the gold");
        (player.Gold - gold).Should().BeInRange(1, 10);

        // One coupon used five times and thrown away in the same burst: it pays once, or not at all.
        var coupon = player.Item(Coupon);
        var use = Wire.Frame(253, coupon.Handle, player.Handle, new Pad(32));
        await CheatEconomyTests.BurstAsync(player, Enumerable.Repeat(use, 5));
        (await player.CommandAsync("/cash")).Should().Be("Item Shop points: 200", "two coupons");
        player.CountOf(Coupon).Should().Be(0);

        (await player.UseAsync(player.Item(Points))).Should().Be(ResultCode.Success);
        await player.UntilAsync(() => player.Properties.GetValueOrDefault("huntaholicpoint") is >= 100 and <= 350, "the points");
    }

    [Test]
    public async Task An_item_thrown_away_in_the_same_burst_does_not_pay_too()
    {
        var player = await EnterAsync(new Setup { At = (6900, 7900), Items = new[] { (Coupon, 1L) } });
        var coupon = player.Item(Coupon).Handle;
        var use = Wire.Frame(253, coupon, player.Handle, new Pad(32));
        var erase = Wire.Frame(208, (byte)1, coupon, 1L);
        await CheatEconomyTests.BurstAsync(player, new[] { erase, use, erase, use });

        var erased = player.Received(209).Count();
        var paid = await player.CommandAsync("/cash");
        paid.Should().Be(erased > 0 ? "Item Shop points: 0" : "Item Shop points: 100", "the coupon was either destroyed or spent");
        player.CountOf(Coupon).Should().Be(0);
    }

    [Test]
    public async Task A_recovery_scroll_heals_the_friend_it_is_used_on()
    {
        var ground = Places.Ground();
        var players = await EnterAsync(new Setup { Admin = true, At = ground, Items = new[] { (HealingScroll, 5L) } },
            new Setup { Admin = true, At = ground });
        var (healer, friend) = (players[0], players[1]);
        await healer.UntilAsync(() => healer.Sees(friend), "the friend");
        var monster = healer.NearestMonster();
        (await healer.UseAsync(healer.Item(HealingScroll), monster.Handle)).Should().Be(ResultCode.NotActable, "a monster");
        (await healer.UseAsync(healer.Item(HealingScroll), 0x7ffffff0)).Should().Be(ResultCode.NotExist);
        healer.CountOf(HealingScroll).Should().Be(5);

        Player.MarkAll(players);
        (await healer.UseAsync(healer.Item(HealingScroll), friend.Handle)).Should().Be(ResultCode.Success);
        await friend.ExpectAsync(507, f => f.U32(7) == friend.Handle && f.Ascii(12, 16) == "hp", what: "the friend's health");
        healer.Received(507).Any(f => f.U32(7) == healer.Handle && f.Ascii(12, 16) == "hp").Should().BeFalse("the user is not the one healed");
        healer.CountOf(HealingScroll).Should().Be(4);

        await healer.CommandAsync("/resetcd");
        await friend.WarpAsync(healer.X + 400, healer.Y);
        await healer.UntilAsync(() => healer.Sees(friend), "the friend, farther");
        await Task.Delay(300);
        (await healer.UseAsync(healer.Item(HealingScroll), friend.Handle)).Should().BeOneOf(ResultCode.TooFar, ResultCode.CoolTime);
        healer.CountOf(HealingScroll).Should().Be(4);
    }

    [Test]
    public async Task A_mana_potion_and_a_mana_scroll_give_their_mana_to_the_maximum_and_no_more()
    {
        const int costly = 3435, potion = 602201, scroll = 608201, elixir = 2010694;
        var player = await EnterAsync(new Setup
        {
            Admin = true, At = (6900, 8050), Items = new[] { (potion, 2L), (scroll, 1L), (elixir, 1L) }, Character = c => c.Lv = 60
        });
        var maximum = player.Properties["max_mp"];
        maximum.Should().BeGreaterThan(400);

        // Nothing to give back: the bottle is drunk all the same, and the gauge stays at its maximum.
        (await player.UseAsync(player.Item(potion))).Should().Be(ResultCode.Success);
        await player.SettleAsync();
        player.Mp.Should().Be(maximum);

        await player.CommandAsync($"/learn {costly} 1");
        for (var cast = 0; cast < 3; cast++)
        {
            await player.CommandAsync("/resetcd");
            var before = player.Mp;
            player.Cast(costly, player.Handle, 1);
            await player.UntilAsync(() => player.Mp <= before - 120, "a spell of 179 mana");
        }

        foreach (var (item, amount) in new[] { (potion, 80L), (scroll, 80L), (elixir, maximum / 10) })
        {
            await player.CommandAsync("/resetcd");
            var before = player.Mp;
            (await player.UseAsync(player.Item(item))).Should().Be(ResultCode.Success);
            // The regeneration may add its few points in between.
            await player.UntilAsync(() => player.Mp >= before + amount, $"the mana of {item}");
            player.Mp.Should().BeLessThan(before + amount + 60);
            player.CountOf(item).Should().Be(0);
        }
    }

    [Test]
    public async Task An_indulgence_washes_the_stain_and_never_below_zero()
    {
        const int indulgence = 920002, pardon = 920003;
        var player = await EnterAsync(new Setup
        {
            Admin = true, At = (6900, 8100), Items = new[] { (indulgence, 2L), (pardon, 1L) }, Character = c => c.ImmoralPoint = 1_200
        });
        player.Properties["immoral"].Should().BeInRange(11_900_000, 12_000_000);

        (await player.UseAsync(player.Item(indulgence))).Should().Be(ResultCode.Success);
        await player.UntilAsync(() => player.Properties["immoral"] is > 6_800_000 and <= 7_000_000, "five hundred points washed away");
        await player.CommandAsync("/resetcd");
        (await player.UseAsync(player.Item(pardon))).Should().Be(ResultCode.Success);
        await player.UntilAsync(() => player.Properties["immoral"] == 0, "a clean slate");

        await player.CommandAsync("/resetcd");
        (await player.UseAsync(player.Item(indulgence))).Should().Be(ResultCode.Success);
        await player.SettleAsync();
        player.Properties["immoral"].Should().Be(0, "an indulgence buys no virtue");
        await player.ReconnectAsync();
        player.Properties["immoral"].Should().Be(0);
    }

    [Test]
    public async Task Stamina_is_filled_and_a_saver_does_not_stack()
    {
        var player = await EnterAsync(new Setup
        {
            Admin = true, At = (6900, 7950), Items = new[] { (Stamina, 1L), (StaminaSaver, 2L) },
            Character = c => c.Stamina = 1000
        });
        (await player.UseAsync(player.Item(Stamina))).Should().Be(ResultCode.Success);
        await player.UntilAsync(() => player.Properties.GetValueOrDefault("stamina") >= 51_000, "the stamina");

        (await player.UseAsync(player.Item(StaminaSaver))).Should().Be(ResultCode.Success);
        await player.ExpectAsync(505, f => f.I32(13) == 4003, what: "the saver");
        await player.CommandAsync("/resetcd");
        (await player.UseAsync(player.Item(StaminaSaver))).Should().BeOneOf(ResultCode.AlreadyStaminaSaved, ResultCode.CoolTime);
        player.CountOf(StaminaSaver).Should().Be(1);
    }

    [Test]
    public async Task A_reset_item_gives_the_points_back_and_a_refused_one_stays()
    {
        var player = await EnterAsync(new Setup
        {
            Admin = true, At = (6900, 8000), Items = new[] { (ResetSkills, 1L), (ResetJob, 1L), (ResetAll, 1L) }
        });
        (await player.UseAsync(player.Item(ResetAll))).Should().Be(ResultCode.AccessDenied, "not before the first job change");
        await player.CommandAsync("/level 60");
        await player.CommandAsync("/job 201");
        await player.CommandAsync("/joblevel 20");
        await player.CommandAsync("/maxskills");
        await player.UntilAsync(() => player.Properties.GetValueOrDefault("job") == 201, "the job");
        (await player.UseAsync(player.Item(ResetJob))).Should().Be(ResultCode.AccessDenied, "skills are left");
        player.CountOf(ResetJob).Should().Be(1);

        var jp = player.Jp;
        player.Mark();
        (await player.UseAsync(player.Item(ResetSkills))).Should().Be(ResultCode.Success);
        (await player.ExpectAsync(403, f => f.U8(13) == 1, what: "the skill window emptied")).U32(7).Should().Be(player.Handle);
        await player.UntilAsync(() => player.Jp > jp, "the points back");
        player.Properties["job"].Should().Be(201, "the job stays");

        (await player.UseAsync(player.Item(ResetJob))).Should().Be(ResultCode.Success);
        await player.UntilAsync(() => player.Properties["job"] == 200, "the base job");
        player.CountOf(ResetSkills).Should().Be(0);
        player.CountOf(ResetJob).Should().Be(0);

        await player.ReconnectAsync();
        player.Properties["job"].Should().Be(200);
    }

    [Test]
    public async Task A_creature_item_serves_its_master_only()
    {
        const int form = 2101, card = 540014, passive = 40041;
        var players = await EnterAsync(new Setup
            {
                Admin = true, At = Places.Quiet(), Creatures = new[] { new Creature(form, card, Level: 20, Skills: (passive, 2)) },
                Items = new[] { (CreatureName, 2L), (CreatureReset, 1L) }
            }, new Setup { At = (6900, 8050), Items = new[] { (CreatureName, 1L), (CreatureReset, 1L) } });
        var (master, thief) = (players[0], players[1]);
        var creature = await CreatureTests.SummonAsync(master, master.Item(card));

        (await master.UseAsync(master.Item(CreatureName), master.Handle, "Tornado")).Should().Be(ResultCode.AccessDenied, "not a creature");
        (await master.UseAsync(master.Item(CreatureName), creature.Handle, "ab")).Should().Be(ResultCode.InvalidText);
        (await thief.UseAsync(thief.Item(CreatureName), creature.Handle, "Stolen")).Should().Be(ResultCode.AccessDenied);
        (await thief.UseAsync(thief.Item(CreatureReset), creature.Handle)).Should().Be(ResultCode.AccessDenied);
        (master.CountOf(CreatureName), thief.CountOf(CreatureName), thief.CountOf(CreatureReset)).Should().Be((2, 1, 1));

        master.Mark();
        (await master.UseAsync(master.Item(CreatureName), creature.Handle, "Tornado")).Should().Be(ResultCode.Success);
        (await master.ExpectAsync(30, f => f.U32(7) == creature.Handle)).Ascii(11, 19).Should().Be("Tornado");
        master.CountOf(CreatureName).Should().Be(1);

        master.Mark();
        (await master.UseAsync(master.Item(CreatureReset), creature.Handle)).Should().Be(ResultCode.Success);
        await master.ExpectAsync(403, f => f.U32(7) == creature.Handle && f.U8(13) == 1, what: "its skills taken away");

        await master.ReconnectAsync();
        var info = master.Everything(301).Last();
        info.Ascii(15, 19).Should().Be("Tornado");
        SkillTests.LevelOf(master, passive, info.U32(11)).Should().Be(0);
    }

    [Test]
    public async Task A_taming_scroll_tames_without_the_skill_and_is_spent_by_the_taming()
    {
        var player = await EnterAsync(new Setup { Admin = true, At = Places.TameableGround(), Items = new[] { (TamingScroll, 1L) } });
        await player.CommandAsync("/immortal");
        await player.CommandAsync("/level 60");
        await player.CommandAsync("/heal");
        var (monster, _) = await CreatureTests.TameableAsync(player);
        await player.WarpAsync(monster.X, monster.Y);
        (monster, var card) = await CreatureTests.TameableAsync(player);
        await player.WalkToAsync(monster, 10);
        (await player.UseAsync(player.Item(TamingScroll), monster.Handle)).Should().NotBe(ResultCode.Success, "no empty card");
        player.CountOf(TamingScroll).Should().Be(1);

        await player.CommandAsync($"/item {card} 1");
        player.Mark();
        // The session learns of the card from a read of the bag that follows the command.
        var used = ResultCode.NotEnoughSummonCard;
        for (var i = 0; i < 20 && used == ResultCode.NotEnoughSummonCard; i++)
        {
            await Task.Delay(50);
            used = await player.UseAsync(player.Item(TamingScroll), monster.Handle);
        }

        used.Should().Be(ResultCode.Success);
        await player.ExpectAsync(310, f => f.U8(7) == 0 && f.U32(12) == monster.Handle, TimeSpan.FromSeconds(20), "the taming");
        await player.UntilAsync(() => player.CountOf(TamingScroll) == 0, "the scroll spent");
    }

    [Test]
    public async Task The_window_tickets_open_far_from_any_counter()
    {
        var player = await EnterAsync(new Setup
        {
            Admin = true, At = Places.Quiet(), Gold = 1_000_000, Items = new[] { (StorageTicket, 1L), (AuctionTicket, 1L), (MarketTicket, 1L) }
        });
        (await player.UseAsync(player.Item(StorageTicket))).Should().Be(ResultCode.Success);
        await player.ExpectAsync(211, what: "the storage");
        player.Send(212, 0u, (byte)4, 0L);

        // The three tickets share a fifteen second delay.
        (await player.UseAsync(player.Item(AuctionTicket))).Should().Be(ResultCode.CoolTime);
        await player.CommandAsync("/resetcd");
        player.Mark();
        (await player.UseAsync(player.Item(AuctionTicket))).Should().Be(ResultCode.Success);
        (await player.ExpectAsync(3000, what: "the auction window")).I32(7).Should().Be(4);

        await player.CommandAsync("/resetcd");
        player.Mark();
        (await player.UseAsync(player.Item(MarketTicket))).Should().Be(ResultCode.Success);
        var market = await player.ExpectAsync(250, what: "the market");
        market.U16(11).Should().BeGreaterThan(0);
        // Its goods are paid in chips: without any the purchase is judged, not dropped for want of an open market.
        (await player.AskAsync(251, market.I32(13), (ushort)1)).Should().BeOneOf(ResultCode.Success, ResultCode.NotEnoughMoney,
            ResultCode.NotEnoughHuntaholicPoint);
    }

    [Test]
    public async Task An_item_whose_effect_does_not_exist_is_never_spent()
    {
        var player = await EnterAsync(new Setup { At = (6900, 8100), Items = new[] { (UnknownSpell, 1L), (NoEffect, 1L) } });
        foreach (var code in new[] { UnknownSpell, NoEffect })
        {
            (await player.UseAsync(player.Item(code))).Should().Be(ResultCode.NotActable);
            player.CountOf(code).Should().Be(1);
        }
    }
}
