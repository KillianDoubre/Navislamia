using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using FakeItEasy;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Navislamia.Configuration.Options;
using Navislamia.Game.DataAccess.Entities.Arcadia;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Buffs;
using Navislamia.Game.Services.Creatures;
using Navislamia.Game.Services.GmCommands;
using Navislamia.Game.Services.Interfaces;
using Navislamia.Game.Services.Jobs;
using Navislamia.Game.Services.Props;
using Navislamia.Game.Services.Rates;
using Navislamia.Game.Services.Stats;
using NUnit.Framework;

namespace Tests.Game;

[TestFixture]
public class PetAndSkillResetCommandTests
{
    [TestCase(new[] { "50" }, true, 50, 1)]
    [TestCase(new[] { "60", "2" }, true, 60, 2)]
    [TestCase(new[] { "170", "6" }, true, 170, 6)]
    [TestCase(new[] { "1" }, false, 0, 1)]
    [TestCase(new[] { "171" }, false, 0, 1)]
    [TestCase(new[] { "50", "0" }, false, 50, 0)]
    [TestCase(new[] { "50", "7" }, false, 50, 7)]
    [TestCase(new string[0], false, 0, 1)]
    public void TryParsePetLevel_ValidatesLevelAndOptionalSlot(string[] args, bool ok, int expectedLevel, int expectedSlot)
    {
        GmCommandRules.TryParsePetLevel(args, out var level, out var slot).Should().Be(ok);
        if (ok)
        {
            level.Should().Be(expectedLevel);
            slot.Should().Be(expectedSlot);
        }
    }

    [TestCase(new string[0], true, 1)]
    [TestCase(new[] { "1" }, true, 1)]
    [TestCase(new[] { "6" }, true, 6)]
    [TestCase(new[] { "0" }, false, 0)]
    [TestCase(new[] { "7" }, false, 7)]
    [TestCase(new[] { "1", "2" }, false, 1)]
    public void TryParsePetSlot_DefaultsToSlotOne(string[] args, bool ok, int expectedSlot)
    {
        GmCommandRules.TryParsePetSlot(args, out var slot).Should().Be(ok);
        if (ok)
        {
            slot.Should().Be(expectedSlot);
        }
    }

    [Test]
    public void JpAfterSkillReset_MatchesOfficialOverbreedAndEnhanceFormula()
    {
        SummonProgression.JpAfterSkillReset(form: 1, maxReachedLevel: 50, new[] { 0, 0 }).Should().Be(50);
        SummonProgression.JpAfterSkillReset(form: 1, maxReachedLevel: 60, new[] { 0, 0 }).Should().Be(70, "OB +10");
        SummonProgression.JpAfterSkillReset(form: 2, maxReachedLevel: 115, new[] { 60, 0 }).Should().Be(140, "115 + 10 + 15");
        SummonProgression.JpAfterSkillReset(form: 3, maxReachedLevel: 150, new[] { 60, 115 }, enhanceJpAddition: 5)
            .Should().Be(180, "150 + 5 enhance + 10 + 15");
    }

    [Test]
    public async Task PetLevel_And_PetEvolve_And_PetResetSkills_WorkBySlotWithDefaultOne()
    {
        var (gm, service, creatures, characters, connection, info, card1, card2) = BuildHarness();
        A.CallTo(() => characters.ResetSummonSkillsAsync("Ana", card1.SummonId, A<int>._)).Returns(true);

        // /petlevel without slot defaults to slot 1.
        await service.HandleAsync(gm, "/petlevel 50", Array.Empty<GameClient>());
        card1.Level.Should().Be(50);
        card2.Level.Should().Be(1);
        Replies(connection).Last().Should().Contain("Slot 1 (Pantera): level 50");

        // /petlevel above stage-1 cap (60) explains evolution is needed.
        await service.HandleAsync(gm, "/petlevel 65", Array.Empty<GameClient>());
        card1.Level.Should().Be(50);
        Replies(connection).Last().Should().Contain("caps at level 60").And.Contain("/petevolve 1");

        // /petevolve on slot 2 (level 1) refuses with required level hint.
        await service.HandleAsync(gm, "/petevolve 2", Array.Empty<GameClient>());
        Replies(connection).Last().Should().Contain("Slot 2 (Pixie) needs at least level 50");

        // Summon slot 1 into the world, then /petevolve (default slot 1) auto-unsummons and evolves to stage 2!
        creatures.Summon(gm, card1.Handle).Should().BeTrue();
        creatures.IsOut(info, card1).Should().BeTrue();
        await service.HandleAsync(gm, "/petevolve", Array.Empty<GameClient>());
        creatures.IsOut(info, card1).Should().BeFalse("auto-unsummoned before evolving");
        card1.SummonCode.Should().Be(2102);
        Replies(connection).Last().Should().Contain("Slot 1 (Pantera) evolved to stage 2 (level 50)");

        // Stage 2 can now reach 115; test explicit slot 2 leveling as well.
        await service.HandleAsync(gm, "/petlevel 25 2", Array.Empty<GameClient>());
        card2.Level.Should().Be(25);
        Replies(connection).Last().Should().Contain("Slot 2 (Pixie): level 25");

        // Empty slot 3 reports cleanly.
        await service.HandleAsync(gm, "/petlevel 10 3", Array.Empty<GameClient>());
        Replies(connection).Last().Should().Be("Formation slot 3 has no creature.");

        // Learn skills on slot 1, then /petresetskills (default slot 1) wipes them and sends refresh skill list.
        card1.Skills[30001] = 5;
        card1.Skills[30002] = 3;
        card1.Jp = 2;
        connection.Sent.Clear();
        await service.HandleAsync(gm, "/petresetskills", Array.Empty<GameClient>());
        card1.Skills.Should().BeEmpty();
        card1.Jp.Should().Be(50);
        Replies(connection).Last().Should().Contain("Slot 1 (Pantera): 2 skill(s) reset (JP: 50)");
        connection.Sent.Any(p =>
            BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(4, 2)) == (ushort)GamePackets.TM_SC_SKILL_LIST
            && BinaryPrimitives.ReadUInt32LittleEndian(p.AsSpan(7, 4)) == card1.SummonHandle
            && p[13] == 1).Should().BeTrue("refresh flag clears the client creature skill tree");
    }

    [Test]
    public async Task ResetSkills_ClearsAllPlayerSkillsAndKeepsJobAndJobLevel()
    {
        var characters = A.Fake<ICharacterService>();
        A.CallTo(() => characters.ApplySkillResetAsync("Ana", A<SkillResetWrite>._))
            .Returns(new SkillResetCommit(true));
        var stats = A.Fake<IStatService>();
        A.CallTo(() => stats.Compute(A<ConnectionInfo>._))
            .Returns(new CharacterStatResult(new StatBlock { MaxHp = 1000, MaxMp = 500 }, new StatBlock()));
        var skills = new SkillCatalog(new SkillCatalogOptions
        {
            Jobs =
            {
                new JobSkillCatalog
                {
                    JobId = 100,
                    Skills =
                    {
                        new LearnableSkill
                        {
                            SkillId = 1011,
                            Rules = { new SkillUnlockRule { MinSkillLevel = 1, MaxSkillLevel = 5 } },
                            JpCosts = { 10, 20, 30, 40, 50 }
                        }
                    }
                },
                new JobSkillCatalog
                {
                    JobId = 101,
                    Skills =
                    {
                        new LearnableSkill
                        {
                            SkillId = 1012,
                            Rules = { new SkillUnlockRule { MinSkillLevel = 1, MaxSkillLevel = 5 } },
                            JpCosts = { 100, 200, 300, 400, 500 }
                        }
                    }
                }
            }
        });
        var jobChange = new JobChangeService(characters, stats, A.Fake<IWarpService>(), skills: skills);
        var (gm, service, _, _, connection, info, _, _) = BuildHarness(jobChange: jobChange, skillCatalog: skills);
        info.CharacterRace = 3;
        info.CharacterJob = 101;
        info.CharacterJobLevel = 40;
        info.CharacterJp = 5;
        info.CharacterTalentPoint = 2;
        info.PreviousJobs = info.PreviousJobs.Append((100, 10)).ToArray();
        info.LearnedSkills[1011] = 2;
        info.LearnedSkills[1012] = 1;

        await service.HandleAsync(gm, "/resetskills", Array.Empty<GameClient>());

        info.LearnedSkills.Should().BeEmpty();
        info.CharacterJob.Should().Be(101, "current job stays intact");
        info.CharacterJobLevel.Should().Be(40, "current job level stays intact");
        info.PreviousJobs.Should().ContainSingle().Which.Should().Be((100, 10));
        info.CharacterJp.Should().Be(5 + 30 + 100);
        Replies(connection).Last().Should().Contain("Skills reset. JP: 135, TP: 2.");
        connection.Sent.Any(p =>
            BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(4, 2)) == (ushort)GamePackets.TM_SC_SKILL_LIST
            && BinaryPrimitives.ReadUInt32LittleEndian(p.AsSpan(7, 4)) == info.CharacterHandle
            && p[13] == 1).Should().BeTrue("refresh flag clears the client player skill list");

        // Running again with no skills reports cleanly.
        await service.HandleAsync(gm, "/resetskills", Array.Empty<GameClient>());
        Replies(connection).Last().Should().Be("No learned skills to reset.");
    }

    [Test]
    public async Task Revive_Self_OtherPlayerByName_And_PetBySlot()
    {
        var resurrection = A.Fake<IResurrectionService>();
        var (gm, service, _, _, gmConnection, gmInfo, card1, card2) = BuildHarness(resurrection: resurrection);
        gmInfo.CharacterPermission = StaffRoles.GameMaster;

        var otherConnection = new StorageTestHarness.FrameConnection(Array.Empty<byte>());
        var other = StorageTestHarness.NewGameClient(otherConnection);
        var otherInfo = StorageTestHarness.Session(other);
        otherInfo.CharacterHandle = 0x80000002;
        otherInfo.CharacterName = "Bob";
        otherInfo.CharacterPermission = 0;
        otherInfo.CharacterHp = 0;

        // Already alive self.
        await service.HandleAsync(gm, "/revive", new[] { gm, other });
        Replies(gmConnection).Last().Should().Be("You are already alive.");
        A.CallTo(() => resurrection.Rebirth(gm)).MustNotHaveHappened();

        // Dead self.
        gmInfo.CharacterHp = 0;
        await service.HandleAsync(gm, "/revive", new[] { gm, other });
        A.CallTo(() => resurrection.Rebirth(gm)).MustHaveHappenedOnceExactly();
        Replies(gmConnection).Last().Should().Be("Revived.");

        // Dead other player by name (case-insensitive).
        await service.HandleAsync(gm, "/revive bob", new[] { gm, other });
        A.CallTo(() => resurrection.Rebirth(other)).MustHaveHappenedOnceExactly();
        Replies(gmConnection).Last().Should().Be("Revived Bob.");
        Replies(otherConnection).Last().Should().Be("You have been revived.");

        // Unknown player.
        await service.HandleAsync(gm, "/revive Ghost", new[] { gm, other });
        Replies(gmConnection).Last().Should().Be("Player not found.");

        // Dead pet in slot 1 (default) and slot 2 (explicit).
        card1.Hp = 0;
        card1.HpKnown = true;
        await service.HandleAsync(gm, "/petrevive", Array.Empty<GameClient>());
        card1.Hp.Should().BeGreaterThan(0);
        card1.IsDead.Should().BeFalse();
        Replies(gmConnection).Last().Should().Contain("Slot 1 (Pantera) revived");

        // Alive pet refuses cleanly.
        await service.HandleAsync(gm, "/petrevive 1", Array.Empty<GameClient>());
        Replies(gmConnection).Last().Should().Be("Slot 1 (Pantera) is already alive.");

        card2.Hp = 0;
        card2.HpKnown = true;
        await service.HandleAsync(gm, "/petrevive 2", Array.Empty<GameClient>());
        card2.Hp.Should().BeGreaterThan(0);
        Replies(gmConnection).Last().Should().Contain("Slot 2 (Pixie) revived");

        // Empty slot 3.
        await service.HandleAsync(gm, "/petrevive 3", Array.Empty<GameClient>());
        Replies(gmConnection).Last().Should().Be("Formation slot 3 has no creature.");
    }

    [Test]
    public async Task ResetCd_ClearsPlayerSkills_PetSkills_And_ItemCooldowns_And_NotifiesClient()
    {
        var buffCatalog = A.Fake<IBuffCatalog>();
        var monsters = new MonsterWorldState(A.Fake<IMonsterResourceRepository>(), Options.Create(new MonsterSpawnOptions()));
        var skillCast = new SkillCastService(buffCatalog, A.Fake<IStatService>(), A.Fake<IStateCatalog>(),
            monsters, A.Fake<ICombatService>(), A.Fake<IFieldPropCatalog>(), A.Fake<IWarpService>(), runTicks: false);

        var (gm, service, _, _, connection, info, card1, card2) = BuildHarness(skillCast: skillCast);
        info.CharacterPermission = StaffRoles.GameMaster;

        var now = ServerClock.Now;
        info.LearnedSkills[1001] = 5;
        info.LearnedSkills[1002] = 3;
        info.SkillCooldowns[1001] = unchecked(now + 6000);
        info.SkillCooldowns[1002] = unchecked(now + 12000);

        card1.Skills[30001] = 4;
        card1.SkillCooldowns[30001] = unchecked(now + 8000);
        card1.SkillCooldownDurations[30001] = 8000;
        card1.CommonSkillReady = unchecked(now + 200);

        card2.Skills[30002] = 2;
        card2.SkillCooldowns[30002] = unchecked(now + 5000);
        card2.SkillCooldownDurations[30002] = 5000;

        info.ItemCooldowns[-1] = unchecked(now + 3000);
        info.ItemCooldowns[-5] = unchecked(now + 9000);
        info.NextInventoryArrangeAt = DateTime.UtcNow.AddSeconds(30);

        // Extra argument prints usage without touching cooldowns.
        connection.Sent.Clear();
        await service.HandleAsync(gm, "/resetcd someone", Array.Empty<GameClient>());
        Replies(connection).Last().Should().Be("Usage: /resetcd");
        info.SkillCooldowns.Should().HaveCount(2);

        // /resetcd clears player, pet and item cooldowns and sends 403 + 217 packets.
        connection.Sent.Clear();
        await service.HandleAsync(gm, "/resetcd", Array.Empty<GameClient>());

        info.SkillCooldowns.Should().BeEmpty();
        card1.SkillCooldowns.Should().BeEmpty();
        card1.SkillCooldownDurations.Should().BeEmpty();
        card1.CommonSkillReady.Should().Be(0u);
        card2.SkillCooldowns.Should().BeEmpty();
        info.ItemCooldowns.Should().BeEmpty();
        info.NextInventoryArrangeAt.Should().Be(default);

        var skillLists = connection.Sent
            .Where(p => BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(4, 2)) == (ushort)GamePackets.TM_SC_SKILL_LIST)
            .ToList();
        skillLists.Should().HaveCount(3, "player + two pets");
        foreach (var packet in skillLists)
        {
            var count = BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(11, 2));
            count.Should().BeGreaterThan(0);
            for (var i = 0; i < count; i++)
            {
                var remain = BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(14 + i * 14 + 10, 4));
                remain.Should().Be(0u);
            }
        }

        var itemCoolTime = connection.Sent.Single(
            p => BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(4, 2)) == (ushort)GamePackets.TM_SC_ITEM_COOL_TIME);
        itemCoolTime.Length.Should().Be(7 + 40 * 4);
        for (var group = 0; group < 40; group++)
        {
            BinaryPrimitives.ReadUInt32LittleEndian(itemCoolTime.AsSpan(7 + group * 4, 4)).Should().Be(0u);
        }

        Replies(connection).Last().Should().Be("Cooldowns reset (2 skill(s), 2 pet skill(s), 2 item group(s)).");
    }

    private static (GameClient Client, GmCommandService Service, CreatureService Creatures, ICharacterService Characters,
        StorageTestHarness.FrameConnection Connection, ConnectionInfo Info, CreatureCard Card1, CreatureCard Card2)
        BuildHarness(IJobChangeService? jobChange = null, SkillCatalog? skillCatalog = null,
            IResurrectionService? resurrection = null, ISkillCastService? skillCast = null,
            IItemMatchCatalog? itemMatch = null)
    {
        var characters = A.Fake<ICharacterService>();
        var combat = A.Fake<ICombatService>();
        var players = A.Fake<IPlayerVisibilityService>();
        A.CallTo(() => players.Registry).Returns(new PlayerRegistry());
        A.CallTo(() => players.Observers(A<GameClient>._)).Returns(Array.Empty<GameClient>());
        var monsterRepo = A.Fake<IMonsterResourceRepository>();
        A.CallTo(() => monsterRepo.GetAll()).Returns(Array.Empty<MonsterResourceEntity>());
        var monsters = new MonsterWorldState(monsterRepo, Options.Create(new MonsterSpawnOptions()));

        var summonExp = Enumerable.Range(1, 170).Select(lvl => (long)lvl * lvl * 100L).ToList();
        var creatureCatalog = new CreatureCatalog(Options.Create(new CreatureCatalogOptions
        {
            Summons =
            {
                new SummonResourceOptions
                {
                    Id = 2101, Form = 1, EvolveTarget = 2102, CardId = 540014, StatId = 2101, RunSpeed = 100,
                    AttackRange = 0.2f, Size = 2.4f, Scale = 1f, Stats = new float[] { 14, 7, 16, 5, 10, 8, 10 }
                },
                new SummonResourceOptions
                {
                    Id = 2102, Form = 2, EvolveTarget = 2103, CardId = 540014, StatId = 2102, RunSpeed = 100,
                    AttackRange = 0.2f, Size = 2.4f, Scale = 1f, Stats = new float[] { 24, 17, 26, 15, 20, 18, 20 }
                },
                new SummonResourceOptions
                {
                    Id = 2103, Form = 3, EvolveTarget = 0, CardId = 540014, StatId = 2103, RunSpeed = 100,
                    AttackRange = 0.2f, Size = 2.4f, Scale = 1f, Stats = new float[] { 34, 27, 36, 25, 30, 28, 30 }
                }
            },
            SummonExp = summonExp
        }));

        var creatures = new CreatureService(creatureCatalog, characters, monsters, combat,
            new SummonWorldService(players), players, runTicks: false);

        var connection = new StorageTestHarness.FrameConnection(Array.Empty<byte>());
        var client = StorageTestHarness.NewGameClient(connection);
        var info = StorageTestHarness.Session(client);
        info.CharacterHandle = 0x80000001;
        info.CharacterName = "Ana";
        info.CharacterPermission = StaffRoles.Admin;
        info.CharacterLevel = 150;
        info.CharacterHp = 1000;
        info.CharacterMaxHp = 1000;

        var card1 = new CreatureCard
        {
            ItemId = 60, Code = 540014, Amount = 1, Flag = CreatureRules.WithSummonFlag(ItemFlag.None),
            SummonId = 9, SummonCode = 2101, SummonName = "Pantera", Level = 1, MaxReachedLevel = 1,
            SummonHandle = 0x50000001, InfoSent = true
        };
        var card2 = new CreatureCard
        {
            ItemId = 61, Code = 540014, Amount = 1, Flag = CreatureRules.WithSummonFlag(ItemFlag.None),
            SummonId = 10, SummonCode = 2101, SummonName = "Pixie", Level = 1, MaxReachedLevel = 1,
            SummonHandle = 0x50000002, InfoSent = true
        };
        info.CreatureCards[60] = card1;
        info.CreatureCards[61] = card2;
        info.SummonSlots = new long[] { 60, 61, 0, 0, 0, 0 };

        var service = new GmCommandService(
            A.Fake<IWarpService>(), combat, A.Fake<ILevelingService>(), A.Fake<IStatService>(),
            characters, A.Fake<IItemSortCatalog>(), monsters, skillCatalog ?? new SkillCatalog(new SkillCatalogOptions()),
            skillCast ?? A.Fake<ISkillCastService>(), A.Fake<IStateCatalog>(), A.Fake<IRateService>(),
            creatures: creatures, resurrection: resurrection, jobChange: jobChange, itemMatch: itemMatch);

        return (client, service, creatures, characters, connection, info, card1, card2);
    }

    [Test]
    public async Task Skillcard_command_resolves_skill_id_and_card_code_with_requested_enhance()
    {
        var repo = A.Fake<IItemResourceRepository>();
        A.CallTo(() => repo.GetMatchFields()).Returns(new[]
        {
            new ItemMatchFields(5040035, ItemGroup.Skillcard, default, 1, ItemWearType.None, 4003),
            new ItemMatchFields(504003, ItemGroup.Skillcard, default, 1, ItemWearType.None, 4003),
            new ItemMatchFields(101001, ItemGroup.Weapon, default, 1, ItemWearType.Weapon, 0)
        });
        var itemMatch = new ItemMatchCatalog(repo);
        itemMatch.TryGetSkillCardForSkill(4003, out var canonical).Should().BeTrue();
        canonical.Should().Be(504003, "canonical base card (lowest id) is preferred over pre-enhanced copies");

        var (client, service, _, characters, connection, _, _, _) = BuildHarness(itemMatch: itemMatch);

        A.CallTo(() => characters.AddItemAsync("Ana", 504003, 1, null, 20u))
            .Returns(new ItemEntity { Id = 900, ItemResourceId = 504003, Amount = 1, Enhance = 20, Level = 1, WearInfo = ItemWearType.None, Idx = 1 });

        await service.HandleAsync(client, "/skillcard 4003 20", new[] { client });
        Replies(connection).Should().Contain(r => r.Contains("Skill card 504003 +20 added."));
        A.CallTo(() => characters.AddItemAsync("Ana", 504003, 1, null, 20u)).MustHaveHappenedOnceExactly();

        // Direct card code with default enhance (+1)
        A.CallTo(() => characters.AddItemAsync("Ana", 504003, 1, null, 1u))
            .Returns(new ItemEntity { Id = 901, ItemResourceId = 504003, Amount = 1, Enhance = 1, Level = 1, WearInfo = ItemWearType.None, Idx = 2 });
        await service.HandleAsync(client, "/skillcard 504003", new[] { client });
        Replies(connection).Should().Contain(r => r.Contains("Skill card 504003 +1 added."));

        // Non-skillcard item is refused
        await service.HandleAsync(client, "/skillcard 101001 5", new[] { client });
        Replies(connection).Should().Contain(r => r.Contains("Unknown skill card or skill id 101001."));
    }

    [Test]
    public void Telecaster_skill_unique_indexes_filter_soft_deleted_rows()
    {
        var options = new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<Navislamia.Game.DataAccess.Contexts.TelecasterContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        using var db = new Navislamia.Game.DataAccess.Contexts.TelecasterContext(options);

        var charSkillIdx = db.Model.FindEntityType(typeof(CharacterSkillEntity))!.GetIndexes()
            .Single(i => i.IsUnique);
        Microsoft.EntityFrameworkCore.RelationalIndexExtensions.GetFilter(charSkillIdx).Should().Be("\"DeletedOn\" IS NULL");

        var summonSkillIdx = db.Model.FindEntityType(typeof(SummonSkillEntity))!.GetIndexes()
            .Single(i => i.IsUnique);
        Microsoft.EntityFrameworkCore.RelationalIndexExtensions.GetFilter(summonSkillIdx).Should().Be("\"DeletedOn\" IS NULL");
    }

    private static List<string> Replies(StorageTestHarness.FrameConnection connection) =>
        connection.Sent
            .Where(packet => BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(4, 2)) == (ushort)GamePackets.TM_SC_CHAT)
            .Select(packet =>
            {
                var count = BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(28, 2));
                return Encoding.ASCII.GetString(packet, 31, count - 1);
            })
            .ToList();
}
