#nullable disable
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using FakeItEasy;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Dungeons;
using Navislamia.Game.Services.Props;
using Navislamia.Game.Services.Stats;
using Navislamia.Game.Network.Packets.Game;
using NUnit.Framework;

namespace Tests.Game;

public partial class GuildTests
{
    private const int Dungeon = 130000;

    private static MonsterInstance[] GuardiansOf(Harness h, DungeonRoom room, int post)
    {
        var spots = h.Catalog.Dungeons[Dungeon].Guardians.Where(g => g.Position == post).Select(g => ((float)g.X, (float)g.Y)).ToArray();
        return room.Monsters.Where(h.World.IsAlive)
            .Select(id => { h.World.TryGetInstance(id, out var monster); return monster; })
            .Where(m => m.MonsterId is not (9070000 or 8000001) && spots.Contains((m.X, m.Y))).ToArray();
    }

    private static async Task SlayAsync(Harness h, GameClient killer, params MonsterInstance[] monsters)
    {
        foreach (var monster in monsters)
        {
            h.World.Kill(monster.InstanceId, System.DateTime.MaxValue);
            await h.Guilds.OnMonsterKilledAsync(killer, monster, monster.InstanceId, default);
        }
    }

    private static string[] Notices(Harness h, GameClient client) => h.Frames[Info(client).CharacterHandle].Sent
        .Where(p => p.Length > 31 && p[30] == (byte)ChatType.Notice).Select(p => Encoding.ASCII.GetString(p.AsSpan(31)).TrimEnd('\0')).ToArray();

    [Test]
    public async Task Guardians_answer_to_the_side_that_does_not_hold_their_post()
    {
        var (h, defender, attacker, room) = await Siege();
        foreach (var post in new[] { 0, 1, 2, 3, 4 })
        {
            GuardiansOf(h, room, post).Should().HaveCount(2);
            foreach (var guardian in GuardiansOf(h, room, post))
            {
                h.Runtime.CanDamage(attacker, guardian.InstanceId).Should().BeTrue();
                h.Runtime.CanDamage(defender, guardian.InstanceId).Should().BeFalse("it stands on the holder's side");
            }
        }
    }

    [Test]
    public async Task The_core_stands_while_one_of_its_guardians_lives()
    {
        var (h, _, attacker, room) = await Siege();
        var core = Objective(h, room, true).InstanceId;
        var guardians = GuardiansOf(h, room, 0);
        h.Runtime.CanDamage(attacker, core).Should().BeFalse();
        await SlayAsync(h, attacker, guardians[0]);
        h.Runtime.CanDamage(attacker, core).Should().BeFalse();
        await SlayAsync(h, attacker, GuardiansOf(h, room, 1));
        h.Runtime.CanDamage(attacker, core).Should().BeFalse("a post's guardians do not protect it");
        await SlayAsync(h, attacker, guardians[1]);
        h.Runtime.CanDamage(attacker, core).Should().BeTrue();
    }

    [Test]
    public async Task A_protected_target_of_a_siege_is_not_an_enemy()
    {
        var (h, defender, attacker, room) = await Siege();
        var combat = new CombatService(h.World, A.Fake<IMonsterSpawnService>(), A.Fake<ILevelingService>(),
            A.Fake<IGroundItemService>(), A.Fake<Navislamia.Game.Services.Rates.IRateService>(), A.Fake<IStatService>(),
            A.Fake<IStateCatalog>(), A.Fake<Navislamia.Game.Services.Party.IPartyService>(), runTicks: false, guilds: h.Runtime);
        Info(attacker).CharacterHp = Info(defender).CharacterHp = 100;

        ushort[] Refused(GameClient player, MonsterInstance target)
        {
            const uint handle = 0x40000009;
            Info(player).SpawnedMonsters.Clear();
            Info(player).SpawnedMonsters[target.InstanceId] = handle;
            var wire = h.Frames[Info(player).CharacterHandle];
            wire.Sent.Clear();
            combat.StartAttack(player, handle);
            combat.StopAttack(player);
            return wire.Sent.Where(p => System.BitConverter.ToUInt16(p, 4) == 102).Select(p => (ushort)System.BitConverter.ToInt32(p, 15)).ToArray();
        }

        var refusal = new[] { (ushort)ResultCode.NotActable };
        var core = Objective(h, room, true);
        Refused(attacker, core).Should().Equal(refusal);
        Refused(attacker, Objective(h, room, false)).Should().Equal(refusal);
        Refused(defender, core).Should().Equal(refusal);
        Refused(defender, GuardiansOf(h, room, 1)[0]).Should().Equal(refusal);
        Refused(attacker, GuardiansOf(h, room, 1)[0]).Should().BeEmpty();
        combat.IsUntouchable(new Navislamia.Game.Services.Combat.CombatActor(attacker, MonsterId: core.InstanceId)).Should().BeTrue("no harmful spell either");

        await SlayAsync(h, attacker, GuardiansOf(h, room, 0));
        Refused(attacker, core).Should().BeEmpty();
    }

    [Test]
    public async Task A_post_changes_hands_with_its_guardians_and_is_announced_to_the_whole_siege()
    {
        var (h, defender, attacker, room) = await Siege();
        h.Runtime.CanTakePost(Info(attacker), Dungeon, 1).Should().BeTrue();
        h.Runtime.CanTakePost(Info(defender), Dungeon, 1).Should().BeFalse("its side holds it");
        h.Runtime.CanTakePost(Info(attacker), Dungeon, 9).Should().BeFalse("no such post");
        h.Runtime.CanTakePost(Info(attacker), 130600, 1).Should().BeFalse("another dungeon's");
        await SlayAsync(h, attacker, GuardiansOf(h, room, 1));

        (await h.Guilds.TakeTacticalPositionAsync(attacker, Dungeon, 1)).Should().Be(ResultCode.Success);
        (await h.Guilds.TakeTacticalPositionAsync(attacker, Dungeon, 1)).Should().Be(ResultCode.NotActable, "it is taken already");

        foreach (var side in new[] { attacker, defender })
            Notices(h, side).Should().ContainSingle().Which.Should().Be("@692\v#@guild_name@#\vAttacker\v#@prop_name@#\v@170130051");
        var relief = GuardiansOf(h, room, 1);
        A.CallTo(() => h.Spawns.Sync(attacker)).MustHaveHappened();
        relief.Should().HaveCount(2);
        h.Runtime.CanDamage(attacker, relief[0].InstanceId).Should().BeFalse();
        h.Runtime.CanDamage(defender, relief[0].InstanceId).Should().BeTrue();

        (await h.Guilds.TakeTacticalPositionAsync(defender, Dungeon, 1)).Should().Be(ResultCode.Success, "the other side wins it back");
    }

    [Test]
    public async Task The_post_prop_asks_the_siege_before_the_cast_starts()
    {
        var (h, defender, attacker, _) = await Siege();
        var options = new Navislamia.Configuration.Options.FieldPropOptions();
        options.Templates.Add(new Navislamia.Configuration.Options.FieldPropTemplateOptions
        {
            Id = 130051, ActivateSkillId = 6905, CastingTime = 1500, Script = "casting_tactical_position( 130000, 1 )",
            Activations = { new() { Condition = FieldPropUse.ConditionTakeablePost, Value1 = 1, Value2 = Dungeon } }
        });
        options.Spawns.Add(new Navislamia.Configuration.Options.FieldPropSpawnOptions { PropId = 130051 });
        var props = new FieldPropCatalog(Microsoft.Extensions.Options.Options.Create(options));
        props.TryGetTemplate(130051, out var template).Should().BeTrue();
        var use = new FieldPropUse(new FieldPropStates(props, () => 0), props, A.Fake<ICharacterService>(), guilds: h.Runtime);

        use.NeedsConditions(template).Should().BeTrue();
        (await use.CheckConditionsAsync(attacker, template)).Should().BeTrue();
        (await use.CheckConditionsAsync(defender, template)).Should().BeFalse("its side holds the post");
        var withoutSieges = new FieldPropUse(new FieldPropStates(props, () => 0), props, A.Fake<ICharacterService>());
        (await withoutSieges.CheckConditionsAsync(attacker, template)).Should().BeFalse();
    }

    [Test]
    public async Task Only_a_living_player_of_the_running_siege_takes_a_post()
    {
        var (h, _, attacker, _) = await Siege();
        var stranger = await h.Player(3);
        Info(stranger).Layer = 1; Info(stranger).X = Info(attacker).X; Info(stranger).Y = Info(attacker).Y;
        (await h.Guilds.TakeTacticalPositionAsync(stranger, Dungeon, 1)).Should().Be(ResultCode.NotActable);
        Info(attacker).CharacterHp = 0;
        (await h.Guilds.TakeTacticalPositionAsync(attacker, Dungeon, 1)).Should().Be(ResultCode.NotActable);
        Info(attacker).CharacterHp = 100; Info(attacker).Layer = 0;
        (await h.Guilds.TakeTacticalPositionAsync(attacker, Dungeon, 1)).Should().Be(ResultCode.NotActable, "the open world's posts are nobody's");
        Info(attacker).Layer = 1; h.Time.Now = h.Time.Now.AddDays(1);
        (await h.Guilds.TakeTacticalPositionAsync(attacker, Dungeon, 1)).Should().Be(ResultCode.NotActable, "the siege is over");
    }

    [Test]
    public async Task The_fall_of_the_core_sends_both_sides_to_their_new_start_and_heals_the_connector()
    {
        var (h, defender, attacker, room) = await Siege();
        var dungeon = h.Catalog.Dungeons[Dungeon];
        var connector = Objective(h, room, false).InstanceId;
        var full = h.World.GetHp(connector);
        h.World.ApplyDamage(connector, 40, attacker);
        h.World.GetHp(connector).Should().BeLessThan(full);
        await SlayAsync(h, attacker, GuardiansOf(h, room, 0));
        await SlayAsync(h, attacker, Objective(h, room, true));

        (Info(attacker).X, Info(attacker).Y, Info(attacker).Layer).Should().Be((dungeon.DefenceX, dungeon.DefenceY, (byte)1));
        (Info(defender).X, Info(defender).Y, Info(defender).Layer).Should().Be((dungeon.SiegeX, dungeon.SiegeY, (byte)1));
        h.World.GetHp(connector).Should().Be(full);
        Notices(h, defender).Should().Contain("@694\v#@guild_name@#\vAttacker\v#@prop_name@#\v@9100000");
        var guardians = GuardiansOf(h, room, 0);
        guardians.Should().HaveCount(2);
        h.Runtime.CanDamage(defender, guardians[0].InstanceId).Should().BeTrue();
        h.Runtime.CanDamage(defender, Objective(h, room, true).InstanceId).Should().BeFalse("its new guardians protect it");
    }

    [Test]
    public async Task The_fallen_come_back_at_their_start_or_the_nearest_post_they_hold()
    {
        var (h, defender, attacker, room) = await Siege();
        var dungeon = h.Catalog.Dungeons[Dungeon];
        var post = dungeon.Posts.Single(p => p.Id == 1);
        void Fall(GameClient client, float x, float y) { Info(client).X = x; Info(client).Y = y; }

        Fall(attacker, post.X, post.Y);
        h.Runtime.RespawnPoint(Info(attacker)).Should().Be((dungeon.SiegeX, dungeon.SiegeY));
        Fall(defender, post.X + 10, post.Y);
        h.Runtime.RespawnPoint(Info(defender)).Should().Be((post.X, post.Y));
        await SlayAsync(h, attacker, GuardiansOf(h, room, 1));
        await h.Guilds.TakeTacticalPositionAsync(attacker, Dungeon, 1);
        h.Runtime.RespawnPoint(Info(attacker)).Should().Be((post.X, post.Y));
        h.Runtime.RespawnPoint(Info(defender)).Should().NotBe((post.X, post.Y));
        Fall(defender, dungeon.CoreX, dungeon.CoreY);
        h.Runtime.RespawnPoint(Info(defender)).Should().Be((dungeon.DefenceX, dungeon.DefenceY));

        h.Dungeons().TryGetRespawn(attacker, out var x, out var y, out var layer).Should().BeTrue();
        layer.Should().Be(1);
        x.Should().BeInRange(post.X - 48, post.X + 48); y.Should().BeInRange(post.Y - 48, post.Y + 48);
        Info(attacker).Layer = 0;
        h.Dungeons().TryGetRespawn(attacker, out _, out _, out _).Should().BeFalse();
        h.Runtime.RespawnPoint(Info(attacker)).Should().BeNull();
    }

    [Test]
    public async Task Resurrection_keeps_the_fallen_in_the_siege_and_sends_everyone_else_home()
    {
        var (h, _, attacker, _) = await Siege();
        var dungeon = h.Catalog.Dungeons[Dungeon];
        A.CallTo(() => h.Stats.Compute(A<ConnectionInfo>._)).Returns(new CharacterStatResult(
            new Navislamia.Game.Services.Stats.StatBlock { MaxHp = 500, MaxMp = 200 }, new Navislamia.Game.Services.Stats.StatBlock()));
        var service = new ResurrectionService(h.Warps, h.Stats, A.Fake<IStateCatalog>(), A.Fake<ISkillCastService>(),
            A.Fake<ICharacterService>(), A.Fake<IResurrectionItemCatalog>(), dungeons: h.Dungeons());
        var info = Info(attacker);
        (info.RespawnX, info.RespawnY, info.RespawnLayer) = (7000, 7000, 0);
        void Revive() { info.CharacterHp = 0; service.Resurrect(attacker, new GameActionPackets.ResurrectionRequest(info.CharacterHandle, ResurrectionType.UseNone)); }

        info.X = dungeon.SiegeX + 400; Revive();
        info.CharacterHp.Should().Be(500);
        info.Layer.Should().Be(1);
        info.X.Should().BeInRange(dungeon.SiegeX - 48, dungeon.SiegeX + 48);

        info.X = dungeon.SiegeX + 400; h.Time.Now = h.Time.Now.AddDays(1); Revive();
        A.CallTo(() => h.Warps.Warp(attacker, 7000, 7000)).MustHaveHappenedOnceExactly();
        info.Layer.Should().Be(0);
    }

    [Test]
    public async Task A_player_fallen_in_a_raid_comes_back_at_its_start()
    {
        var h = new Harness(); var leader = await h.Player(1); await h.SeedGuild(leader, "One");
        await h.Guilds.ExecuteCommandAsync(leader, "/graid 130000"); await h.Guilds.ExecuteCommandAsync(leader, "/rpcreate Raid");
        var dungeons = h.Dungeons();
        dungeons.TryGetRespawn(leader, out _, out _, out _).Should().BeFalse();
        await dungeons.ExecuteAsync(leader, Navislamia.Game.Services.Props.PropScript.Parse("begin_dungeon_raid(130000)"));
        Info(leader).X += 500;
        dungeons.TryGetRespawn(leader, out var x, out var y, out var layer).Should().BeTrue();
        (x, y, layer).Should().Be((h.Catalog.Dungeons[Dungeon].X, h.Catalog.Dungeons[Dungeon].Y, Info(leader).Layer));
    }

    [Test]
    public void Every_siege_dungeon_has_its_posts_and_its_guardians()
    {
        foreach (var dungeon in new Harness().Catalog.Dungeons.Values.Where(d => d.Kind == 0 && d.Core != 0))
        {
            dungeon.Posts.Should().NotBeEmpty();
            dungeon.Posts.Select(p => p.Id).Should().OnlyHaveUniqueItems();
            dungeon.CoreName.Should().BeGreaterThan(0);
            dungeon.Guardians.Where(g => !g.Environmental).Select(g => g.Position).Distinct().Should()
                .BeEquivalentTo(dungeon.Posts.Select(p => p.Id).Append(0));
            dungeon.Guardians.Should().OnlyContain(g => g.X / 16128 == dungeon.CellX && g.Y / 16128 == dungeon.CellY);
        }
    }

    // ---- the stone of a dungeon ----

    private static (string Title, string Text, string Menu) Stone(Harness h, GameClient client)
    {
        var page = h.Frames[Info(client).CharacterHandle].Sent.Last(p => p[4] == 0xB8 && p[5] == 0x0B);
        System.BitConverter.ToInt32(page, 7).Should().Be(1, "TYPE_DUNGEON_STONE");
        int title = System.BitConverter.ToUInt16(page, 15), text = System.BitConverter.ToUInt16(page, 17), menu = System.BitConverter.ToUInt16(page, 19);
        string Read(int offset, int length) => Encoding.ASCII.GetString(page, offset, length);
        return (Read(21, title), Read(21 + title, text), Read(21 + title + text, menu));
    }

    [Test]
    public async Task The_stone_registers_a_raid_then_offers_to_cancel_it()
    {
        var h = new Harness(); var leader = await h.Player(1); await h.SeedGuild(leader, "One");
        await h.Guilds.ShowDungeonStoneAsync(leader, 900, Dungeon);
        Stone(h, leader).Title.Should().Be("130000|0|1|1|");
        Stone(h, leader).Menu.Should().Contain("request_dungeon_raid( 130000 )").And.NotContain("request_dungeon_raid( 0 )");
        Info(leader).NpcDialogTriggers.Should().Equal("request_dungeon_raid( 130000 )");

        await h.Guilds.RequestDungeonRaidAsync(leader, Dungeon);
        await h.Guilds.ShowDungeonStoneAsync(leader, 900, Dungeon);
        Stone(h, leader).Should().Match<(string Title, string Text, string Menu)>(s => s.Title == "130000|1|1|1|"
            && s.Text == "One|P1|0|1|0|" && s.Menu.Contains("request_dungeon_raid( 0 )") && !s.Menu.Contains("request_dungeon_raid( 130000 )"));

        await h.Guilds.RequestDungeonRaidAsync(leader, 0);
        await using var db = h.Db();
        (await db.GuildRaids.CountAsync()).Should().Be(0); (await db.Guilds.SingleAsync()).DungeonId.Should().BeNull();
    }

    [Test]
    public async Task Cancelling_with_an_attack_team_asks_first_then_disbands_it()
    {
        var h = new Harness(); var leader = await h.Player(1); await h.SeedGuild(leader, "One");
        await h.Guilds.RequestDungeonRaidAsync(leader, Dungeon);
        await h.Guilds.ExecuteCommandAsync(leader, "/rpcreate Raid");
        await h.Guilds.RequestDungeonRaidAsync(leader, 0);
        Info(leader).ScriptWindowTrigger.Should().Be("cancel_dungeon_raid(0)");
        Info(leader).PartyId.Should().NotBeNull();
        await h.Guilds.CancelDungeonRaidAsync(leader);
        Info(leader).PartyId.Should().BeNull();
        RaidLines(h, leader).Should().Contain("RAID_CANCEL|");
        await using var db = h.Db(); (await db.GuildRaids.CountAsync()).Should().Be(0);
    }

    [Test]
    public async Task A_raid_under_way_is_not_cancelled()
    {
        var h = new Harness(); var leader = await h.Player(1); await h.SeedGuild(leader, "One");
        await h.Guilds.RequestDungeonRaidAsync(leader, Dungeon);
        await h.Guilds.ExecuteCommandAsync(leader, "/rpcreate Raid");
        await h.Dungeons().ExecuteAsync(leader, Navislamia.Game.Services.Props.PropScript.Parse("begin_dungeon_raid(130000)"));
        await h.Guilds.CancelDungeonRaidAsync(leader);
        Notices(h, leader).Should().Contain("@641");
        Info(leader).PartyId.Should().NotBeNull();
    }

    [Test]
    public async Task The_stone_offers_nothing_to_a_low_level_a_member_or_a_guildless_player()
    {
        var h = new Harness(); var leader = await h.Player(1); await h.SeedGuild(leader, "One");
        var member = await h.Player(2); await h.Join(leader, member); var alone = await h.Player(3);
        Info(leader).CharacterLevel = 49;
        foreach (var client in new[] { leader, member, alone })
        {
            await h.Guilds.ShowDungeonStoneAsync(client, 900, Dungeon);
            Info(client).NpcDialogTriggers.Should().BeEmpty();
        }

        await h.Guilds.RequestDungeonRaidAsync(leader, Dungeon);
        Notices(h, leader).Should().Contain("@636", "a forged request is judged like the button");
        await using var db = h.Db(); (await db.GuildRaids.CountAsync()).Should().Be(0);
    }

    [Test]
    public async Task The_stone_tells_the_owner_and_the_state_of_the_week()
    {
        var (h, defender, _, _) = await Siege();
        await h.Guilds.ShowDungeonStoneAsync(defender, 900, Dungeon);
        Stone(h, defender).Title.Should().Be("130000|1|1|3|Defender|P1|0|1|0|");
        h.Time.Now = System.DateTimeOffset.Parse("2026-10-03T20:00:01Z"); await h.Guilds.TickAsync();
        await h.Guilds.ShowDungeonStoneAsync(defender, 900, Dungeon);
        Stone(h, defender).Title.Should().StartWith("130000|").And.Contain("|4|Defender|");
        await h.Guilds.ShowDungeonStoneAsync(defender, 900, 4);
        Stone(h, defender).Title.Should().StartWith("130000|", "an unknown dungeon has no stone");
    }
}
