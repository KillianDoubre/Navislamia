using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using FakeItEasy;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Navislamia.Configuration.Options;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Auction;
using Navislamia.Game.Services.Casting;
using Navislamia.Game.Services.Interfaces;
using NUnit.Framework;

namespace Tests.Game;

/// <summary>
/// The pages of npc_pages.json and the scripts of the quests, which the catalogue of static pages used to stand for: every
/// branch of a condition at once and none of the actions.
/// </summary>
public partial class NpcScriptTests
{
    private const string Refusal = "This operation is not available";

    private static Dictionary<string, string> Resource(string name)
    {
        using var stream = typeof(NpcScriptCatalog).Assembly.GetManifestResourceStream(name)!;
        return JsonSerializer.Deserialize<Dictionary<string, string>>(stream)!;
    }

    private static int[] ItemsOf(IEnumerable<string> texts) => texts
        .SelectMany(t => Regex.Matches(t, @"\b\d{6,7}\b").Select(m => int.Parse(m.Value))).Distinct().ToArray();

    /// <summary>A harness with quests, states and the creatures' relay in place, at an NPC of the caller's choice.</summary>
    private static (NpcScriptService Service, IQuestService Quests, ICastInterrupts States) Full(Harness h, int npcId, int[] items,
        params (int Code, int Progress)[] progress)
    {
        h.Info.SpawnedNpcIdsByHandle[123] = npcId;
        var quests = A.Fake<IQuestService>();
        A.CallTo(() => quests.GetQuestLogAsync(A<GameClient>._)).ReturnsLazily(() => Task.FromResult(QuestLogs.Of(progress)));
        A.CallTo(() => quests.SetQuestStatusAsync(A<GameClient>._, A<int>._, A<int>._, A<int>._)).Returns(true);
        var states = A.Fake<ICastInterrupts>();
        var names = new AuctionCatalog(Microsoft.Extensions.Options.Options.Create(new AuctionCatalogOptions
            { Items = items.Select(c => new AuctionItemRow { Code = c, NameId = c + 1 }).ToList() }));
        var service = new NpcScriptService(Scripts, new CharacterRepositoryFactory(h.Options), new CharacterGate(),
            new Items(), names, quests, states: states, warp: A.Fake<IWarpService>(), worldEffects: A.Fake<IEventAreaWorldEffects>());
        return (service, quests, states);
    }

    private static bool Refused(Harness h) =>
        h.Connection.Sent.Any(p => System.Text.Encoding.ASCII.GetString(p).Contains(Refusal));

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    [TestCase(255)]
    [NeedsOfficialScripts]
    public async Task Every_page_runs_whatever_the_progress_of_its_quests(int progress)
    {
        var pages = Resource("Navislamia.NpcPages.json");
        var items = ItemsOf(pages.Values);
        foreach (var (name, text) in pages.Where(p => Regex.IsMatch(p.Value, @"function\s+\w+\s*\(\s*\)")))
        {
            var codes = Regex.Matches(text, @"get_quest_progress\(\s*(\d+)").Select(m => int.Parse(m.Groups[1].Value)).Distinct();
            var npc = Regex.Match(text, @"npc_id == (\d+)") is { Success: true } named ? int.Parse(named.Groups[1].Value) : 1088;
            var h = new Harness();
            var (service, _, _) = Full(h, npc, items, codes.Select(c => (c, progress)).ToArray());
            var page = await service.RunAsync(h.Client, 123, h.Info.NpcDialogRevision, name + "()");

            Refused(h).Should().BeFalse(name);
            // Some answer with a line of chat instead (cprint).
            if (text.Contains("dlg_show")) (page is not null || h.Connection.Sent.Count > 0).Should().BeTrue(name);
        }
    }

    [Test]
    [NeedsOfficialScripts]
    public void The_handlers_that_look_at_the_bag_are_told_from_the_others()
    {
        var catalog = new NpcScriptCatalog();
        catalog.NeedsBag("NPC_healer_contact").Should().BeFalse();
        catalog.NeedsBag("pay_heal").Should().BeFalse();
        catalog.NeedsBag("Deva_show").Should().BeTrue();
        catalog.NeedsBag("Quest_Link_114_1").Should().BeTrue();
        catalog.NeedsBag("dlg_special").Should().BeTrue("a function without a text is not vouched for");
    }

    [Test]
    [NeedsOfficialScripts]
    public async Task The_healer_gives_the_hit_points_back_for_its_price()
    {
        var h = AtNpc(1088);
        h.Info.CharacterGold = 10_000; h.Info.CharacterMaxHp = 900; h.Info.CharacterHp = 40;
        (await h.Run("NPC_healer_contact()")).Dialog.Title.Should().Be("@90108801", "each healer bears its own name");

        var page = await h.Run("pay_heal()");

        page.Dialog.Text.Should().Be("@90604306");
        h.Info.CharacterHp.Should().Be(900);
        var cost = (long)Math.Floor(1.9 * Math.Pow(30, 1.85) + 9);
        h.Info.CharacterGold.Should().Be(10_000 - cost);
        (await h.Reload()).Gold.Should().Be(10_000 - cost);
    }

    [Test]
    [NeedsOfficialScripts]
    public async Task The_healer_heals_nobody_who_cannot_pay_nor_the_dead()
    {
        var h = AtNpc(1088);
        h.Info.CharacterGold = 5; h.Info.CharacterMaxHp = 900; h.Info.CharacterHp = 40;
        (await h.Run("pay_heal()")).Dialog.Text.Should().Be("@90604305");
        h.Info.CharacterHp.Should().Be(40);

        h.Info.CharacterGold = 10_000; h.Info.CharacterHp = 0;
        await h.Run("pay_heal()");
        h.Info.CharacterHp.Should().Be(0, "a resurrection brings the dead back, not a healer");
    }

    [Test]
    [NeedsOfficialScripts]
    public async Task Juicy_opens_the_main_quest_to_who_bears_the_smell_of_Fenrir()
    {
        var h = new Harness();
        await using (var db = new TelecasterContext(h.Options)) { db.Characters.Single().Sex = 2; await db.SaveChangesAsync(); }
        var (service, _, _) = Full(h, 11202, []);
        Task<NpcScriptPage> Run(string trigger) => service.RunAsync(h.Client, 123, h.Info.NpcDialogRevision, trigger);

        (await Run("NPC_mainquest_juicy_contact()")).Dialog.Text.Should().Be("@90999636");
        h.Info.ActiveBuffs.Add(new Navislamia.Game.Services.Buffs.ActiveBuff(1, 6007, 0, 1, 0, uint.MaxValue));
        (await Run("NPC_mainquest_juicy_contact()")).Dialog.Menu.Select(m => m.Trigger).Should().Contain("juicy_talkLink_2()");
        (await Run("juicy_talkLink_2_1_1_1()")).QuestInfo.Should().Be(2001);
    }

    [Test]
    [NeedsOfficialScripts]
    public async Task The_ancient_priest_starts_the_quest_that_no_menu_offers()
    {
        var h = new Harness();
        var (service, quests, _) = Full(h, 11542, [], (3318, 0));
        await service.RunAsync(h.Client, 123, h.Info.NpcDialogRevision, "master_npc_talk_34_5()");
        A.CallTo(() => quests.ForceStartQuestAsync(h.Client, 11542, 3318, 91002159)).MustHaveHappenedOnceExactly();

        (service, quests, _) = Full(h, 11542, [], (3318, 255));
        await service.RunAsync(h.Client, 123, h.Info.NpcDialogRevision, "master_npc_talk_34_5()");
        A.CallTo(() => quests.ForceStartQuestAsync(A<GameClient>._, A<int>._, A<int>._, A<int>._)).MustNotHaveHappened();
    }

    [TestCase("Deva")]
    [TestCase("Asura")]
    [TestCase("Gaia")]
    [TestCase("Secroute")]
    [NeedsOfficialScripts]
    public async Task The_enchanter_turns_a_vigor_into_an_artifact_with_a_soul_catcher(string town)
    {
        var pages = Resource("Navislamia.NpcPages.json");
        var h = new Harness();
        await using (var db = new TelecasterContext(h.Options))
        {
            db.Characters.Include(c => c.Items).Single().Items = new List<ItemEntity>
            {
                new() { ItemResourceId = 693001, Amount = 1, Idx = 1, WearInfo = ItemWearType.None },
                new() { ItemResourceId = 710002, Amount = 1, Idx = 2, WearInfo = ItemWearType.None }
            };
            await db.SaveChangesAsync();
        }
        var (service, _, _) = Full(h, 11404, ItemsOf(pages.Values));
        var list = await service.RunAsync(h.Client, 123, h.Info.NpcDialogRevision, town + "_show(1)");
        var exchange = list.Dialog.Menu.Single(m => m.Trigger.StartsWith(town + "_artifact_exchange")).Trigger;

        await service.RunAsync(h.Client, 123, h.Info.NpcDialogRevision, exchange.Replace("_exchange", "_insert"));

        (await h.Reload()).Items.Select(i => i.ItemResourceId).Should().ContainSingle().Which.Should().BeInRange(560001, 560011);
    }

    [Test]
    [NeedsOfficialScripts]
    public async Task A_priests_trial_takes_the_state_away_and_the_right_answer_counts()
    {
        var h = new Harness();
        var (service, quests, states) = Full(h, 11544, [], (3300, 1));
        (await service.RunAsync(h.Client, 123, h.Info.NpcDialogRevision, "NPC_master_acientpriest_10_1_contact()"))
            .Dialog.Text.Should().Be("@91002360");
        await service.RunAsync(h.Client, 123, h.Info.NpcDialogRevision, "master_npc_answer_10_1()");
        A.CallTo(() => states.RemoveState(h.Client, 4554)).MustHaveHappenedOnceExactly();
        await service.RunAsync(h.Client, 123, h.Info.NpcDialogRevision, "master_npc_answer_10_2()");
        A.CallTo(() => quests.SetQuestStatusAsync(h.Client, 3300, 1, 1)).MustHaveHappenedOnceExactly();
    }

    private sealed class Failures(string character) : Serilog.Core.ILogEventSink
    {
        public readonly List<string> Lines = new();
        public void Emit(Serilog.Events.LogEvent entry)
        {
            var line = entry.RenderMessage();
            if (line.Contains(character)) lock (Lines) Lines.Add(line + " " + entry.Exception);
        }
    }

    [Test]
    [NeedsOfficialScripts]
    public async Task Every_quest_script_runs()
    {
        var scripts = Resource("Navislamia.QuestScripts.json");
        var items = ItemsOf(scripts.Values);
        (await FailuresOfAsync(async () =>
        {
            foreach (var name in scripts.Where(s => Regex.IsMatch(s.Value, @"function\s+\w+\s*\(\s*\)")).Select(s => s.Key))
            {
                var h = new Harness();
                var (service, _, _) = Full(h, 3011, items);
                await service.RunQuestAsync(h.Client, 3011, 1005, name + "()");
            }
        })).Should().BeEmpty();
    }

    private static readonly string[] StoneCounters = (from colour in new[] { "red", "blue", "green" }
        from town in new[] { "lakcity", "horizon", "katan", "rondoh" } select $"over_{colour}point_{town}:0")
        .Concat(["demongirl:0", "warp_num:0", "mainquest_warp:0"]).ToArray();

    /// <summary>What a prop runs, from the shipped catalogue: a name nobody bound stops the script, and the prop does nothing.</summary>
    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    [TestCase(255)]
    [NeedsOfficialScripts]
    public async Task Every_prop_script_runs_whatever_the_progress_of_its_quests(int progress)
    {
        var functions = Resource("Navislamia.NpcDialogs.json");
        using var catalogue = System.Text.Json.JsonDocument.Parse(File.ReadAllText(
            Path.Combine(TestContext.CurrentContext.TestDirectory, "field-props.73.json")));
        var scripts = Texts(catalogue.RootElement, "LuaScript").Where(s => functions.ContainsKey(s.Split('(')[0].Trim())).Distinct().ToArray();
        scripts.Should().HaveCountGreaterThan(50);
        var codes = functions.Values.SelectMany(t => Regex.Matches(t, @"get_quest_progress\(\s*(\d+)")).Select(m => int.Parse(m.Groups[1].Value))
            .Distinct().Select(c => (c, progress)).ToArray();
        var items = ItemsOf(functions.Values);
        (await FailuresOfAsync(async () =>
        {
            foreach (var script in scripts.Where(s => !s.StartsWith("casting_tactical_position") && !s.StartsWith("huntaholic_lobby_menu")))
            {
                var h = new Harness();
                await using (var db = new TelecasterContext(h.Options))
                {
                    // Quests 2002, 3218 and 3350 start the counters their props add 1 to.
                    (await db.Characters.SingleAsync()).FlagList = StoneCounters;
                    await db.SaveChangesAsync();
                }
                await Full(h, 3011, items, codes).Service.RunPropScriptAsync(h.Client, script);
            }
        })).Should().BeEmpty();

        static IEnumerable<string> Texts(System.Text.Json.JsonElement node, string name) => node.ValueKind switch
        {
            System.Text.Json.JsonValueKind.Object => node.EnumerateObject().SelectMany(p =>
                p.Name == name ? new[] { p.Value.GetString() } : Texts(p.Value, name)),
            System.Text.Json.JsonValueKind.Array => node.EnumerateArray().SelectMany(e => Texts(e, name)),
            _ => Array.Empty<string>()
        };
    }

    [Test]
    [NeedsOfficialScripts]
    public async Task Every_death_script_runs_for_the_quests_it_asks_about()
    {
        var monsters = System.Text.Json.JsonDocument.Parse(typeof(NpcScriptCatalog).Assembly
            .GetManifestResourceStream("Navislamia.MonsterDeaths.json")!).RootElement.GetProperty("Scripts").EnumerateObject().ToArray();
        (await FailuresOfAsync(async () =>
        {
            foreach (var monster in monsters.Select(s => s.Value[0].GetInt32()))
            {
                var h = new Harness();
                var service = Deaths(h, A.Fake<IGroundItemService>(), Scripts.DeathOf(monster).Quests);
                // Each draws a number between 1 and 10: enough for every branch.
                for (var i = 0; i < 20; i++) await service.RunDeathAsync(h.Client, monster, 100, 200, 0);
            }
        })).Should().BeEmpty();
    }

    [Test]
    [NeedsOfficialScripts]
    public async Task A_Vulcanus_monster_leaves_the_quest_item_where_it_fell_until_the_killer_has_it()
    {
        const int boss = 9400021, item = 1000411;
        var h = new Harness();
        var ground = A.Fake<IGroundItemService>();
        await Deaths(h, ground).RunDeathAsync(h.Client, boss, 100, 200, 5);
        A.CallTo(ground).MustNotHaveHappened();

        await Deaths(h, ground, 3371).RunDeathAsync(h.Client, boss, 100, 200, 5);
        A.CallTo(() => ground.DropQuestItem(h.Client, item, 100, 200, 5)).MustHaveHappenedOnceExactly();

        await using (var db = new TelecasterContext(h.Options))
        {
            (await db.Characters.Include(c => c.Items).SingleAsync()).Items.Add(new ItemEntity
                { ItemResourceId = item, Amount = 1, WearInfo = ItemWearType.None });
            await db.SaveChangesAsync();
        }
        await Deaths(h, ground, 3371).RunDeathAsync(h.Client, boss, 100, 200, 5);
        A.CallTo(() => ground.DropQuestItem(h.Client, item, 100, 200, 5)).MustHaveHappenedOnceExactly();
    }

    private static NpcScriptService Deaths(Harness h, IGroundItemService ground, params int[] running)
    {
        var quests = A.Fake<IQuestService>();
        A.CallTo(() => quests.GetQuestLogAsync(A<GameClient>._)).ReturnsLazily(() => Task.FromResult(QuestLogs.Of(running.Select(c => (c, 1)).ToArray())));
        A.CallTo(() => quests.HasInProgressAsync(A<GameClient>._, A<IReadOnlyCollection<int>>._))
            .ReturnsLazily((GameClient _, IReadOnlyCollection<int> asked) => asked.Any(running.Contains));
        A.CallTo(() => quests.SetQuestStatusAsync(A<GameClient>._, A<int>._, A<int>._, A<int>._)).Returns(true);
        return new NpcScriptService(Scripts, new CharacterRepositoryFactory(h.Options), new CharacterGate(), new Items(),
            new AuctionCatalog(Microsoft.Extensions.Options.Options.Create(new AuctionCatalogOptions())), quests,
            worldEffects: A.Fake<IEventAreaWorldEffects>(), ground: ground);
    }

    /// <summary>The script errors logged meanwhile: a script that fails is refused in silence.</summary>
    private static async Task<List<string>> FailuresOfAsync(Func<Task> run)
    {
        var failures = new Failures("Ana");
        var logger = Serilog.Log.Logger;
        Serilog.Log.Logger = new Serilog.LoggerConfiguration().WriteTo.Sink(failures).CreateLogger();
        try { await run(); }
        finally { Serilog.Log.Logger = logger; }
        return failures.Lines;
    }

    [Test]
    [NeedsOfficialScripts]
    public async Task A_delivery_quest_gives_its_parcel_once()
    {
        var h = new Harness();
        var (service, _, _) = Full(h, 3011, [1000022]);
        await service.RunQuestAsync(h.Client, 3011, 1104, "Quest_Link_102_1()");
        await service.RunQuestAsync(h.Client, 3011, 1104, "Quest_Link_102_1()");
        (await h.Reload()).Items.Should().ContainSingle().Which.Amount.Should().Be(1);
    }

    [Test]
    [NeedsOfficialScripts]
    public async Task A_quest_script_gives_a_talent_point_and_the_dialogues_cannot()
    {
        var h = new Harness();
        var script = Resource("Navislamia.QuestScripts.json").First(s => Regex.IsMatch(s.Value, @"(set_value|sv)\(\s*""tp""")).Key;
        var (service, _, _) = Full(h, 3011, []);
        await service.RunQuestAsync(h.Client, 3011, 1005, script + "()");
        h.Info.CharacterTalentPoint.Should().BeGreaterThan(0);
        (await h.Reload()).TalentPoint.Should().Be(h.Info.CharacterTalentPoint);

        service.Handles(script).Should().BeFalse("only a quest runs it");
    }
}
