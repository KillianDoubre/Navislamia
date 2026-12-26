namespace Navislamia.E2ETests.Scenarios;

/// <summary>Every command of the chat, by the staff and by the players.</summary>
public sealed class GmCommandTests : Scenario
{
    private static readonly Setup Admin = new() { Admin = true, At = (6900, 7550) };

    /// <summary>A command that takes an argument explains itself when it is missing or absurd, and changes nothing.</summary>
    [Test]
    public async Task A_badly_typed_command_answers_its_usage()
    {
        var player = await EnterAsync(Admin);
        (await player.CommandAsync("/")).Should().Contain("/help");
        (await player.CommandAsync("/nosuchcommand")).Should().Be("Unknown command: /nosuchcommand. Type /help.");
        foreach (var command in new[]
                 {
                     "/change_name", "/block_chat", "/check_auto_user", "/force_warp", "/invisible 3", "/kick", "/rebirth now",
                     "/revive a b", "/petrevive 9", "/resetcd now", "/lv 0", "/lv x", "/addcash", "/addcash 0", "/setrole x",
                     "/setrole a emperor", "/hold maybe", "/granttitle", "/revoketitle a x", "/title", "/title x",
                     "/subtitle 6 1", "/ride", "/ride x", "/walk maybe", "/notice", "/warp", "/warp x y", "/item",
                     "/item x", "/skillcard", "/gold", "/level", "/petlevel", "/petevolve 9", "/exp", "/exp -5", "/jp",
                     "/joblevel", "/job", "/race elf", "/petresetskills 9", "/learn", "/buff", "/immortal maybe", "/speed x",
                     "/pk maybe", "/chaos", "/gametime x", "/rate exp",
                 })
        {
            (await player.CommandAsync(command)).Should().StartWith("Usage: /", $"{command} is badly typed");
        }

    }

    /// <summary>The archives are read back by PostgreSQL itself before the answer.</summary>
    [Test]
    public async Task An_administrator_backs_up_the_databases()
    {
        var player = await EnterAsync(Admin);
        player.Mark();
        player.Say("/backup");
        (await player.LineAsync("@SYSTEM", "Backup ", TimeSpan.FromSeconds(5))).Should().Be("Backup started.");
        (await player.LineAsync("@SYSTEM", "Backup done", TimeSpan.FromSeconds(60))).Should().StartWith("Backup done: Arcadia, Telecaster, auth, ");

        var files = Directory.GetFiles(Path.Combine(GameWorld.Folder, "backups")).Select(f => Path.GetFileName(f)).ToArray();
        foreach (var database in new[] { "Arcadia", "Telecaster", "auth" })
        {
            files.Should().ContainSingle(f => f.StartsWith(database + "-") && f.EndsWith(".dump"));
            files.Should().ContainSingle(f => f.StartsWith(database + "-") && f.EndsWith(".sha256"));
        }

        files.Should().NotContain(f => f.EndsWith(".partial"));
    }

    [Test]
    public async Task Help_shows_each_one_its_own_commands()
    {
        var players = await EnterAsync(Admin, new Setup());
        foreach (var player in players)
        {
            await player.CommandAsync("/help");
            await player.SettleAsync();
        }

        players[0].EverythingLines("@SYSTEM").Should().Contain(l => l.StartsWith("/item ")).And.Contain(l => l.StartsWith("/kick "));
        players[1].EverythingLines("@SYSTEM").Should().Contain(l => l.StartsWith("/titles")).And.NotContain(l => l.StartsWith("/item "))
            .And.NotContain(l => l.StartsWith("/kick "));
    }

    [Test]
    public async Task The_character_is_edited_and_kept()
    {
        var player = await EnterAsync(Admin);
        player.Say("/lv 50");
        await player.UntilAsync(() => player.Level == 50, "level 50");
        await player.CommandAsync("/jp 5000");
        await player.UntilAsync(() => player.Jp >= 5000, "the job points");
        var jp = player.Jp;
        (await player.CommandAsync("/jp -1000")).Should().Be($"JP: {jp - 1000}.");
        (await player.CommandAsync("/gold 12345")).Should().Be("Gold: 12345.");
        (await player.CommandAsync("/gold -99999999")).Should().Be("Gold: 0.");
        await player.CommandAsync("/gold 777");
        (await player.CommandAsync("/chaos 100")).Should().Be("Chaos: 100.");
        var exp = player.Exp;
        await player.CommandAsync("/exp 10");
        await player.UntilAsync(() => player.Exp == exp + 10, "the experience");
        (await player.CommandAsync("/item 602001 7")).Should().Be("Item 602001 x7 added.");
        (await player.CommandAsync("/item 999999999 1")).Should().StartWith("Unknown item code");
        (await player.CommandAsync("/save")).Should().Be("Progress saved.");

        await player.ReconnectAsync();
        player.Level.Should().Be(50);
        (player.Gold, player.Jp).Should().Be((777, jp - 1000));
        player.CountOf(602001).Should().Be(7);

        player.Say("/lv 3");
        await player.UntilAsync(() => player.Level == 3, "a level taken back");
    }

    [Test]
    public async Task The_job_the_race_and_the_skills_are_set()
    {
        var player = await EnterAsync(Admin);
        await player.CommandAsync("/level 180");
        (await player.CommandAsync("/job 220")).Should().StartWith("Job 220, job level 1", "a master class of the Deva");
        (await player.CommandAsync("/job 220")).Should().Be("Already job 220.");
        (await player.CommandAsync("/job 120")).Should().Contain("not in this race's tree");
        await player.UntilAsync(() => player.Properties["job"] == 220, "the job");
        (await player.CommandAsync("/joblevel 20")).Should().NotStartWith("Usage");
        (await player.CommandAsync("/maxskills")).Should().Contain("skills raised");
        (await player.CommandAsync("/maxskills")).Should().StartWith("Every skill");
        (await player.CommandAsync("/resetskills")).Should().StartWith("Skills reset.");
        (await player.CommandAsync("/resetskills")).Should().Be("No learned skills to reset.");

        (await player.CommandAsync("/race deva")).Should().Contain("already has this race");
        (await player.CommandAsync("/race asura")).Should().StartWith("Race changed");
        await player.UntilAsync(() => player.Properties["job"] == 300, "the base job");
        var job = player.Properties["job"];
        await player.ReconnectAsync();
        player.Properties["job"].Should().Be(job);
    }

    [Test]
    public async Task Life_death_and_the_stance_obey()
    {
        // A game master may act on the ones below, never on a peer.
        var players = await EnterAsync(new Setup { At = (6920, 7550), Character = c => c.Permission = 80 }, Admin);
        var (player, witness) = (players[0], players[1]);
        await witness.UntilAsync(() => witness.Sees(player), "the other");

        (await player.CommandAsync("/revive")).Should().Be("You are already alive.");
        player.Say("/die");
        await player.UntilAsync(() => player.Hp == 0, "the death");
        (await player.CommandAsync("/die")).Should().Be("You are already dead.");
        (await player.CommandAsync("/heal")).Should().Contain("resurrect first");
        (await player.CommandAsync("/sitdown")).Should().Contain("while dead");
        (await player.CommandAsync("/revive")).Should().Be("Revived.");
        player.Hp.Should().BePositive();
        player.Say("/die");
        await player.UntilAsync(() => player.Hp == 0, "the second death");
        (await witness.CommandAsync($"/revive {player.Name}")).Should().Be($"Revived {player.Name}.");
        await player.UntilAsync(() => player.Hp > 0, "the life given back");
        (await witness.CommandAsync($"/revive {player.Name}")).Should().EndWith("is already alive.");
        player.Say("/rebirth");
        (await player.CommandAsync("/heal")).Should().Be("HP and MP restored.");

        foreach (var (on, off, bit) in new[] { ("/sitdown", "/standup", 8), ("/walk on", "/walk off", -1), ("/battle", "/normal", -1), ("/pk on", "/pk off", 11), ("/invisible 1", "/invisible 2", -1) })
        {
            var before = player.Status;
            var suffix = on == "/battle" ? $" {player.Handle}" : "";
            witness.Mark();
            player.Say(on + suffix);
            await player.UntilAsync(() => player.Status != before, on);
            if (bit >= 0) (player.Status & (1u << bit)).Should().NotBe(0, on);
            await witness.ExpectAsync(500, f => f.U32(7) == player.Handle && f.U32(11) == player.Status, what: $"{on} seen by the other");
            player.Say(off + suffix);
            await player.UntilAsync(() => player.Status == before, off);
        }

        // Silent on somebody else's handle.
        player.Say($"/battle {witness.Handle}");
        await player.ExpectNothingAsync(500, f => f.U32(7) == witness.Handle);
        (await player.CommandAsync("/invisible")).Should().Be("Invisible : false");
    }

    [Test]
    public async Task The_travels_of_a_game_master()
    {
        var players = await EnterAsync(Admin, new Setup { At = (7405, 6340) });
        var (master, player) = (players[0], players[1]);

        master.Say($"/force_warp {player.Name}");
        await master.UntilAsync(() => Math.Abs(master.X - 7405) < 60 && Math.Abs(master.Y - 6340) < 60, "beside the player");
        master.Say($"/force_warp 6900 7600 {player.Name}");
        await player.UntilAsync(() => Math.Abs(player.X - 6900) < 60 && Math.Abs(player.Y - 7600) < 60, "the player moved");
        master.Say("/force_warp 6900 7650");
        await master.UntilAsync(() => Math.Abs(master.Y - 7650) < 60, "the master moved");
        (await master.CommandAsync("/force_warp Nobody")).Should().Be("Player not found.");
        (await master.CommandAsync("/position")).Should().Contain("6900");

        master.Mark();
        master.Say("/home");
        await master.ExpectAsync(12, what: "the way home");
        await master.LineAsync("@SYSTEM", "Back at");
        (await master.CommandAsync("/target")).Should().Be("No target.");
        (await master.CommandAsync("/speed 300")).Should().Be("Move speed: 300.");
        (await master.CommandAsync("/speed")).Should().Be("Move speed reset.");
        (await master.CommandAsync("/immortal")).Should().StartWith("Immortal");
        (await master.CommandAsync("/immortal off")).Should().StartWith("Mortal");
    }

    [Test]
    public async Task A_target_is_described_and_a_state_is_put()
    {
        var player = await EnterAsync(new Setup { Admin = true, At = Places.Ground() });
        var monster = player.NearestMonster();
        player.Target(monster.Handle);
        (await player.CommandAsync("/target")).Should().StartWith($"Monster {Player.ResourceOf(monster)} ");
        (await player.CommandAsync("/buff 164401 1 60")).Should().StartWith("State 164401 level 1 for 60 s.");
        await player.ExpectAsync(505, f => f.I32(13) == 164401);
        (await player.CommandAsync("/buff 1")).Should().StartWith("Unknown state");
        (await player.CommandAsync("/learn 1")).Should().StartWith("Unknown skill");
        (await player.CommandAsync("/learn 1801 99")).Should().Contain("stops at level");
        (await player.CommandAsync("/skillcard 1")).Should().StartWith("Unknown skill card");
        (await player.CommandAsync("/favor")).Should().Be("No favor recorded.");
        (await player.CommandAsync("/cash")).Should().Be("Item Shop points: 0");
        (await player.CommandAsync("/addcash -5")).Should().StartWith("The balance cannot go below zero");
        (await player.CommandAsync("/petrevive")).Should().Be("Formation slot 1 has no creature.");
        (await player.CommandAsync("/petlevel 5")).Should().Be("Formation slot 1 has no creature.");
        (await player.CommandAsync("/petevolve")).Should().Be("Formation slot 1 has no creature.");
        (await player.CommandAsync("/petresetskills")).Should().Be("Formation slot 1 has no creature.");
        (await player.CommandAsync("/hold")).Should().Be("No available summon.");
    }

    [Test]
    public async Task A_moderator_mutes_checks_and_kicks()
    {
        var players = await EnterAsync(Admin, new Setup { At = (6920, 7550) }, new Setup { At = (6940, 7550) });
        var (admin, moderator, player) = (players[0], players[1], players[2]);
        await admin.CommandAsync($"/setrole {moderator.Name} mod");
        await moderator.LineAsync("@SYSTEM", "Your role is now ");

        (await moderator.CommandAsync($"/block_chat {player.Name} 5")).Should().Be($"Chat block: {player.Name}, 5 minutes.");
        (await player.AskChatAsync("vous m'entendez ?")).Should().Be(ResultCode.BlockChat);
        (await moderator.CommandAsync($"/block_chat {player.Name}")).Should().MatchRegex(@"Chat block: \d{3} seconds\.");
        await player.ReconnectAsync();
        (await player.AskChatAsync("et maintenant ?")).Should().Be(ResultCode.BlockChat, "the block is saved");
        await moderator.CommandAsync($"/block_chat {player.Name} 0");
        moderator.Mark();
        player.Say("merci");
        await moderator.ExpectAsync(21, what: "the voice given back");

        (await moderator.CommandAsync($"/check_auto_user {player.Name}")).Should().Be("auto_user: 0");
        // Never on a peer nor on a superior: they do not even seem to exist.
        (await moderator.CommandAsync($"/kick {admin.Name}")).Should().Be("Player not found.");
        (await moderator.CommandAsync("/setrole someone gm")).Should().StartWith("Unknown command");
        (await admin.CommandAsync($"/setrole {admin.Name} player")).Should().Be("You cannot change your own role.");
        (await admin.CommandAsync($"/setrole {player.Name} admin")).Should().Contain("server console only");
        (await admin.CommandAsync("/setrole Nobodyhere gm")).Should().Be("Player not found.");

        moderator.Say($"/kick {player.Name}");
        await player.UntilAsync(() => !player.Connected, "the kick");
        await admin.UntilAsync(() => !admin.Sees(player), "the kicked player gone");

        Player.MarkAll(admin, moderator);
        moderator.Say("/notice Bonsoir a tous");
        (await admin.LineAsync(moderator.Name)).Should().Be("Bonsoir a tous");
    }

    [Test]
    public async Task A_character_is_renamed_once_everywhere()
    {
        var players = await EnterAsync(new Setup { At = (6900, 7550) }, new Setup { At = (6920, 7550) });
        var (player, friend) = (players[0], players[1]);
        await friend.UntilAsync(() => friend.Sees(player), "the other");
        await Player.FormPartyAsync(player, friend);
        Player.MarkAll(players);

        async Task<string> RenameAsync(string name)
        {
            player.Say($"/change_name {name}");
            return await player.LineAsync("@NOTICE");
        }

        (await RenameAsync("abc")).Should().Be("@128", "too short");
        (await RenameAsync(player.Name)).Should().Be("@118", "the same name");
        (await RenameAsync(friend.Name)).Should().Be("@18", "taken");
        var name = Player.NewName();
        (await RenameAsync(name)).Should().Be("@131");
        (await friend.ExpectAsync(30, f => f.U32(7) == player.Handle, what: "the new name above the head")).Ascii(11, 19).Should().Be(name);
        (await RenameAsync(Player.NewName())).Should().Be("@130", "only once");

        player.TakeName(name);
        await player.ReconnectAsync();
        (await friend.CommandAsync("/position")).Should().NotBeEmpty();
        friend.EverythingLines("@PARTY").Should().Contain(l => l.Contains(name), "the party follows");
    }
}

/// <summary>The commands that move the whole world: they run once every other scenario is over.</summary>
[NonParallelizable, Order(1)]
public sealed class WorldCommandTests : Scenario
{
    [Test]
    public async Task A_blessing_of_the_world_reaches_everyone_and_waits_before_the_next()
    {
        const int blessing = 910077, otherBlessing = 910078, state = 9946;
        var players = await EnterAsync(new Setup { At = (6900, 7550), Items = new[] { (blessing, 2L), (otherBlessing, 1L) } },
            new Setup { At = Places.Quiet(), Items = new[] { (blessing, 1L) } });
        var (player, far) = (players[0], players[1]);
        Player.MarkAll(players);

        (await player.UseAsync(player.Item(blessing))).Should().Be(ResultCode.Success);
        await far.ExpectAsync(505, f => f.U32(7) == far.Handle && f.I32(13) == state, what: "the blessing at the other end of the world");
        await player.ExpectAsync(505, f => f.U32(7) == player.Handle && f.I32(13) == state, what: "the blessing");
        (await far.LineAsync("@NOTICE", "@2932")).Should().Contain(player.Name);
        player.CountOf(blessing).Should().Be(1);

        (await far.UseAsync(far.Item(blessing))).Should().Be(ResultCode.CoolTime);
        await far.LineAsync("@SYSTEM", "@2931");
        far.CountOf(blessing).Should().Be(1, "kept until it can be used");
        (await player.UseAsync(player.Item(otherBlessing))).Should().Be(ResultCode.Success, "another blessing has its own delay");
    }

    [Test]
    public async Task A_rate_event_multiplies_the_experience_and_is_announced()
    {
        var players = await EnterAsync(new Setup { Admin = true, At = Places.Ground() }, new Setup());
        var (admin, player) = (players[0], players[1]);
        (await player.CommandAsync("/rates")).Should().NotBeEmpty();
        (await admin.CommandAsync("/rate reset jp")).Should().StartWith("No ");

        var plain = await GainAsync(admin);
        player.Mark();
        admin.Say("/rate exp 10 5m");
        await player.ExpectAsync(22, f => LoadTest.Frames.ChatOf(f).Message.Contains("10"), what: "the announcement");
        var boosted = await GainAsync(admin);
        boosted.Should().BeGreaterThan(plain * 4, "ten times the experience");
        (await admin.CommandAsync("/rate")).Should().NotBeEmpty();
        player.Mark();
        admin.Say("/rate reset");
        await player.ExpectAsync(22, what: "the end announced");
    }

    /// <summary>The experience of one kill of a monster near the player's level, at level 1.</summary>
    private static async Task<long> GainAsync(Player player)
    {
        player.Say("/lv 1");
        await player.ExpectAsync(1003, what: "the experience of level 1");
        var (x, y) = Places.Ground();
        await player.WarpAsync(x, y);
        player.Mark();
        var before = player.Exp;
        var kills = player.Monsters.Count(m => !player.IsDead(m.Handle));
        player.Say("/doit");
        await player.LineAsync("@SYSTEM");
        await player.SettleAsync();
        return (player.Exp - before) / Math.Max(1, kills);
    }

    [Test]
    public async Task The_world_clock_is_shifted_for_everybody()
    {
        var players = await EnterAsync(new Setup { Admin = true }, new Setup());
        (await players[0].CommandAsync("/gametime")).Should().Contain("offset 0 h");
        players[1].Mark();
        (await players[0].CommandAsync("/gametime 12")).Should().Contain("offset 12 h");
        var time = await players[1].ExpectAsync(1101, what: "the time of everybody");
        (await players[0].CommandAsync("/gametime 0")).Should().Contain("offset 0 h");
        var real = players[0].Everything(1101).Last();
        (time.I64(11) - real.I64(11)).Should().BeInRange(12 * 3600 - 60, 12 * 3600 + 60);
    }
}
