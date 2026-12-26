using System.Buffers.Binary;
using FakeItEasy;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Entities.Arcadia;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Creatures;
using Navislamia.Game.Services.Interfaces;
using Navislamia.Game.Services.Progression;
using Navislamia.Game.Services.Stats;
using Navislamia.Game.Services.Weight;

namespace Tests.Game;

/// <summary>
/// The official hooks that feed the title conditions nothing else counts: the highest level reached
/// (<c>on_login.lua</c>, <c>on_player_level_up.lua</c>), the items held (<c>UpdateTitleConditionByItemGet</c>) and the
/// creature cards of one code on the belt (<c>UpdateTitleConditionBySummonPutOnBelt</c>).
/// </summary>
[TestFixture]
public class TitleHookTests
{
    private static TitleResource Resource(int id) => new(id, id, new short[] { 96 },
        new decimal[] { 512 }, new decimal[] { 40 }, false, "", "");

    private sealed class Harness
    {
        public required DbContextOptions<TelecasterContext> Options { get; init; }
        public required TitleService Service { get; init; }
        public required GameClient Client { get; init; }
        public ConnectionInfo Info => StorageTestHarness.Session(Client);
    }

    private static async Task<Harness> NewHarness(TitleConditionType[] types, TitleCondition[] conditions, int[] titles,
        IInventoryChangeFeed? feed = null, IPlayerVisibilityService? players = null, ILevelingService? leveling = null,
        ICreatureCatalog? creatures = null)
    {
        var options = new DbContextOptionsBuilder<TelecasterContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString(), o => o.EnableNullChecks(false)).Options;
        var catalog = new TitleCatalog(new ProgressionResources
        {
            Titles = titles.Select(Resource).ToArray(), ConditionTypes = types, Conditions = conditions
        });
        var stats = new StatService(StatCatalogTestFactory.Create(), A.Fake<IItemStatCatalog>(),
            A.Fake<ISkillPassiveCatalog>(), A.Fake<IStateCatalog>(), catalog);
        var client = StorageTestHarness.NewGameClient(new StorageTestHarness.FrameConnection(Array.Empty<byte>()));
        var info = StorageTestHarness.Session(client);
        info.CharacterHandle = 77; info.CharacterName = "Hooks";
        info.CharacterJob = StatCatalogTestFactory.KnownJob; info.CharacterLevel = 5;
        await using (var db = new TelecasterContext(options))
        { db.Characters.Add(new CharacterEntity { Id = 1, CharacterName = "Hooks" }); await db.SaveChangesAsync(); }
        return new Harness
        {
            Options = options, Client = client,
            Service = new TitleService(options, new CharacterGate(), catalog, stats, creatures, feed, players, leveling)
        };
    }

    private static async Task<BagItem[]> BagAsync(Harness h)
    {
        using var repository = new CharacterRepository(h.Options);
        return await repository.GetBagAsync("Hooks");
    }

    private static readonly TitleConditionType MaxLevel = new(TitleEvents.MaxReachedLevel, 0, new[] { 8095, 0, 0 }, true);

    [Test]
    public async Task The_highest_level_reached_stays_when_the_level_drops()
    {
        // Dungeon Explorer (3) opens at level 40 and asks nothing more.
        var h = await NewHarness(new[] { MaxLevel }, new[] { new TitleCondition(3, 1, TitleEvents.MaxReachedLevel, 40, false) },
            new[] { 3 });
        h.Info.CharacterLevel = 45;
        await h.Service.RefreshAsync(h.Client);
        h.Info.CharacterLevel = 39;
        await h.Service.RefreshAsync(h.Client);

        var sheet = await h.Service.GetSheetAsync(h.Client);
        sheet.Counters[TitleEvents.MaxReachedLevel].Should().Be(45, "on_player_level_up only raises max_reached_level");
        sheet.Owned.Should().Equal(3);
    }

    [Test]
    public async Task A_level_change_evaluates_the_titles()
    {
        var leveling = A.Fake<ILevelingService>();
        var h = await NewHarness(new[] { MaxLevel }, new[] { new TitleCondition(3, 1, TitleEvents.MaxReachedLevel, 40, false) },
            new[] { 3 }, leveling: leveling);
        h.Info.CharacterLevel = 40;

        leveling.LevelChanged += Raise.FreeForm.With(h.Client);

        await Eventually(async () => (await StoredOwned(h)).Contains(3));
    }

    [Test]
    public async Task Lak_trader_then_millionaire_then_billionaire()
    {
        // The catalogue rows of titles 68, 69 and 70.
        var h = await NewHarness(new TitleConditionType[]
            {
                new(4002024, 4002, new[] { 1032, 0, 0 }, true, true), new(TitleEvents.LakExchanged, 0, new[] { 6492, 0, 0 }, true),
                new(8001008, 8001, new[] { 68, 0, 0 }, true, true), new(9001001, 9001, new[] { 10000, 0, 0 }, true),
                new(8001009, 8001, new[] { 69, 0, 0 }, true, true), new(9001002, 9001, new[] { 1000000, 0, 0 }, true)
            },
            new TitleCondition[]
            {
                new(68, 1, 4002024, 1, false), new(68, 1, TitleEvents.LakExchanged, 5000, true),
                new(69, 1, 8001008, 1, false), new(69, 1, 9001001, 1, true),
                new(70, 1, 8001009, 1, false), new(70, 1, 9001002, 1, true)
            }, new[] { 68, 69, 70 });
        await using (var db = new TelecasterContext(h.Options))
        { db.CharacterQuestCompletions.Add(new CharacterQuestCompletionEntity { CharacterId = 1, Code = 1032 }); await db.SaveChangesAsync(); }

        await h.Service.SetConditionAsync(h.Client, TitleEvents.LakExchanged, 3000);
        await h.Service.SetConditionAsync(h.Client, TitleEvents.LakExchanged, 4000);
        (await Owned(h)).Should().BeEmpty("one exchange of 5,000, not a total");

        await h.Service.SetConditionAsync(h.Client, TitleEvents.LakExchanged, 5000);
        (await Owned(h)).Should().Equal(68);

        h.Info.CharacterGold = 100_000_000;
        (await Owned(h)).Should().BeEquivalentTo(new[] { 68, 69 });
        h.Info.CharacterGold = GoldRules.MaxCarried;
        (await Owned(h)).Should().BeEquivalentTo(new[] { 68, 69, 70 });
    }

    private static readonly TitleConditionType[] HeldTypes =
    {
        new(2001001, 2001, new[] { 910079, 0, 0 }, true, true),
        new(2001002, 2001, new[] { 910077, 0, 0 }, true, true)
    };

    // Philanthrope (16): one of the items held is enough, each in its own group.
    private static readonly TitleCondition[] HeldConditions =
    {
        new(16, 1, 2001001, 1, false), new(16, 2, 2001002, 1, false)
    };

    [Test]
    public async Task An_item_in_the_bag_counts_and_one_in_the_storage_does_not()
    {
        var h = await NewHarness(HeldTypes, HeldConditions, new[] { 16 });
        await using (var db = new TelecasterContext(h.Options))
        {
            db.Items.Add(new ItemEntity { Id = 10, AccountId = 1, ItemResourceId = 910079, Amount = 1 });
            await db.SaveChangesAsync();
        }
        (await Owned(h)).Should().BeEmpty("the account storage is not the character's bag");

        await using (var db = new TelecasterContext(h.Options))
        {
            db.Items.Add(new ItemEntity { Id = 11, CharacterId = 1, ItemResourceId = 910077, Amount = 3 });
            await db.SaveChangesAsync();
        }
        var sheet = await h.Service.GetSheetAsync(h.Client);
        sheet.Owned.Should().Equal(16);
        sheet.Counters[2001002].Should().Be(3, "UpdateTitleConditionByItemGet sets the count held");
    }

    [Test]
    public async Task An_inventory_change_evaluates_the_titles_of_the_player_in_the_world()
    {
        var feed = new InventoryChangeFeed();
        var h = await NewHarness(HeldTypes, HeldConditions, new[] { 16 }, feed);
        await using (var db = new TelecasterContext(h.Options))
        {
            db.Items.Add(new ItemEntity { Id = 11, CharacterId = 1, ItemResourceId = 910079, Amount = 1 });
            await db.SaveChangesAsync();
        }

        feed.PublishBag(h.Client, await BagAsync(h));

        await Eventually(async () => (await StoredOwned(h)).Contains(16));
    }

    [Test]
    public async Task An_inventory_change_that_moves_no_watched_item_evaluates_nothing()
    {
        var types = HeldTypes.Append(new TitleConditionType(10, 9001, new[] { 1, 0, 0 }, true)).ToArray();
        var conditions = HeldConditions.Append(new TitleCondition(1, 0, 10, 1, true)).ToArray();
        var h = await NewHarness(types, conditions, new[] { 1, 16 });
        await h.Service.RefreshAsync(h.Client);
        // A gold title is now due, but only an evaluation would give it.
        h.Info.CharacterGold = 10_000;

        await h.Service.RefreshHeldItemsAsync(h.Client, await BagAsync(h));
        (await StoredOwned(h)).Should().BeEmpty("no watched item moved, so nothing was evaluated");

        await using (var db = new TelecasterContext(h.Options))
        {
            db.Items.Add(new ItemEntity { Id = 11, CharacterId = 1, ItemResourceId = 910079, Amount = 1 });
            await db.SaveChangesAsync();
        }
        await h.Service.RefreshHeldItemsAsync(h.Client, await BagAsync(h));
        (await StoredOwned(h)).Should().BeEquivalentTo(new[] { 1, 16 });
    }

    [TestCase(new[] { 5, 7, 5 }, 2, 1L)]
    [TestCase(new[] { 5, 7, 5 }, 4, 0L)]
    [TestCase(new[] { 5, 5, 5, 5, 7 }, 4, 1L)]
    [TestCase(new int[0], 2, 0L)]
    public void The_belt_counts_the_most_cards_of_one_creature(int[] codes, int asked, long expected)
    {
        var type = new TitleConditionType(3801001, TitleEvents.SummonPutOnBelt, new[] { asked, 0, 0 }, true, true);
        TitleEvents.FromBelt(type, codes).Should().Be(expected);
        TitleEvents.FromBelt(new TitleConditionType(1, 1001, new[] { 1, 0, 0 }, false), codes).Should().BeNull();
    }

    [Test]
    public async Task Pet_Stacker_opens_with_two_cards_of_one_creature_on_the_belt_and_comes_with_four()
    {
        var types = new[]
        {
            new TitleConditionType(3801001, TitleEvents.SummonPutOnBelt, new[] { 2, 0, 0 }, true, true),
            new TitleConditionType(3801002, TitleEvents.SummonPutOnBelt, new[] { 4, 0, 0 }, true, true)
        };
        var conditions = new[] { new TitleCondition(71, 1, 3801001, 1, false), new TitleCondition(71, 1, 3801002, 1, true) };
        var h = await NewHarness(types, conditions, new[] { 71 });
        void Belt(params int[] codes)
        {
            lock (h.Info.SummonLock)
            {
                h.Info.CreatureCards.Clear();
                for (var i = 0; i < codes.Length; i++)
                    h.Info.CreatureCards[100 + i] = new CreatureCard { ItemId = 100 + i, SummonCode = codes[i] };
            }
            // Slot 5 holds an item that is no creature card (belt equipment): it counts for no creature.
            h.Info.BeltItemIds = codes.Select((_, i) => 100L + i).Append(999).ToArray();
        }

        Belt(4001, 4001, 4002);
        var sheet = await h.Service.GetSheetAsync(h.Client);
        sheet.Opened.Should().Equal(71);
        sheet.Owned.Should().BeEmpty();

        Belt(4001, 4001, 4001, 4001);
        (await Owned(h)).Should().Equal(71);
    }

    [Test]
    public async Task Enhancing_an_evolved_creature_card_opens_and_forming_it_acquires_the_stager_title()
    {
        // Cerberus Stager (54): open by enhancing Cerberus (2801) to +1 (3201003), achieve by forming it at +1 (3101001).
        var creatures = new CreatureCatalog(Microsoft.Extensions.Options.Options.Create(
            new Navislamia.Configuration.Options.CreatureCatalogOptions
            {
                Summons =
                {
                    new() { Id = 2801, Name = "Cerberus", Rate = 4, Form = 1, CardId = 540036 },
                    new() { Id = 2802, Name = "Cerberus Evo2", Rate = 4, Form = 2, CardId = 540036 }
                }
            }));
        var types = new[]
        {
            new TitleConditionType(3201003, TitleEvents.SummonEnhanceByCode, new[] { 2801, 1, 0 }, false, true),
            new TitleConditionType(3101001, TitleEvents.SummonEquipByCode, new[] { 2801, 1, 1 }, false, true),
            new TitleConditionType(3202001, TitleEvents.SummonEnhanceByRate, new[] { 4, 1, 0 }, false, true)
        };
        var conditions = new[]
        {
            new TitleCondition(54, 1, 3201003, 1, false),
            new TitleCondition(54, 1, 3101001, 1, true),
            new TitleCondition(99, 1, 3202001, 1, false)
        };
        var h = await NewHarness(types, conditions, new[] { 54, 99 }, creatures: creatures);

        // Enhancing an evolved Cerberus (2802) resolves its base taming code (2801) for 3201 and rate 4 for 3202.
        var tamingCode = creatures.TamingCodeOf(2802);
        tamingCode.Should().Be(2801);
        await h.Service.RecordAsync(h.Client, TitleEvents.SummonEnhance(tamingCode, 4, 1));

        var sheet = await h.Service.GetSheetAsync(h.Client);
        sheet.Opened.Should().Contain(54);
        sheet.Owned.Should().Contain(99).And.NotContain(54);

        // Forming the evolved +1 Cerberus card also resolves to 2801 and satisfies 3101001.
        lock (h.Info.SummonLock)
        {
            h.Info.CreatureCards[500] = new CreatureCard
            {
                ItemId = 500, SummonId = 1, SummonCode = 2802, Enhance = 1, Flag = ItemFlag.Summon
            };
            h.Info.SummonSlots = new long[] { 500 };
        }

        (await Owned(h)).Should().Contain(54);
    }

    [Test]
    public async Task CraftingSocleService_mix_104_opens_3201_title_on_success_and_skips_on_failure()
    {
        var creatures = new CreatureCatalog(Microsoft.Extensions.Options.Options.Create(
            new Navislamia.Configuration.Options.CreatureCatalogOptions
            {
                Summons =
                {
                    new() { Id = 2801, Name = "Cerberus", Rate = 4, Form = 1, CardId = 540036 },
                    new() { Id = 2802, Name = "Cerberus Evo2", Rate = 4, Form = 2, CardId = 540036 }
                }
            }));
        var types = new[] { new TitleConditionType(3201003, TitleEvents.SummonEnhanceByCode, new[] { 2801, 1, 0 }, false, true) };
        var conditions = new[] { new TitleCondition(54, 1, 3201003, 1, false) };
        var h = await NewHarness(types, conditions, new[] { 54 }, creatures: creatures);

        var mainCard = new ItemEntity { Id = 10, ItemResourceId = 540036, Amount = 1, Enhance = 0, Flag = ItemFlag.Summon, WearInfo = ItemWearType.None };
        var subCard = new ItemEntity { Id = 11, ItemResourceId = 540036, Amount = 1, Enhance = 0, Flag = ItemFlag.Summon, WearInfo = ItemWearType.None };
        var catalyst = new ItemEntity { Id = 12, ItemResourceId = 990001, Amount = 1, WearInfo = ItemWearType.None };
        lock (h.Info.SummonLock)
        {
            h.Info.CreatureCards[10] = new CreatureCard { ItemId = 10, SummonId = 1, SummonCode = 2802, Level = 50, Enhance = 0, Flag = ItemFlag.Summon };
            h.Info.CreatureCards[11] = new CreatureCard { ItemId = 11, SummonId = 2, SummonCode = 2801, Level = 50, Enhance = 0, Flag = ItemFlag.Summon };
        }

        var characters = A.Fake<ICharacterService>();
        A.CallTo(() => characters.GetItemByHandleAsync("Hooks", 10)).Returns(mainCard);
        A.CallTo(() => characters.GetItemByHandleAsync("Hooks", 11)).Returns(subCard);
        A.CallTo(() => characters.GetItemByHandleAsync("Hooks", 12)).Returns(catalyst);
        A.CallTo(() => characters.ApplyMixAsync("Hooks", A<CraftPlan>._))
            .Returns(new CraftCommitted(new[] { (11u, 0L), (12u, 0L) }, null) { Mutated = new[] { mainCard } });

        var itemCatalog = A.Fake<IItemMatchCatalog>();
        var cardFields = new ItemMatchFields(540036, ItemGroup.Summoncard, ItemType.Etc, 4, ItemWearType.None) { Mix = ItemMixFields.Empty };
        var catFields = new ItemMatchFields(990001, ItemGroup.Etc, ItemType.Etc, 1, ItemWearType.None) { Mix = ItemMixFields.Empty };
        A.CallTo(() => itemCatalog.TryGetFields(540036, out cardFields)).Returns(true).AssignsOutAndRefParameters(cardFields);
        A.CallTo(() => itemCatalog.TryGetFields(990001, out catFields)).Returns(true).AssignsOutAndRefParameters(catFields);

        var mixRule = new MixResourceEntity
        {
            Id = 1040,
            MixType = CraftingEngine.MixEnhanceCreatureCard,
            MixValue01 = 500,
            SubMaterialCount = 2,
            MainType01 = MixResourceMatcher.CheckItemId, MainValue01 = 540036,
            Sub01Type01 = MixResourceMatcher.CheckItemId, Sub01Value01 = 540036,
            Sub02Type01 = MixResourceMatcher.CheckItemId, Sub02Value01 = 990001
        };
        var mixCatalog = A.Fake<IMixResourceCatalog>();
        A.CallTo(() => mixCatalog.Rules).Returns(new[] { mixRule });

        var enhanceRow = new EnhanceResourceEntity
        {
            Id = 500,
            MaxEnhance = 5,
            FailResult = (FailResultType)1,
            Percentage = new[] { 0.5m, 0.3m, 0.2m, 0.1m, 0.05m }
        };
        var enhanceCatalog = A.Fake<IEnhanceResourceCatalog>();
        A.CallTo(() => enhanceCatalog.TryGetForServer(500, A<int>._, out enhanceRow))
            .Returns(true).AssignsOutAndRefParameters(enhanceRow);

        var mixPacket = new byte[7 + 8 + 2 * 6];
        BinaryPrimitives.WriteUInt32LittleEndian(mixPacket.AsSpan(0, 4), (uint)mixPacket.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(mixPacket.AsSpan(4, 2), (ushort)GamePackets.TM_CS_MIX);
        BinaryPrimitives.WriteUInt32LittleEndian(mixPacket.AsSpan(7, 4), 10u);
        BinaryPrimitives.WriteUInt16LittleEndian(mixPacket.AsSpan(11, 2), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(mixPacket.AsSpan(13, 2), 2);
        BinaryPrimitives.WriteUInt32LittleEndian(mixPacket.AsSpan(15, 4), 11u);
        BinaryPrimitives.WriteUInt16LittleEndian(mixPacket.AsSpan(19, 2), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(mixPacket.AsSpan(21, 4), 12u);
        BinaryPrimitives.WriteUInt16LittleEndian(mixPacket.AsSpan(25, 2), 1);

        // Failed roll (100% > chance) must NOT open or own the title.
        var failingCraft = new CraftingSocleService(characters, mixCatalog, itemCatalog,
            enhanceCatalog: enhanceCatalog, creatures: creatures, titles: h.Service)
        {
            Roll = (_, _) => CraftingEngine.RollScale
        };
        await failingCraft.HandleAsync(h.Client, (ushort)GamePackets.TM_CS_MIX, mixPacket);
        (await h.Service.GetSheetAsync(h.Client)).Owned.Should().BeEmpty();

        // Restore card in session and run with a winning roll (0 <= chance): title 54 is acquired synchronously!
        lock (h.Info.SummonLock)
        {
            h.Info.CreatureCards[10] = new CreatureCard { ItemId = 10, SummonId = 1, SummonCode = 2802, Level = 50, Enhance = 0, Flag = ItemFlag.Summon };
        }

        var winningCraft = new CraftingSocleService(characters, mixCatalog, itemCatalog,
            enhanceCatalog: enhanceCatalog, creatures: creatures, titles: h.Service)
        {
            Roll = (_, _) => 0
        };
        await winningCraft.HandleAsync(h.Client, (ushort)GamePackets.TM_CS_MIX, mixPacket);
        (await h.Service.GetSheetAsync(h.Client)).Owned.Should().Equal(54);
    }

    private static async Task<IReadOnlyList<int>> Owned(Harness h) => (await h.Service.GetSheetAsync(h.Client)).Owned;

    /// <summary>What is stored, without evaluating again.</summary>
    private static async Task<int[]> StoredOwned(Harness h)
    {
        await using var db = new TelecasterContext(h.Options);
        return (await db.CharacterTitleStates.SingleOrDefaultAsync())?.OwnedTitleIds ?? Array.Empty<int>();
    }

    private static async Task Eventually(Func<Task<bool>> condition)
    {
        for (var i = 0; i < 100; i++)
        {
            if (await condition()) return;
            await Task.Delay(20);
        }
        Assert.Fail("The condition never held.");
    }
}
