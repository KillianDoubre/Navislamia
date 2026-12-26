using System.Buffers.Binary;
using FakeItEasy;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Navislamia.Configuration.Options;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Belt;
using Navislamia.Game.Services.Buffs;
using Navislamia.Game.Services.Creatures;
using Navislamia.Game.Services.Interfaces;
using Navislamia.Game.Services.Progression;
using Navislamia.Game.Services.Props;
using Navislamia.Game.Services.Stats;

namespace Tests.Game;

/// <summary>The card belt: 214, 215, 216 and what the cards give.</summary>
[TestFixture]
public class BeltTests
{
    private const int BeltId = 601001;
    private const int CardId = 540015;
    private const int BossId = 307001;
    private const int OtherBossId = 307002;
    private const int StrengthSkill = 61001;
    private const int DefenceSkill = 61002;

    private static readonly BeltItem Creature = new(50, ItemGroup.Summoncard, true, 0, false, 0, 0, 0);
    private static readonly BeltItem Boss = new(60, ItemGroup.EquipmentOnBelt, false, 0, false, 1, 0, 0);

    private static bool MayPutOn(int position, BeltItem item, int slots = 6, long[]? belt = null, long[]? formation = null,
        int level = 100, Func<long, bool>? isBoss = null) =>
        BeltRules.MayPutOn(position, slots, belt ?? new long[6], formation ?? Array.Empty<long>(), item, level,
            isBoss ?? (id => id >= 60));

    [Test]
    public void A_card_goes_on_an_open_empty_slot_only()
    {
        MayPutOn(0, Creature).Should().BeTrue();
        MayPutOn(1, Creature, slots: 2).Should().BeTrue();
        MayPutOn(2, Creature with { Enhance = 2 }, slots: 2).Should().BeFalse("the belt opens two slots");
        MayPutOn(0, Creature, slots: 0).Should().BeFalse("no belt is worn");
        MayPutOn(-1, Creature).Should().BeFalse();
        MayPutOn(6, Creature).Should().BeFalse();
        MayPutOn(0, Creature, belt: new long[] { 51, 0, 0, 0, 0, 0 }).Should().BeFalse("the slot is taken");
    }

    [Test]
    public void A_creature_card_is_bound_and_whole()
    {
        MayPutOn(0, Creature with { Bound = false }).Should().BeFalse("an empty card names no creature");
        MayPutOn(0, Creature with { Exhausted = true }).Should().BeFalse();
        MayPutOn(0, Creature with { Group = ItemGroup.Skillcard }).Should().BeFalse();
    }

    [TestCase(2, 0, false)]
    [TestCase(2, 1, true)]
    [TestCase(3, 1, false)]
    [TestCase(3, 2, true)]
    [TestCase(4, 0, true)]
    public void The_third_and_fourth_slots_ask_an_enhanced_creature_card(int position, int enhance, bool expected) =>
        MayPutOn(position, Creature with { Enhance = enhance }).Should().Be(expected);

    [Test]
    public void A_card_is_formed_or_on_the_belt_never_both_and_never_twice()
    {
        MayPutOn(0, Creature, formation: new long[] { 0, 50 }).Should().BeFalse();
        MayPutOn(0, Creature, belt: new long[] { 0, 50, 0, 0, 0, 0 }).Should().BeFalse();
    }

    [Test]
    public void One_boss_card_at_a_time_at_the_right_level()
    {
        MayPutOn(2, Boss).Should().BeTrue("the enhance rule is the creature cards'");
        MayPutOn(0, Boss, belt: new long[] { 0, 61, 0, 0, 0, 0 }).Should().BeFalse();
        MayPutOn(0, Boss, belt: new long[] { 0, 51, 0, 0, 0, 0 }).Should().BeTrue("the other card is a creature's");
        MayPutOn(0, Boss with { Exhausted = true }).Should().BeFalse();
        MayPutOn(0, Boss with { Rank = 5 }, level: 79).Should().BeFalse();
        MayPutOn(0, Boss with { Rank = 4 }, level: 79).Should().BeFalse("rank 4 starts at level 80");
        MayPutOn(0, Boss with { Rank = 4 }, level: 80).Should().BeTrue();
        MayPutOn(0, Boss with { UseMinLevel = 120 }).Should().BeFalse();
        MayPutOn(0, Boss with { UseMaxLevel = 90 }).Should().BeFalse();
    }

    [TestCase(1, 0.05f, 0.05f)]
    [TestCase(2, 0.05f, 0.12f)]
    [TestCase(1, 0.40f, 0.30f)]
    [TestCase(2, 0.20f, 0.32f)]
    [TestCase(4, 0.10f, 0.34f)]
    [TestCase(6, 0.10f, 0.36f)]
    public void Amplifiers_are_capped_at_thirty_percent_then_raised_by_one_per_card(int cards, float each, float expected)
    {
        var combined = BeltRules.Combine(Enumerable.Repeat(new StatEffect(StatTarget.Defence, each, true), cards));
        combined.Should().ContainSingle();
        combined[0].Target.Should().Be(StatTarget.Defence);
        combined[0].IsPercent.Should().BeTrue();
        combined[0].Value.Should().BeApproximately(expected, 0.0001f);
    }

    [Test]
    public void Each_stat_has_its_own_cap_and_count_and_flat_bonuses_have_none()
    {
        var combined = BeltRules.Combine(new[]
        {
            new StatEffect(StatTarget.Defence, 0.25f, true), new StatEffect(StatTarget.Strength, 0.25f, true),
            new StatEffect(StatTarget.Defence, 0.25f, true), new StatEffect(StatTarget.Defence, 500f, false)
        });
        combined.Single(e => e.Target == StatTarget.Strength).Value.Should().BeApproximately(0.25f, 0.0001f);
        combined.Single(e => e.Target == StatTarget.Defence && e.IsPercent).Value.Should().BeApproximately(0.32f, 0.0001f);
        combined.Single(e => !e.IsPercent).Value.Should().Be(500f);
    }

    private static SkillPassiveCatalog Passives()
    {
        static decimal[] Vars(params (int Index, decimal Value)[] values)
        {
            var vars = new decimal[20];
            foreach (var (index, value) in values) vars[index] = value;
            return vars;
        }

        var repository = A.Fake<ISkillResourceRepository>();
        A.CallTo(() => repository.GetStatPassives()).Returns(new[]
        {
            new SkillPassiveFields(StrengthSkill, 10042, Vars((0, 0.01m), (1, 0.02m)), SkillWeaponFlag.None, true),
            new SkillPassiveFields(DefenceSkill, 10043, Vars((2, 0.10m)), SkillWeaponFlag.None, true),
            new SkillPassiveFields(61003, 10044, Vars((16, 0.05m), (18, 0.07m)), SkillWeaponFlag.None, true),
            new SkillPassiveFields(61004, 10035, Vars((0, 5m), (4, 3m), (6, 2m)), SkillWeaponFlag.None, true),
            new SkillPassiveFields(61005, 10038, Vars((0, 4m), (2, 6m)), SkillWeaponFlag.None, true)
        });
        return new SkillPassiveCatalog(repository);
    }

    [Test]
    public void A_creature_passive_for_the_belt_resolves_for_its_master_and_nobody_else()
    {
        var passives = Passives();
        passives.ResolveBelt(StrengthSkill, 3).Should().ContainSingle()
            .Which.Should().Match<StatEffect>(e => e.Target == StatTarget.Strength && e.IsPercent && Math.Abs(e.Value - 0.07f) < 0.0001f);
        passives.ResolveBelt(DefenceSkill, 1).Select(e => e.Target).Should().Equal(StatTarget.Defence);
        passives.ResolveBelt(61003, 1).Select(e => e.Target).Should().Equal(StatTarget.MaxHp, StatTarget.MaxMp);
        passives.ResolveBelt(61004, 1).Should().Equal(new StatEffect(StatTarget.Strength, 5, false),
            new StatEffect(StatTarget.Agility, 3, false), new StatEffect(StatTarget.Dexterity, 2, false));
        passives.ResolveBelt(61005, 1).Should().Equal(new StatEffect(StatTarget.CastingSpeed, 4, false),
            new StatEffect(StatTarget.CoolTimeSpeed, 6, false));
        passives.ResolveBelt(StrengthSkill, 0).Should().BeEmpty();
        passives.Resolve(StrengthSkill, 3, null).Should().BeEmpty("the creature itself gains nothing from it");
    }

    [Test]
    public void The_belt_opens_its_option_and_its_first_socket()
    {
        var repository = A.Fake<IItemResourceRepository>();
        A.CallTo(() => repository.GetEffectFields()).Returns(new[]
        {
            new ItemEffectFields(BeltId, ItemType.Etc, null, null, null, new short[] { 0, 26, 0, 0 },
                new decimal[] { 0, 2, 0, 0 }, new decimal[4])
        });
        var catalog = new ItemStatCatalog(repository);
        catalog.GetBeltSlots(new ItemEntity { ItemResourceId = BeltId }).Should().Be(2);
        catalog.GetBeltSlots(new ItemEntity { ItemResourceId = BeltId, SocketItemIds = new long[] { 1, 9, 0, 0 } }).Should().Be(3);
        catalog.GetBeltSlots(new ItemEntity { ItemResourceId = BeltId, SocketItemIds = new long[] { 9, 0, 0, 0 } }).Should().Be(6);
        catalog.GetBeltSlots(new ItemEntity { ItemResourceId = 1 }).Should().Be(0);
    }

    [Test]
    public void The_boss_cards_come_from_the_official_effects()
    {
        BeltEquipmentCatalog.Effects(BossId).Should().Equal(new StatEffect(StatTarget.Strength, 10, false));
        BeltEquipmentCatalog.Effects(307003).Should().Equal(new StatEffect(StatTarget.Wisdom, 20, false),
            new StatEffect(StatTarget.MaxMp, 0.15f, true));
        var proc = BeltEquipmentCatalog.Procs(BossId).Should().ContainSingle().Subject;
        proc.Effect.Should().Be(36);
        proc.Level.Should().Be(1);
        proc.FromState.Should().BeTrue();
        proc.Values[0].Should().Be(6015);
        proc.Values[18].Should().Be(99);
        BeltEquipmentCatalog.Effects(307000).Should().Equal(new StatEffect(StatTarget.AttackPointRight, 100, false));
        BeltEquipmentCatalog.Effects(CardId).Should().BeEmpty();
    }

    /// <summary>A character with a belt (id 10), bound creature cards 50-53 and boss cards 60 and 61.</summary>
    private sealed class Harness
    {
        public const string Name = "Belted";
        public readonly DbContextOptions<TelecasterContext> Options;
        public readonly CharacterService Characters;
        public readonly StatService Stats;
        public readonly BeltService Service;
        public readonly ITitleService Titles = A.Fake<ITitleService>();
        public readonly GameClient Client;
        public readonly ConnectionInfo Info;
        public readonly IItemMatchCatalog Templates = A.Fake<IItemMatchCatalog>();

        private Harness(DbContextOptions<TelecasterContext> options)
        {
            Options = options;
            Characters = new CharacterService(A.Fake<IStarterItemsRepository>(), new CharacterRepositoryFactory(options),
                new CharacterGate(), NullLogger<CharacterService>.Instance);
            var itemStats = A.Fake<IItemStatCatalog>();
            A.CallTo(() => itemStats.GetEffects(A<int>._)).Returns(Array.Empty<StatEffect>());
            A.CallTo(() => itemStats.GetBeltSlots(A<ItemEntity>.That.Matches(i => i.ItemResourceId == BeltId))).Returns(4);
            var wear = A.Fake<IItemWearCatalog>();
            void Template(int id, ItemGroup group, int rank, int durability)
            {
                var match = new ItemMatchFields(id, group, ItemType.Etc, rank, ItemWearType.None)
                    { Mix = ItemMixFields.Empty with { MaxEtherealDurability = durability } };
                A.CallTo(() => Templates.TryGetFields(id, out match)).Returns(true)
                    .AssignsOutAndRefParameters(match);
                var fields = new ItemWearFields(id, ItemWearType.None, rank, 0, 0, default, default, 15);
                A.CallTo(() => wear.TryGetWearFields(id, out fields)).Returns(true).AssignsOutAndRefParameters(fields);
            }

            Template(BeltId, ItemGroup.Belt, 0, 0);
            Template(CardId, ItemGroup.Summoncard, 0, 0);
            Template(BossId, ItemGroup.EquipmentOnBelt, 1, 590000);
            Template(OtherBossId, ItemGroup.EquipmentOnBelt, 1, 590000);
            Stats = new StatService(StatCatalogTestFactory.Create(), itemStats, Passives(), A.Fake<IStateCatalog>(),
                itemTemplates: Templates);
            Service = new BeltService(Characters, Stats, Passives(), itemStats, Templates, wear, Titles);
            Client = StorageTestHarness.NewGameClient(new StorageTestHarness.FrameConnection(Array.Empty<byte>()),
                characterService: Characters, beltService: Service);
            Info = StorageTestHarness.Session(Client);
        }

        public List<byte[]> Sent => ((StorageTestHarness.FrameConnection)Client.Connection).Sent;

        public ushort[] Ids => Sent.Select(p => BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(4, 2))).ToArray();

        public uint[] LastBelt => Enumerable.Range(0, 6).Select(i => BinaryPrimitives.ReadUInt32LittleEndian(
            Sent.Last(p => BinaryPrimitives.ReadUInt16LittleEndian(p.AsSpan(4, 2)) == (ushort)GamePackets.TM_SC_BELT_SLOT_INFO)
                .AsSpan(7 + i * 4, 4))).ToArray();

        public static async Task<Harness> New(bool beltWorn = true, long[]? belt = null, int bossDurability = 590000)
        {
            var options = new DbContextOptionsBuilder<TelecasterContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString(), o => o.EnableNullChecks(false)).Options;
            await using (var db = new TelecasterContext(options))
            {
                var items = new List<ItemEntity>
                {
                    new() { Id = 10, ItemResourceId = BeltId, Amount = 1, Idx = 1,
                        WearInfo = beltWorn ? ItemWearType.Belt : ItemWearType.None },
                    new() { Id = 60, ItemResourceId = BossId, Amount = 1, Idx = 6,
                        WearInfo = ItemWearType.None, EtherealDurability = bossDurability },
                    new() { Id = 61, ItemResourceId = OtherBossId, Amount = 1, Idx = 7,
                        WearInfo = ItemWearType.None, EtherealDurability = 590000 },
                    new() { Id = 70, ItemResourceId = BeltId, Amount = 1, Idx = 8,
                        WearInfo = ItemWearType.None }
                };
                for (var i = 0; i < 4; i++)
                {
                    items.Add(new ItemEntity { Id = 50 + i, ItemResourceId = CardId, Amount = 1, Idx = 2 + i, Enhance = 2,
                        WearInfo = ItemWearType.None, Flag = CreatureRules.WithSummonFlag(ItemFlag.None) });
                    db.Summons.Add(new SummonEntity { Id = 500 + i, CharacterId = 1, CardItemId = 50 + i, SummonResourceId = 2201 });
                    db.SummonSkills.Add(new SummonSkillEntity { Id = i + 1, SummonId = 500 + i, SkillId = DefenceSkill, Level = 1 });
                }

                db.Characters.Add(new CharacterEntity
                {
                    Id = 1, AccountId = 4, AccountName = "A", CharacterName = Name, Race = 4, Lv = 100,
                    CurrentJob = (Job)StatCatalogTestFactory.KnownJob, PreviousJobs = new Job[3], JobLvs = new int[3],
                    BeltItemIds = belt ?? new long[6], Items = items, Skills = new List<CharacterSkillEntity>()
                });
                await db.SaveChangesAsync();
            }

            var h = new Harness(options);
            h.Info.CharacterName = Name;
            h.Info.CharacterHandle = 1;
            h.Info.CharacterHp = 100;
            h.Info.CharacterLevel = 100;
            h.Info.CharacterRace = 4;
            h.Info.CharacterJob = StatCatalogTestFactory.KnownJob;
            var character = await h.Load();
            await h.Service.RestoreAsync(h.Info, character);
            h.Stats.Seed(h.Info, character);
            return h;
        }

        public Task PutOn(int position, uint item) =>
            Service.PutOnAsync(Client, new GameActionPackets.PutonCardRequest((sbyte)position, item));

        public async Task<long[]> Stored()
        {
            await using var db = new TelecasterContext(Options);
            return (await db.Characters.SingleAsync()).BeltItemIds;
        }

        public async Task<CharacterEntity> Load()
        {
            using var repository = new CharacterRepositoryFactory(Options).Create();
            return await repository.GetCharacterByNameWithItemsAsync(Name);
        }

        public float Defence => Stats.Compute(Info).Total.Defence;
    }

    private static void ShouldRefuse(Harness h, ushort request, ResultCode code)
    {
        var frame = h.Sent.Should().ContainSingle().Subject;
        BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(4, 2)).Should().Be((ushort)GamePackets.TM_SC_RESULT);
        BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(7, 2)).Should().Be(request);
        BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(9, 2)).Should().Be((ushort)code);
        BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(11, 4)).Should().Be(0);
    }

    [Test]
    public async Task A_card_put_on_is_stored_shown_and_gives_its_bonus()
    {
        var h = await Harness.New();
        var before = h.Defence;

        await h.PutOn(1, 50);

        (await h.Stored()).Should().Equal(0, 50, 0, 0, 0, 0);
        h.LastBelt.Should().Equal(0, 50, 0, 0, 0, 0);
        h.Ids.Should().Contain((ushort)GamePackets.TM_SC_STAT_INFO).And.NotContain((ushort)GamePackets.TM_SC_RESULT);
        h.Ids.Last().Should().Be((ushort)GamePackets.TM_SC_BELT_SLOT_INFO, "the stats go first, then the belt");
        h.Defence.Should().BeApproximately(before * 1.1f, 0.01f, "the stat derived from vitality is amplified too");
        A.CallTo(() => h.Titles.RefreshAsync(h.Client)).MustHaveHappenedOnceExactly();
    }

    [Test]
    public async Task Two_cards_for_one_stat_add_one_percent_each()
    {
        var h = await Harness.New();
        var before = h.Defence;
        await h.PutOn(0, 50);
        await h.PutOn(1, 51);
        h.Defence.Should().BeApproximately(before * 1.22f, 0.01f);
    }

    [Test]
    public async Task Cards_put_on_together_are_all_kept()
    {
        var h = await Harness.New();
        await Task.WhenAll(h.PutOn(0, 50), h.PutOn(1, 51), h.PutOn(2, 52), h.PutOn(3, 53));
        (await h.Stored()).Should().Equal(50, 51, 52, 53, 0, 0);
        h.Info.BeltItemIds.Should().Equal(50, 51, 52, 53, 0, 0);
        h.Info.BeltCards.Where(c => c is not null).Should().HaveCount(4);
    }

    [Test]
    public async Task A_refused_card_answers_access_denied_and_changes_nothing()
    {
        var h = await Harness.New();
        await h.PutOn(4, 50);
        ShouldRefuse(h, 214, ResultCode.AccessDenied);
        (await h.Stored()).Should().OnlyContain(id => id == 0);
        A.CallTo(() => h.Titles.RefreshAsync(h.Client)).MustNotHaveHappened();
    }

    [Test]
    public async Task An_unknown_card_does_not_exist_and_a_dead_player_cannot_act()
    {
        var h = await Harness.New();
        await h.PutOn(0, 999);
        ShouldRefuse(h, 214, ResultCode.NotExist);

        h = await Harness.New();
        h.Info.CharacterHp = 0;
        await h.PutOn(0, 50);
        ShouldRefuse(h, 214, ResultCode.NotActable);

        h = await Harness.New();
        h.Info.CharacterHp = 0;
        await h.Service.PutOffAsync(h.Client, 0);
        ShouldRefuse(h, 215, ResultCode.NotActable);
    }

    [Test]
    public async Task A_formed_card_does_not_go_on_the_belt()
    {
        var h = await Harness.New();
        h.Info.SummonSlots = new long[] { 50, 0, 0, 0, 0, 0 };
        await h.PutOn(0, 50);
        ShouldRefuse(h, 214, ResultCode.AccessDenied);
    }

    [Test]
    public async Task A_card_taken_off_takes_its_bonus_away()
    {
        var h = await Harness.New();
        var before = h.Defence;
        await h.PutOn(0, 50);
        h.Sent.Clear();

        await h.Service.PutOffAsync(h.Client, 0);

        (await h.Stored()).Should().OnlyContain(id => id == 0);
        h.LastBelt.Should().OnlyContain(id => id == 0);
        h.Defence.Should().BeApproximately(before, 0.01f);
        h.Ids.Should().NotContain((ushort)GamePackets.TM_SC_RESULT);
    }

    [TestCase(3)]
    [TestCase(6)]
    [TestCase(-1)]
    public async Task Taking_off_an_empty_or_unknown_slot_only_shows_the_belt_again(int position)
    {
        var h = await Harness.New();
        await h.PutOn(0, 50);
        h.Sent.Clear();
        await h.Service.PutOffAsync(h.Client, position);
        h.LastBelt.Should().Equal(50, 0, 0, 0, 0, 0);
        h.Ids.Should().NotContain((ushort)GamePackets.TM_SC_RESULT);
    }

    [Test]
    public async Task A_boss_card_counts_as_an_item_and_puts_its_state_on_at_a_hit()
    {
        var h = await Harness.New();
        var before = h.Stats.Compute(h.Info);

        await h.PutOn(0, 60);

        var after = h.Stats.Compute(h.Info);
        after.Total.Strength.Should().BeApproximately(before.Total.Strength + 10, 0.01f);
        after.ByItem.Strength.Should().BeApproximately(before.ByItem.Strength + 10, 0.01f);
        BeltRules.Active(h.Info).SelectMany(card => card.Procs).Should().ContainSingle(proc => proc.Effect == 36);

        await h.PutOn(1, 61);
        (await h.Stored()).Should().Equal(60, 0, 0, 0, 0, 0);
    }

    [Test]
    public async Task A_boss_card_gives_nothing_below_its_level_or_worn_out()
    {
        var h = await Harness.New();
        var before = h.Stats.Compute(h.Info).Total.Strength;
        await h.PutOn(0, 60);
        h.Info.BeltCards[0] = h.Info.BeltCards[0] with { MinLevel = 101 };
        h.Stats.Compute(h.Info).Total.Strength.Should().BeApproximately(before, 0.01f);

        h.Info.BeltCards[0] = h.Info.BeltCards[0] with { MinLevel = 0 };
        var character = await h.Load();
        character.Items.Single(i => i.Id == 60).EtherealDurability = 0;
        h.Stats.RefreshEquipment(h.Info, character.Items.ToArray());
        h.Stats.Compute(h.Info).Total.Strength.Should().BeApproximately(before, 0.01f);
        BeltRules.Active(h.Info).Should().BeEmpty();
    }

    [Test]
    public async Task World_entry_puts_the_stored_cards_on_again_and_drops_the_ones_that_fail()
    {
        // Two boss cards, a card twice, a vanished item: only the first of each stands.
        var h = await Harness.New(belt: new long[] { 50, 60, 61, 50, 0, 0 });
        h.Info.BeltItemIds.Should().Equal(50, 60, 0, 0, 0, 0);
        (await h.Stored()).Should().Equal(50, 60, 0, 0, 0, 0);
        BeltRules.Active(h.Info).Should().HaveCount(2);

        h = await Harness.New(beltWorn: false, belt: new long[] { 50, 999, 0, 0, 0, 0 });
        h.Info.BeltItemIds.Should().OnlyContain(id => id == 0);
        (await h.Stored()).Should().OnlyContain(id => id == 0);
    }

    [Test]
    public async Task The_belt_taken_off_or_replaced_lets_its_cards_go()
    {
        var h = await Harness.New();
        await h.PutOn(0, 50);
        var off = await h.Characters.UnequipItemAsync(Harness.Name, ItemWearType.Belt);
        off.Character.BeltItemIds.Should().OnlyContain(id => id == 0);
        (await h.Stored()).Should().OnlyContain(id => id == 0);

        h = await Harness.New();
        await h.PutOn(0, 50);
        var replaced = await h.Characters.EquipItemAsync(Harness.Name, 70, ItemWearType.Belt);
        replaced.Displaced.Id.Should().Be(10);
        (await h.Stored()).Should().OnlyContain(id => id == 0);

        h = await Harness.New();
        await h.PutOn(0, 50);
        await h.Characters.EquipItemAsync(Harness.Name, 70, ItemWearType.Armor);
        (await h.Stored())[0].Should().Be(50, "another slot leaves the belt alone");
    }

    [Test]
    public async Task The_client_sees_the_belt_empty_when_the_belt_comes_off()
    {
        var h = await Harness.New();
        await h.PutOn(0, 50);
        h.Sent.Clear();
        var jobs = A.Fake<IJobResourceRepository>();
        A.CallTo(() => jobs.GetWearFields()).Returns(Array.Empty<JobWearFields>());
        var equipment = new EquipmentService(h.Characters, h.Stats, A.Fake<IItemWearCatalog>(),
            A.Fake<Navislamia.Game.Services.Interfaces.IPlayerVisibilityService>(), jobs);

        await equipment.UnequipAsync(h.Client, new GameActionPackets.PutoffItemRequest((sbyte)ItemWearType.Belt, 0));

        h.LastBelt.Should().OnlyContain(id => id == 0);
        h.Info.BeltSlotCount.Should().Be(0);
        BeltRules.Active(h.Info).Should().BeEmpty();
    }

    [Test]
    public async Task A_skill_learned_by_a_belt_creature_moves_the_master()
    {
        var h = await Harness.New();
        await h.PutOn(0, 50);
        var before = h.Stats.Compute(h.Info).Total.MaxHp;
        await using (var db = new TelecasterContext(h.Options))
        {
            db.SummonSkills.Add(new SummonSkillEntity { Id = 90, SummonId = 500, SkillId = 61003, Level = 1 });
            await db.SaveChangesAsync();
        }
        h.Sent.Clear();

        await h.Service.RefreshCardAsync(h.Client, 51);
        h.Sent.Should().BeEmpty("that card is not on the belt");
        await h.Service.RefreshCardAsync(h.Client, 50);

        h.Stats.Compute(h.Info).Total.MaxHp.Should().BeApproximately(before * 1.05f, 0.5f);
        h.Ids.Should().Contain((ushort)GamePackets.TM_SC_STAT_INFO);
    }

    [Test]
    public async Task Four_cards_cap_at_thirty_percent_plus_one_per_card_and_unlock_Pet_Stacker()
    {
        var h = await Harness.New();
        var before = h.Defence;
        lock (h.Info.SummonLock)
        {
            for (var i = 0; i < 4; i++)
            {
                h.Info.CreatureCards[50 + i] = new CreatureCard { ItemId = 50 + i, SummonCode = 2201 };
            }
        }

        var types = new[]
        {
            new TitleConditionType(3801001, TitleEvents.SummonPutOnBelt, new[] { 2, 0, 0 }, true, true),
            new TitleConditionType(3801002, TitleEvents.SummonPutOnBelt, new[] { 4, 0, 0 }, true, true)
        };
        var conditions = new[]
        {
            new TitleCondition(71, 1, 3801001, 1, false),
            new TitleCondition(71, 1, 3801002, 1, true)
        };
        var catalog = new TitleCatalog(new ProgressionResources
        {
            Titles = new[] { new TitleResource(71, 71, new short[8], new decimal[8], new decimal[8], false, "", "") },
            ConditionTypes = types,
            Conditions = conditions
        });
        var titles = new TitleService(h.Options, new CharacterGate(), catalog, h.Stats);

        await h.PutOn(0, 50);
        await h.PutOn(1, 51);
        (await titles.GetSheetAsync(h.Client)).Opened.Should().Equal(71);
        (await titles.GetSheetAsync(h.Client)).Owned.Should().BeEmpty();

        await h.PutOn(2, 52);
        await h.PutOn(3, 53);

        // Four 10% cards sum to 40%, capped at 30%, plus 1% per card = 34%.
        h.Defence.Should().BeApproximately(before * 1.34f, 0.01f);
        (await titles.GetSheetAsync(h.Client)).Owned.Should().Equal(71);
    }

    [Test]
    public async Task Parameter_amplifiers_feed_derived_stats_before_attribute_amplifiers_run()
    {
        var h = await Harness.New();
        var before = h.Stats.Compute(h.Info).Total;
        await using (var db = new TelecasterContext(h.Options))
        {
            db.SummonSkills.Add(new SummonSkillEntity { Id = 91, SummonId = 500, SkillId = StrengthSkill, Level = 3 });
            await db.SaveChangesAsync();
        }

        await h.PutOn(0, 50);
        var after = h.Stats.Compute(h.Info).Total;
        // StrengthSkill at level 3 gives +7% Strength (0.01 + 3*0.02), which raises AttackPointRight by 2.8 * deltaStr.
        after.Strength.Should().BeApproximately(before.Strength * 1.07f, 0.01f);
        after.AttackPointRight.Should().BeApproximately(before.AttackPointRight + 2.8f * (after.Strength - before.Strength), 0.05f);
        after.Defence.Should().BeApproximately(before.Defence * 1.10f, 0.01f);
    }

    [Test]
    public async Task The_client_sees_the_belt_empty_when_the_belt_is_replaced()
    {
        var h = await Harness.New();
        await h.PutOn(0, 50);
        h.Sent.Clear();
        var jobs = A.Fake<IJobResourceRepository>();
        A.CallTo(() => jobs.GetWearFields()).Returns(new[]
        {
            new JobWearFields(StatCatalogTestFactory.KnownJob, 1, 0)
        });
        var wear = A.Fake<IItemWearCatalog>();
        var fields = new ItemWearFields(BeltId, ItemWearType.Belt, 1, 0, 0,
            ItemRaceRestriction.Deva | ItemRaceRestriction.Asura | ItemRaceRestriction.Gaia,
            ItemJobRestriction.Fighter | ItemJobRestriction.Hunter | ItemJobRestriction.Magician | ItemJobRestriction.Summoner, 15);
        A.CallTo(() => wear.TryGetWearFields(BeltId, out fields)).Returns(true).AssignsOutAndRefParameters(fields);
        var equipment = new EquipmentService(h.Characters, h.Stats, wear,
            A.Fake<Navislamia.Game.Services.Interfaces.IPlayerVisibilityService>(), jobs);

        await equipment.EquipAsync(h.Client, new GameActionPackets.PutonItemRequest((sbyte)ItemWearType.Belt, 70, 0));

        h.LastBelt.Should().OnlyContain(id => id == 0);
        h.Info.BeltSlotCount.Should().Be(4, "the replacement belt opens its own slots");
        BeltRules.Active(h.Info).Should().BeEmpty();
    }

    [Test]
    public async Task The_frames_reach_the_belt()
    {
        var service = A.Fake<IBeltService>();
        byte[] Frame(GamePackets id, params byte[] payload)
        {
            var frame = new byte[7 + payload.Length];
            BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)frame.Length);
            BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(4), (ushort)id);
            frame[6] = (byte)frame.Take(6).Sum(b => b);
            payload.CopyTo(frame, 7);
            return frame;
        }

        var bytes = Frame(GamePackets.TM_CS_PUTON_CARD, 2, 50, 0, 0, 0).Concat(Frame(GamePackets.TM_CS_PUTOFF_CARD, 3)).ToArray();
        var connection = new StorageTestHarness.FrameConnection(bytes);
        var client = StorageTestHarness.NewGameClient(connection, beltService: service);
        StorageTestHarness.Session(client).CharacterHp = 1;
        StorageTestHarness.Session(client).CharacterHandle = 1;
        client.OnDataReceived(bytes.Length);
        await Task.Yield();

        A.CallTo(() => service.PutOnAsync(client, new GameActionPackets.PutonCardRequest(2, 50))).MustHaveHappenedOnceExactly();
        A.CallTo(() => service.PutOffAsync(client, 3)).MustHaveHappenedOnceExactly();
    }

    [Test]
    public void All_five_boss_cards_export_their_granted_skills()
    {
        BeltEquipmentCatalog.Skills(307010).Should().Equal(
            new AddedSkillEntry(3202, 1), new AddedSkillEntry(63008, 1), new AddedSkillEntry(3425, 1));
        BeltEquipmentCatalog.Skills(307014).Should().Equal(
            new AddedSkillEntry(2601, 2), new AddedSkillEntry(1891, 2), new AddedSkillEntry(3201, 2));
        BeltEquipmentCatalog.Skills(307015).Should().Equal(
            new AddedSkillEntry(3401, 1), new AddedSkillEntry(2621, 1),
            new AddedSkillEntry(61017, 2), new AddedSkillEntry(61015, 2), new AddedSkillEntry(61016, 2));
        BeltEquipmentCatalog.Skills(307021).Should().Equal(
            new AddedSkillEntry(1881, 1), new AddedSkillEntry(2682, 1));
        BeltEquipmentCatalog.Skills(307029).Should().Equal(
            new AddedSkillEntry(50401, 2));
    }

    [Test]
    public void BuildAddedSkillList_encodes_opcode_404_wire_format()
    {
        var frame = GameCharacterPackets.BuildAddedSkillList(0x12345678u, new[]
        {
            new AddedSkillEntry(3202, 1, false),
            new AddedSkillEntry(50401, -2, true)
        });

        frame.Length.Should().Be(7 + 6 + 2 * 6);
        BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(0, 4)).Should().Be((uint)frame.Length);
        BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(4, 2)).Should().Be((ushort)GamePackets.TM_SC_ADDED_SKILL_LIST);
        frame[6].Should().Be((byte)frame.Take(6).Sum(b => b));
        BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(7, 4)).Should().Be(0x12345678u);
        BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(11, 2)).Should().Be(2);

        BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(13, 4)).Should().Be(3202);
        frame[17].Should().Be(0);
        unchecked((sbyte)frame[18]).Should().Be(1);

        BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(19, 4)).Should().Be(50401);
        frame[23].Should().Be(1);
        unchecked((sbyte)frame[24]).Should().Be(-2, "404 encodes signed int8 deltas so removals subtract levels");
    }

    [Test]
    public void DiffAddedSkills_emits_signed_deltas_for_add_remove_and_swap()
    {
        var silex = new[] { new AddedSkillEntry(2601, 2), new AddedSkillEntry(1891, 2) };
        var likirus = new[] { new AddedSkillEntry(3202, 1), new AddedSkillEntry(2601, 1) };

        BeltRules.DiffAddedSkills(Array.Empty<AddedSkillEntry>(), silex).Should().Equal(silex);
        BeltRules.DiffAddedSkills(silex, Array.Empty<AddedSkillEntry>()).Should().Equal(
            new AddedSkillEntry(2601, -2), new AddedSkillEntry(1891, -2));
        BeltRules.DiffAddedSkills(silex, likirus).Should().Equal(
            new AddedSkillEntry(2601, -1), new AddedSkillEntry(1891, -2), new AddedSkillEntry(3202, 1));
        BeltRules.DiffAddedSkills(silex, silex).Should().BeEmpty();
    }

    [Test]
    public async Task Boss_card_with_skills_sends_404_grants_effective_levels_and_clears_on_putoff()
    {
        const int skillBossId = 307010; // Likirus: 3202 Lv1, 63008 Lv1, 3425 Lv1
        var h = await Harness.New();
        await using (var db = new TelecasterContext(h.Options))
        {
            db.Items.Add(new ItemEntity
            {
                Id = 62, CharacterId = 1, ItemResourceId = skillBossId, Amount = 1, Idx = 9,
                WearInfo = ItemWearType.None, EtherealDurability = 590000
            });
            await db.SaveChangesAsync();
        }

        // Register 307010 in the harness catalogs.
        var items = A.Fake<IItemMatchCatalog>();
        var bossMatch = new ItemMatchFields(skillBossId, ItemGroup.EquipmentOnBelt, ItemType.Etc, 5, ItemWearType.None)
            { Mix = new ItemMixFields(0, 0, 0, 0, 590000, 0, 0, 0, 0, 0, 0) };
        var beltMatch = new ItemMatchFields(BeltId, ItemGroup.Belt, ItemType.Belt, 1, ItemWearType.Belt)
            { Mix = ItemMixFields.Empty };
        A.CallTo(() => items.TryGetFields(skillBossId, out bossMatch)).Returns(true).AssignsOutAndRefParameters(bossMatch);
        A.CallTo(() => items.TryGetFields(BeltId, out beltMatch)).Returns(true).AssignsOutAndRefParameters(beltMatch);
        var wear = A.Fake<IItemWearCatalog>();
        var bossWear = new ItemWearFields(skillBossId, ItemWearType.None, 5, 0, 0,
            ItemRaceRestriction.Deva | ItemRaceRestriction.Asura | ItemRaceRestriction.Gaia,
            ItemJobRestriction.Fighter | ItemJobRestriction.Hunter | ItemJobRestriction.Magician | ItemJobRestriction.Summoner, 0);
        A.CallTo(() => wear.TryGetWearFields(skillBossId, out bossWear)).Returns(true).AssignsOutAndRefParameters(bossWear);
        var itemStats = A.Fake<IItemStatCatalog>();
        A.CallTo(() => itemStats.GetBeltSlots(A<ItemEntity>.That.Matches(i => i.ItemResourceId == BeltId))).Returns(4);
        var casts = A.Fake<ISkillCastService>();

        var service = new BeltService(h.Characters, h.Stats, A.Fake<ISkillPassiveCatalog>(), itemStats, items, wear,
            h.Titles, casts);

        h.Info.LearnedSkills[3202] = 3;
        h.Sent.Clear();

        await service.PutOnAsync(h.Client, new GameActionPackets.PutonCardRequest(0, 62));

        BeltRules.EffectiveSkillLevel(h.Info, 3202).Should().Be(4, "learned 3 + Likirus +1");
        BeltRules.EffectiveSkillLevel(h.Info, 63008).Should().Be(1, "unlearned 0 + Likirus +1");
        BeltRules.EffectiveSkillLevel(h.Info, 3425).Should().Be(1);
        h.Sent.Any(frame =>
            BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(4, 2)) == (ushort)GamePackets.TM_SC_ADDED_SKILL_LIST
            && BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(11, 2)) == 3).Should().BeTrue();

        // Exhausted or out-of-level boss card stops granting skills.
        h.Info.CharacterLevel = 10; // below rank 5 floor (100)
        BeltRules.EffectiveSkillLevel(h.Info, 63008).Should().Be(0);
        BeltRules.EffectiveSkillLevel(h.Info, 3202).Should().Be(3);
        h.Info.CharacterLevel = 100;

        // Taking the card off sends signed negative deltas (-1) in 404 and turns off auras of lost skills.
        h.Sent.Clear();
        await service.PutOffAsync(h.Client, 0);

        BeltRules.EffectiveSkillLevel(h.Info, 63008).Should().Be(0);
        BeltRules.EffectiveSkillLevel(h.Info, 3202).Should().Be(3);
        var removalFrame = h.Sent.Single(frame =>
            BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(4, 2)) == (ushort)GamePackets.TM_SC_ADDED_SKILL_LIST);
        BinaryPrimitives.ReadUInt16LittleEndian(removalFrame.AsSpan(11, 2)).Should().Be(3);
        unchecked((sbyte)removalFrame[18]).Should().Be(-1);
        unchecked((sbyte)removalFrame[24]).Should().Be(-1);
        unchecked((sbyte)removalFrame[30]).Should().Be(-1);
        A.CallTo(() => casts.TurnOffAurasOf(h.Client, A<IReadOnlyCollection<int>>.That.Matches(
            ids => ids.Contains(63008) && ids.Contains(3425) && !ids.Contains(3202)))).MustHaveHappenedOnceExactly();
    }

    [Test]
    public void Active_boss_card_skill_can_be_cast_and_passive_boss_skill_raises_stats()
    {
        const int buffSkill = 2601;
        const int buffState = 12601;
        var fields = new CastableBuffFields(buffSkill, SkillCastKind.Buff, buffState, 0, new decimal[20],
            60, 0, 2, 0, 10, 0, 0, 0, 0, 0, 0, 0, EffectType: 301, Target: 1, CastRange: 20, ValidRange: 0, UseOnSelf: true);
        var buffCatalog = A.Fake<IBuffCatalog>();
        A.CallTo(() => buffCatalog.TryGet(buffSkill, out fields)).Returns(true).AssignsOutAndRefParameters(fields);
        var stateCatalog = A.Fake<IStateCatalog>();
        A.CallTo(() => stateCatalog.Exists(buffState)).Returns(true);
        var passives = A.Fake<ISkillPassiveCatalog>();
        A.CallTo(() => passives.Resolve(1891, 2, A<ItemType?>._, A<bool>._))
            .Returns(new[] { new StatEffect(StatTarget.MaxHp, 500, false) });
        var stats = new StatService(StatCatalogTestFactory.Create(), A.Fake<IItemStatCatalog>(), passives, stateCatalog);

        var casts = new SkillCastService(buffCatalog, stats, stateCatalog,
            new MonsterWorldState(A.Fake<IMonsterResourceRepository>(), Options.Create(new MonsterSpawnOptions())),
            A.Fake<ICombatService>(), A.Fake<IFieldPropCatalog>(), A.Fake<IWarpService>(), runTicks: false);

        var client = StorageTestHarness.NewGameClient(new StorageTestHarness.FrameConnection(Array.Empty<byte>()));
        var info = StorageTestHarness.Session(client);
        info.CharacterHandle = 1;
        info.CharacterName = "BossUser";
        info.CharacterLevel = 120;
        info.CharacterJob = StatCatalogTestFactory.KnownJob;
        info.CharacterHp = 1000;
        info.CharacterMp = 500;
        info.BeltSlotCount = 4;

        var baseMaxHp = stats.Compute(info).Total.MaxHp;

        // Without Rakhaus (307014): skill 2601 cannot be cast.
        casts.Cast(client, new GameActionPackets.SkillRequest(buffSkill, 1, 1, 0, 0, 0, 0, 2));
        info.ActiveBuffs.Should().BeEmpty();

        // Equip Rakhaus (307014): grants 2601 Lv2 (active) and 1891 Lv2 (passive +500 MaxHP).
        info.BeltCards = new[]
        {
            new BeltCard(62, true)
            {
                MinLevel = 100,
                AddedSkills = BeltEquipmentCatalog.Skills(307014)
            }
        };
        stats.RefreshPassives(info);
        stats.Compute(info).Total.MaxHp.Should().BeApproximately(baseMaxHp + 500f, 0.01f);

        casts.Cast(client, new GameActionPackets.SkillRequest(buffSkill, 1, 1, 0, 0, 0, 0, 2));
        info.ActiveBuffs.Should().Contain(b => b.StateId == buffState);
    }
}
