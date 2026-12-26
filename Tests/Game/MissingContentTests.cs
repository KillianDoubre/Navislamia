using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using FakeItEasy;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Navislamia.Configuration.Options;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Entities.Arcadia;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Buffs;
using Navislamia.Game.Services.GmCommands;
using Navislamia.Game.Services.Interfaces;
using Navislamia.Game.Services.Rates;
using Navislamia.Game.Services.Stats;

namespace Tests.Game;

[TestFixture]
public class MissingContentTests
{
    private static DbContextOptions<TelecasterContext> NewTelecasterDb(string name) =>
        new DbContextOptionsBuilder<TelecasterContext>().UseInMemoryDatabase(name).Options;

    [Test]
    [NeedsOfficialScripts]
    public void Master_trial_26_quests_are_embedded_and_cubric_74_quests_are_excluded()
    {
        var assembly = typeof(ClientLaterContent).Assembly;
        string ReadEmbedded(string logicalName)
        {
            using var stream = assembly.GetManifestResourceStream(logicalName)
                ?? throw new InvalidOperationException($"Missing embedded resource {logicalName}");
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }

        var scripts = ReadEmbedded("Navislamia.NpcDialogs.json") + "\n" + ReadEmbedded("Navislamia.EventAreaFunctions.json");

        var masterTrial26 = new[]
        {
            3281, 3282, 3283, 3284, 3292, 3294, 3295, 3298, 3299, 3300, 3303, 3310, 3313,
            3315, 3316, 3319, 3320, 3350, 3352, 3353, 3354, 3355, 3356, 3357, 3358, 3359
        };
        foreach (var questId in masterTrial26)
        {
            Regex.IsMatch(scripts, $@"\b{questId}\b").Should().BeTrue($"Master Trial quest {questId} must be cited by embedded Lua");
        }

        var cubric74 = new[] { 3601, 3603, 3606, 3608 };
        ClientLaterContent.Quests.Should().Contain(cubric74, "3601/3603/3606/3608 belong to Cubric 7.4 (3600-3609)");
    }

    [Test]
    public async Task Hunt_contract_901_widens_past_plus_minus_4_when_pool_starts_at_level_15()
    {
        var dbOptions = NewTelecasterDb(nameof(Hunt_contract_901_widens_past_plus_minus_4_when_pool_starts_at_level_15));
        await using (var seed = new TelecasterContext(dbOptions))
        {
            seed.Characters.Add(new CharacterEntity { Id = 1, AccountId = 1, CharacterName = "Hunter" });
            await seed.SaveChangesAsync();
        }

        // Exact shape of Epic 7.3 contracts 9411/9709 (limit_level=11, pool 402 starting at level 15).
        var quest9411 = new QuestResourceEntity
        {
            Id = 9411, Type = 901, LimitLevel = 11,
            LimitDeva = "1", LimitAsura = "1", LimitGaia = "1",
            LimitFighter = "1", LimitHunter = "1", LimitMagician = "1", LimitSummoner = "1",
            Value1 = 402, Value2 = 5, Value3 = 5, Value4 = 100,
            Value5 = 402, Value6 = 5, Value7 = 5, Value8 = 100,
            Value9 = 402, Value10 = 5, Value11 = 5, Value12 = 100
        };
        var unsolvable = new QuestResourceEntity
        {
            Id = 9999, Type = 901, LimitLevel = 11,
            LimitDeva = "1", LimitAsura = "1", LimitGaia = "1",
            LimitFighter = "1", LimitHunter = "1", LimitMagician = "1", LimitSummoner = "1",
            Value1 = 499, Value2 = 5, Value3 = 5, Value4 = 100,
            Value5 = 499, Value6 = 5, Value7 = 5, Value8 = 100,
            Value9 = 499, Value10 = 5, Value11 = 5, Value12 = 100
        };

        var catalogue = A.Fake<IQuestCatalogueRepository>();
        A.CallTo(() => catalogue.GetResources()).Returns(new[] { quest9411, unsolvable });
        A.CallTo(() => catalogue.GetLinks()).Returns(new[]
        {
            new QuestLinkResourceEntity { NpcId = 4024, QuestId = 9411, FlagStart = "1", FlagProgress = "1", FlagEnd = "1" },
            new QuestLinkResourceEntity { NpcId = 4024, QuestId = 9999, FlagStart = "1", FlagProgress = "1", FlagEnd = "1" }
        });
        A.CallTo(() => catalogue.GetJobs()).Returns(new[] { new JobResourceEntity { Id = 100, JobClass = 1, JobDepth = 0 } });
        A.CallTo(() => catalogue.GetRandomPools()).Returns(new[]
        {
            new RandomPoolResourceEntity { GroupId = 402, QuestTargetId = 15007, TargetLevel = 15 },
            new RandomPoolResourceEntity { GroupId = 402, QuestTargetId = 16006, TargetLevel = 16 },
            new RandomPoolResourceEntity { GroupId = 402, QuestTargetId = 17009, TargetLevel = 17 },
            new RandomPoolResourceEntity { GroupId = 402, QuestTargetId = 25009, TargetLevel = 25 },
            // Pool 499 only has 2 monsters within ±8 (plus 1 too far at level 30) -> must stay refused.
            new RandomPoolResourceEntity { GroupId = 499, QuestTargetId = 15007, TargetLevel = 15 },
            new RandomPoolResourceEntity { GroupId = 499, QuestTargetId = 16006, TargetLevel = 16 },
            new RandomPoolResourceEntity { GroupId = 499, QuestTargetId = 30001, TargetLevel = 30 }
        });

        using var service = new QuestService(A.Fake<ICharacterService>(), catalogue, dbOptions);
        var client = StorageTestHarness.NewGameClient(new StorageTestHarness.FrameConnection(Array.Empty<byte>()));
        var info = StorageTestHarness.Session(client);
        info.CharacterHandle = 1;
        info.CharacterName = "Hunter";
        info.CharacterLevel = 11;
        info.CharacterRace = 3;
        info.CharacterJob = 100;
        info.SpawnedNpcIdsByHandle[50] = 4024;
        info.NpcDialogHandle = 50;
        info.NpcQuestCode = 9411;

        var offers = await service.GetNpcOffersAsync(client, 4024);
        offers.Should().ContainSingle(o => o.Trigger.Contains("9411"));
        offers.Should().NotContain(o => o.Trigger.Contains("9999"));

        await service.StartQuestAsync(client, 4024, 9411, 0);
        await using var db = new TelecasterContext(dbOptions);
        var active = await db.CharacterQuests.SingleAsync(q => q.Code == 9411);
        new[] { active.Value[0], active.Value[2], active.Value[4] }.Should().BeEquivalentTo(new[] { 15007, 16006, 17009 });
    }

    [Test]
    public async Task An_NPC_offers_a_single_random_contract_the_highest_and_none_while_one_runs()
    {
        var dbOptions = new DbContextOptionsBuilder<TelecasterContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using (var db = new TelecasterContext(dbOptions))
        {
            db.Characters.Add(new CharacterEntity { Id = 1, CharacterName = "Hunter", Lv = 20 });
            await db.SaveChangesAsync();
        }

        static QuestResourceEntity Contract(int id, int level, int type = 901) => new()
        {
            Id = id, TextIdQuest = id, Type = type, LimitLevel = level, Repeatable = "1", LimitJobDepth = 15,
            LimitDeva = "1", LimitAsura = "1", LimitGaia = "1",
            LimitFighter = "1", LimitHunter = "1", LimitMagician = "1", LimitSummoner = "1",
            Value1 = 402, Value2 = 5, Value3 = 5, Value4 = 100, Value5 = 402, Value6 = 5, Value7 = 5, Value8 = 100,
            Value9 = 402, Value10 = 5, Value11 = 5, Value12 = 100
        };
        var catalogue = A.Fake<IQuestCatalogueRepository>();
        A.CallTo(() => catalogue.GetResources()).Returns(new[]
            { Contract(9401, 11), Contract(9402, 16), Contract(9403, 21), Contract(9411, 11), Contract(9412, 16), Contract(1, 1, 101) });
        A.CallTo(() => catalogue.GetLinks()).Returns(new[] { 9401, 9402, 9403, 9411, 9412, 1 }.Select(id =>
            new QuestLinkResourceEntity { NpcId = 4024, QuestId = id, FlagStart = "1", FlagProgress = "1", FlagEnd = "1" }).ToArray());
        A.CallTo(() => catalogue.GetJobs()).Returns(new[] { new JobResourceEntity { Id = 100, JobClass = 1, JobDepth = 0 } });
        A.CallTo(() => catalogue.GetRandomPools()).Returns(new[] { 15, 16, 17 }.Select(level =>
            new RandomPoolResourceEntity { GroupId = 402, QuestTargetId = 15000 + level, TargetLevel = level }).ToArray());
        using var service = new QuestService(A.Fake<ICharacterService>(), catalogue, dbOptions);
        var client = StorageTestHarness.NewGameClient(new StorageTestHarness.FrameConnection(Array.Empty<byte>()));
        var info = StorageTestHarness.Session(client);
        (info.CharacterHandle, info.CharacterName, info.CharacterLevel, info.CharacterRace, info.CharacterJob) = (1, "Hunter", 20, 3, 100);
        info.SpawnedNpcIdsByHandle[50] = 4024;
        info.NpcDialogHandle = 50;
        async Task<string[]> OffersAsync() => (await service.GetNpcOffersAsync(client, 4024)).Select(o => o.Trigger).ToArray();

        (await OffersAsync()).Should().Equal("quest_info(1)", "quest_info(9402)");

        info.NpcQuestCode = 9402;
        await service.StartQuestAsync(client, 4024, 9402, 0);
        (await OffersAsync()).Should().BeEquivalentTo("quest_info(1)", "quest_info(9402)");
    }

    [Test]
    public void ClientStateIconCatalog_loads_db_tenacity_73_and_flags_missing_94_states()
    {
        ClientStateIconCatalog.Count.Should().Be(1643);
        ClientStateIconCatalog.HasIcon(314101).Should().BeTrue();
        ClientStateIconCatalog.TryGet(314101, out var grace).Should().BeTrue();
        grace.IconFileName.Should().Be("icon_skill_act_grace_condition");
        grace.TooltipId.Should().Be(60314101);
        grace.IconId.Should().Be(20000);

        ClientStateIconCatalog.HasIcon(41102536).Should().BeFalse("41102536 is an Epic 9.4 state absent from client 7.3 db_tenacity.rdb");
    }

    [Test]
    public async Task Buff_warns_on_missing_client_icon_and_Favor_command_reads_server_counters()
    {
        var dbOptions = NewTelecasterDb(nameof(Buff_warns_on_missing_client_icon_and_Favor_command_reads_server_counters));
        await using (var seed = new TelecasterContext(dbOptions))
        {
            seed.Characters.Add(new CharacterEntity { Id = 1, AccountId = 1, CharacterName = "Hero" });
            seed.CharacterFavors.AddRange(
                new CharacterFavorEntity { CharacterId = 1, FavorId = 77, Value = -5 },
                new CharacterFavorEntity { CharacterId = 1, FavorId = 3011, Value = 15 });
            await seed.SaveChangesAsync();
        }

        using var quests = new QuestService(A.Fake<ICharacterService>(), options: dbOptions);
        var states = A.Fake<IStateCatalog>();
        A.CallTo(() => states.Exists(A<int>._)).Returns(true);
        var skillCast = A.Fake<ISkillCastService>();

        var gm = new GmCommandService(A.Fake<IWarpService>(), A.Fake<ICombatService>(), A.Fake<ILevelingService>(),
            A.Fake<IStatService>(), A.Fake<ICharacterService>(), A.Fake<IItemSortCatalog>(),
            new MonsterWorldState(A.Fake<IMonsterResourceRepository>(), Options.Create(new MonsterSpawnOptions())),
            new SkillCatalog(new SkillCatalogOptions()),
            skillCast, states, A.Fake<IRateService>(), quests: quests);

        var wire = new StorageTestHarness.FrameConnection(Array.Empty<byte>());
        var client = StorageTestHarness.NewGameClient(wire);
        var info = StorageTestHarness.Session(client);
        info.CharacterHandle = 1;
        info.CharacterName = "Hero";
        info.CharacterPermission = StaffRoles.Admin;

        await gm.HandleAsync(client, "/buff 41102536 1 60", Array.Empty<GameClient>());
        await gm.HandleAsync(client, "/buff 314101 1 60", Array.Empty<GameClient>());
        await gm.HandleAsync(client, "/favor", Array.Empty<GameClient>());

        var texts = wire.Sent.Select(frame => System.Text.Encoding.UTF8.GetString(frame)).ToArray();
        texts[0].Should().Contain("no icon in client 7.3 db_tenacity.rdb");
        texts[1].Should().NotContain("no icon in client 7.3");
        texts[2].Should().Contain("Favor: 77=-5, 3011=15");
    }
}
