using Microsoft.EntityFrameworkCore;
using Navislamia.Game.Network.Clients;
using Navislamia.LoadTest;

namespace Navislamia.E2ETests.Scenarios;

/// <summary>A modified client against its own character: entering twice, inventing characters, stats, skills, jobs.</summary>
public sealed class CheatSessionTests : Scenario
{
    private const int Potion = 602001, CreatureControl = 1801, Strike = 2001, Heal = 3201;

    [Test]
    public async Task Entering_the_world_again_gives_nothing_back()
    {
        var player = await EnterAsync(new Setup { At = (8306, 6850), Gold = 1_000 });
        await NpcTests.OpenShopAsync(player, 1007, "open_market( 'flat_sum_deva_etc' )");
        (await player.AskAsync(251, Potion, (ushort)2)).Should().Be(ResultCode.Success);
        await player.SettleAsync();
        var spent = player.Gold;
        spent.Should().BeLessThan(1_000);

        player.Mark();
        for (var i = 0; i < 3; i++) player.Send(Frames.LoginFrame(player.Name, (int)player.Race));
        await player.ExpectNothingAsync(Frames.LoginResult);

        // The lobby and another entry in the same write: the second character is only read once the first is saved.
        player.Send(Wire.Frame(25));
        player.Send(Wire.Frame(23));
        for (var i = 0; i < 3; i++) player.Send(Frames.LoginFrame(player.Name, (int)player.Race));
        await Task.Delay(1_000);
        await player.DisconnectAsync();

        var saved = await Saved.OfAsync(player);
        (saved.Gold, saved.InBag(Potion)).Should().Be((spent, 2));
    }

    /// <summary>The official keeps the time left with the character; without it a trip to the lobby readies everything.</summary>
    [Test]
    public async Task Leaving_readies_neither_the_spells_nor_the_potions()
    {
        const int summon = 4001, card = 540014, other = 540011, vial = 691101;
        var player = await EnterAsync(new Setup
        {
            At = Places.Quiet(), Creatures = new[] { new Creature(2101, card), new Creature(1801, other) }, Items = new[] { (vial, 5L) },
        });
        await CreatureTests.SummonAsync(player, player.Item(card));
        (await player.UseAsync(player.Item(vial))).Should().Be(ResultCode.Success);
        (await player.UseAsync(player.Item(vial))).Should().Be(ResultCode.CoolTime);

        for (var i = 0; i < 2; i++)
        {
            await player.ReconnectAsync();
            var shown = player.Everything(403).Last(f => f.U32(7) == player.Handle);
            var entry = Enumerable.Range(0, shown.U16(11)).Select(n => 14 + 14 * n).Single(at => shown.I32(at) == summon);
            shown.U32(entry + 10).Should().BeInRange(3_000, 6_000, "the skill window counts on");
            player.Everything(217).Last().U32(7 + 4 * 2).Should().BeInRange(3_000, 6_000, "and so does the bag");

            player.Mark();
            player.Cast(summon, player.Item(other).Handle);
            (await player.CastErrorAsync(summon)).Should().Be(ResultCode.CoolTime);
            (await player.UseAsync(player.Item(vial))).Should().Be(ResultCode.CoolTime);
        }

        player.CountOf(vial).Should().Be(4);
    }

    [Test]
    public async Task Two_entries_at_once_make_one_character()
    {
        var player = await EnterAsync(new Setup { Gold = 500 });
        await player.ReturnToLobbyAsync();
        await player.CharacterListAsync();

        player.Mark();
        for (var i = 0; i < 5; i++) player.Send(Frames.LoginFrame(player.Name, (int)player.Race));
        await player.ExpectAsync(Frames.LoginResult);
        await player.SettleAsync();

        player.Received(Frames.LoginResult).Should().ContainSingle();
        player.Gold.Should().Be(500);
    }

    [Test]
    public async Task A_character_of_another_account_does_not_enter()
    {
        var owner = await EnterAsync(new Setup { Gold = 500 });
        await owner.DisconnectAsync();
        var thief = await EnterAsync();
        await thief.ReturnToLobbyAsync();
        await thief.CharacterListAsync();

        thief.Mark();
        thief.Send(Frames.LoginFrame(owner.Name, (int)owner.Race));
        await Task.Delay(1_000);

        thief.Received(Frames.LoginResult).Where(f => Frames.LoginResultOf(f).Result == 0).Should().BeEmpty();
        thief.Received(1001).Should().BeEmpty();
    }

    [Test]
    public async Task Names_are_judged_at_the_creation_itself()
    {
        var owner = await EnterAsync();
        var player = await LobbyAsync();
        await player.CharacterListAsync();

        foreach (var name in new[] { owner.Name, owner.Name.ToUpperInvariant(), owner.Name.ToLowerInvariant() })
            (await CreateAsync(player, name)).Should().Be(ResultCode.AlreadyExist, name);
        foreach (var name in new[] { "ab", "with space", "quote'name", "under_score", "semi;colon", "tab\tname" })
            (await CreateAsync(player, name)).Should().Be(ResultCode.InvalidText, name);
        (await CreateAsync(player, "")).Should().NotBe(ResultCode.Success);

        (await player.CharacterListAsync()).Should().BeEmpty();
    }

    [Test]
    public async Task An_account_never_passes_its_number_of_characters()
    {
        var player = await LobbyAsync();
        await player.CharacterListAsync();

        player.Mark();
        for (var i = 0; i < 12; i++) player.Send(Create(Player.NewName()));
        await player.UntilAsync(() => player.Received(Frames.Result).Count(f => f.U16(7) == Frames.CreateCharacter) == 12, "twelve answers", TimeSpan.FromSeconds(15));

        (await player.CharacterListAsync()).Should().HaveCount(6);
    }

    [Test]
    public async Task Two_accounts_asking_for_one_name_at_once_do_not_share_it()
    {
        var players = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => LobbyAsync()));
        var name = Player.NewName();

        var answers = await Task.WhenAll(players.Select(p => CreateAsync(p, name)));

        answers.Count(a => a == ResultCode.Success).Should().Be(1);
        await using var db = GameWorld.Telecaster();
        (await db.Characters.CountAsync(c => c.CharacterName == name)).Should().Be(1);
    }

    [Test]
    public async Task The_character_selection_is_closed_to_a_player_in_the_world()
    {
        var player = await EnterAsync();

        player.Mark();
        player.Send(Create(Player.NewName()));
        player.Send(Wire.Frame(2003, new Text(player.Name, 19)));
        await Task.Delay(700);

        player.Received(Frames.Result).Should().BeEmpty();
        await using var db = GameWorld.Telecaster();
        var account = await db.Characters.Where(c => c.CharacterName == player.Name).Select(c => c.AccountId).SingleAsync();
        (await db.Characters.CountAsync(c => c.AccountId == account)).Should().Be(1);
    }

    [Test]
    public async Task No_property_the_client_writes_changes_the_character()
    {
        var player = await EnterAsync(new Setup { Gold = 10 });
        var hp = player.Properties["max_hp"];

        foreach (var name in new[] { "hp", "max_hp", "gold", "level", "exp", "jp", "chaos", "job", "job_level", "permission", "immoral", "stamina", "storage_gold", "huntaholic_point", "tp" })
            player.Send(Wire.Frame(508, new Text(name, 16), System.Text.Encoding.ASCII.GetBytes("999999"), (byte)0));
        await player.ReconnectAsync();

        (player.Gold, player.Level, player.Properties["max_hp"]).Should().Be((10, 1, hp));
        await using var db = GameWorld.Telecaster();
        var saved = await db.Characters.SingleAsync(c => c.CharacterName == player.Name);
        (saved.Permission, saved.Jp, saved.Exp, saved.Jlv, saved.Chaos).Should().Be((0, 0, 0, 1, 0));
    }

    [Test]
    public async Task The_same_jp_are_not_spent_twice()
    {
        var need = await PriceOfTheNextJobLevelAsync(8);
        var player = await EnterAsync(new Setup { Character = c => { c.Jlv = 8; c.Jp = need; } });
        var (jp, before) = (player.Jp, player.Properties["job_level"]);
        jp.Should().Be(need);

        // The skill waits for the database while the job level is paid at once.
        await CheatEconomyTests.BurstAsync(player, new[]
        {
            Wire.Frame(402, player.Handle, CreatureControl, (byte)1, (byte)0), Wire.Frame(410, player.Handle), Wire.Frame(410, player.Handle),
            Wire.Frame(402, player.Handle, CreatureControl, (byte)1, (byte)0),
        });

        await player.ReconnectAsync();
        var levels = player.Properties["job_level"] - before;
        var learned = SkillTests.LevelOf(player, CreatureControl);
        (levels * need + learned * 4 + player.Jp).Should().Be(jp, $"{levels} job level(s) at {need}, {learned} skill level(s) at 4");
    }

    [Test]
    public async Task Skills_are_learned_by_their_owner_one_level_at_a_time()
    {
        var players = await EnterAsync(new Setup { Admin = true }, new Setup());
        var (player, other) = (players[0], players[1]);
        await player.CommandAsync("/joblevel 8");
        await player.CommandAsync("/jp 100000");
        await player.UntilAsync(() => player.Jp >= 100_000, "the JP");

        (await player.AskAsync(402, other.Handle, CreatureControl, (byte)1, (byte)0)).Should().NotBe(ResultCode.Success);
        foreach (var skill in new[] { 0, -1, 999_999, int.MaxValue })
            (await player.AskAsync(402, player.Handle, skill, (byte)1, (byte)0)).Should().NotBe(ResultCode.Success, $"skill {skill}");
        foreach (var level in new byte[] { 0, 2, 10, 255 })
            (await player.AskAsync(402, player.Handle, CreatureControl, level, (byte)0)).Should().NotBe(ResultCode.Success, $"level {level}");

        SkillTests.LevelOf(player, CreatureControl).Should().Be(0);
        SkillTests.LevelOf(other, CreatureControl).Should().Be(0);
        player.Jp.Should().BeGreaterThanOrEqualTo(100_000);
    }

    [Test]
    public async Task Only_a_learned_skill_is_cast_at_its_learned_level_by_its_caster()
    {
        var players = await EnterAsync(new Setup { Admin = true, At = (6700, 7800) }, new Setup { At = (6720, 7800) });
        var (player, other) = (players[0], players[1]);
        (await CastAsync(player, Strike, player.Handle, 1)).Should().NotBe(ResultCode.Success, "it was never learned");

        await player.CommandAsync("/level 20");
        await player.CommandAsync($"/learn {Heal} 1");
        await player.UntilAsync(() => SkillTests.LevelOf(player, Heal) == 1, "the heal");
        await player.SettleAsync();
        player.Mark();
        player.Send(400, (ushort)Heal, other.Handle, other.Handle, player.X, player.Y, 0f, player.Layer, (byte)1);
        await Task.Delay(500);
        player.Received(401).Where(f => f.U16(7) == Heal && f.U32(10) == other.Handle && f.U16(52) == 0).Should().BeEmpty("nobody casts for another");

        (await CastAsync(player, Heal, player.Handle, 50)).Should().Be(ResultCode.Success);
        player.Received(401).Where(f => f.U16(7) == Heal).Should().NotBeEmpty()
            .And.OnlyContain(f => f.U8(9) == 1, "the level 50 was never learned: the one learned is cast");
    }

    [Test]
    public async Task What_belongs_to_another_player_does_not_obey()
    {
        const int strength = 164401;
        var players = await EnterAsync(new Setup { At = (6700, 8100), Items = new[] { (103101, 1L) } },
            new Setup { Admin = true, At = (6720, 8100), Items = new[] { (103101, 1L), (Potion, 3L) } });
        var (cheater, victim) = (players[0], players[1]);
        victim.Say($"/buff {strength} 1 600");
        await victim.ExpectAsync(505, f => f.I32(13) == strength);
        victim.Mark();

        (await cheater.AskAsync(200, (sbyte)0, victim.Item(103101).Handle, 0u)).Should().NotBe(ResultCode.Success);
        (await cheater.AskAsync(200, (sbyte)0, victim.Item(103101).Handle, victim.Handle)).Should().NotBe(ResultCode.Success);
        (await cheater.AskAsync(253, victim.Item(Potion).Handle, cheater.Handle, new Pad(32))).Should().NotBe(ResultCode.Success);
        (await cheater.AskAsync(408, victim.Handle, strength)).Should().NotBe(ResultCode.Success);
        (await cheater.AskAsync(410, victim.Handle)).Should().NotBe(ResultCode.Success);
        (await cheater.AskAsync(218, false, victim.Item(Potion).Handle, cheater.Item(103101).Handle)).Should().NotBe(ResultCode.Success);
        cheater.Send(100, victim.Handle, cheater.Handle);
        foreach (var position in new sbyte[] { -1, 24 + 4, 99, sbyte.MinValue })
            (await cheater.AskAsync(200, position, cheater.Item(103101).Handle, 0u)).Should().NotBe(ResultCode.Success, $"slot {position}");
        await Task.Delay(500);

        victim.Received(505).Where(f => f.I32(13) == strength && f.U16(17) == 0).Should().BeEmpty();
        victim.Received(Frames.AttackEvent).Should().BeEmpty();
        (victim.CountOf(Potion), victim.Item(103101).Worn).Should().Be((3, false));
    }

    [Test]
    public async Task A_sword_is_worn_in_no_slot_but_its_own_and_only_once()
    {
        var player = await EnterAsync(new Setup { At = (6700, 8300), Items = new[] { (103101, 1L) } });
        var handle = player.Item(103101).Handle;
        for (sbyte slot = 1; slot < 28; slot++)
        {
            player.Mark();
            player.Send(200, slot, handle, 0u);
            await player.ResultAsync(200);
            // The off hand is the sword's too, for who may hold two: a beginner's goes to the right hand.
            if (player.Item(103101).Worn)
            {
                (await player.AskAsync(201, (sbyte)player.Item(103101).Wear, 0u)).Should().Be(ResultCode.Success);
                await player.UntilAsync(() => !player.Item(103101).Worn, "the sword off");
            }
        }

        (await Saved.OfAsync(player)).Worn.Should().NotContain(103101);
    }

    private static async Task<ResultCode> CastAsync(Player player, int skill, uint target, byte level)
    {
        player.Mark();
        player.Cast(skill, target, level);
        return await player.CastErrorAsync(skill);
    }

    private async Task<long> PriceOfTheNextJobLevelAsync(int level)
    {
        var player = await EnterAsync(new Setup { Character = c => { c.Jlv = level; c.Jp = 1_000_000; } });
        (await player.AskAsync(410, player.Handle)).Should().Be(ResultCode.Success);
        await player.UntilAsync(() => player.Jp < 1_000_000, "the price");
        return 1_000_000 - player.Jp;
    }

    [Test]
    public async Task A_role_lost_during_the_world_entry_is_lost()
    {
        var players = await EnterAsync(new Setup { Admin = true }, new Setup { At = (6920, 7550) });
        var (admin, helper) = (players[0], players[1]);

        for (var round = 0; round < 8; round++)
        {
            await helper.ReturnToLobbyAsync();
            (await admin.CommandAsync($"/setrole {helper.Name} gm")).Should().EndWith("is now GM.");

            var entry = helper.EnterWorldAsync();
            await Task.Delay(round * 5);
            (await admin.CommandAsync($"/setrole {helper.Name} player")).Should().EndWith("is now player.");
            await entry;

            await helper.SettleAsync();
            (await helper.CommandAsync("/target")).Should().StartWith("Unknown command", $"round {round}");
        }
    }

    [Test]
    public async Task An_administrator_online_is_stopped_from_the_console()
    {
        var players = await EnterAsync(new Setup { Admin = true }, new Setup { Admin = true, At = (6920, 7550) });
        var (admin, thief) = (players[0], players[1]);
        (await thief.CommandAsync("/immortal on")).Should().StartWith("Immortal");
        (await admin.CommandAsync($"/kick {thief.Name}")).Should().Be("Player not found.", "nobody outranks an ADMIN");

        thief.Mark();
        (await GameWorld.RunConsoleAsync("--set-role", thief.Name, "player")).Should().Be(0);

        (await thief.LineAsync("@SYSTEM", "Your role is now ")).Should().Be("Your role is now player.");
        (await thief.CommandAsync("/item 602001")).Should().StartWith("Unknown command");
        admin.Say($"/kick {thief.Name}");
        await thief.UntilAsync(() => !thief.Connected, "the kick");
    }

    private static byte[] Create(string name) => Frames.CreateCharacterFrame(new LobbyCharacterInfo
    {
        Sex = 2, Race = (int)Race.Deva, ModelId = new[] { 101, 205, 301, 401, 501 }, Name = name, CreateTime = "", DeleteTime = "",
    });

    private static async Task<ResultCode> CreateAsync(Player player, string name)
    {
        player.Mark();
        player.Send(Create(name));
        return await player.ResultAsync(Frames.CreateCharacter);
    }
}
