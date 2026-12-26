using System;
using System.Collections.Generic;
using System.Linq;
using FakeItEasy;
using FluentAssertions;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Creatures;
using Navislamia.Game.Services.Interfaces;
using Navislamia.Game.Services.Stats;
using NUnit.Framework;

namespace Tests.Game;

/// <summary>What a creature's stats read besides itself: its gear, its own passives, and its master.</summary>
public partial class CreatureTests
{
    private const int Weapon = 9001;
    private const int Armour = 9002;

    private sealed class StatScene
    {
        public readonly Harness H = new();
        public readonly IStatService Stats = A.Fake<IStatService>();
        public readonly CreatureService Service;
        public CreatureCard Card => H.Info.CreatureCards[60];
        public StatBlock Block => H.Info.Summons.Single().Stats;

        public StatScene(params SkillPassiveFields[] passives)
        {
            var itemStats = A.Fake<IItemStatCatalog>();
            A.CallTo(() => itemStats.GetEffects(Weapon)).Returns(new[]
            {
                new StatEffect(StatTarget.AttackPointRight, 100f, false), new StatEffect(StatTarget.MagicPoint, 100f, false),
                new StatEffect(StatTarget.AccuracyRight, 40f, false), new StatEffect(StatTarget.MaxStamina, 500f, false)
            });
            A.CallTo(() => itemStats.GetEffects(Armour)).Returns(new[] { new StatEffect(StatTarget.Defence, 100f, false) });
            var match = A.Fake<IItemMatchCatalog>();
            ItemMatchFields fields;
            A.CallTo(() => match.TryGetFields(Armour, out fields)).Returns(true).AssignsOutAndRefParametersLazily(
                (long _, ItemMatchFields _) => new object[] { new ItemMatchFields(Armour, ItemGroup.Armor, ItemType.MagicianArmor, 1, ItemWearType.Armor) });
            Service = new CreatureService(Growing(), H.Characters, H.World, H.Combat, new SummonWorldService(H.Players),
                H.Players, random: new SequenceRandom(0), runTicks: false, passives: SummonPassives(passives),
                itemStats: itemStats, itemMatch: match, stats: Stats, growth: new ItemGrowthCatalog(Array.Empty<ItemEffectFields>()));
            Bind(H);
        }

        public StatBlock With(Action change)
        {
            if (!H.Info.Summons.Any()) Service.Summon(H.Client, 60);
            change();
            Service.RefreshSummonStats(H.Client);
            return Block;
        }
    }

    /// <summary>The test catalogue with an experience curve: without one a creature is at its limit already.</summary>
    private static CreatureCatalog Growing()
    {
        var options = new Navislamia.Configuration.Options.CreatureCatalogOptions
        {
            SummonExp = Enumerable.Range(1, 200).Select(level => level * 1_000_000L).ToList()
        };
        options.Summons.Add(new Navislamia.Configuration.Options.SummonResourceOptions { Id = SummonId, Form = 1, CardId = CardId,
            StatId = 1, RunSpeed = 100, AttackRange = 0.2f, Size = 3.3f, Scale = 1f, Stats = new float[] { 50, 60, 30, 20, 40, 30, 20 } });
        return new CreatureCatalog(Microsoft.Extensions.Options.Options.Create(options));
    }

    private static SkillPassiveFields Passive(int id, int effect, params double[] vars) =>
        new(id, effect, vars.Select(v => (decimal)v).Concat(new decimal[20 - vars.Length]).ToArray(), SkillWeaponFlag.None, true);

    [Test]
    public void The_gear_of_a_creature_counts_until_it_is_worn_out_and_an_expert_wears_it_better()
    {
        var scene = new StatScene(Passive(44002, 10046, 1.5, 0.5, 2, 1));
        var bare = scene.With(() => { });
        var (attack, magic, defence, accuracy, sp) = (bare.AttackPointRight, bare.MagicPoint, bare.Defence, bare.AccuracyRight, bare.MaxSp);

        var worn = scene.With(() => scene.Card.Equipment.AddRange(new[]
            { new SummonWornItem(70, Weapon, 0, 0), new SummonWornItem(71, Armour, 2, 0) }));
        (worn.AttackPointRight - attack).Should().BeApproximately(100, 1);
        (worn.Defence - defence).Should().BeApproximately(100, 1);
        (worn.MaxSp - sp).Should().BeApproximately(500, 1, "the stamina of an item is a creature's SP");

        var expert = scene.With(() => scene.Card.Skills[44002] = 1);
        (expert.AttackPointRight - attack).Should().BeApproximately(150, 1);
        (expert.MagicPoint - magic).Should().BeApproximately(50, 1);
        (expert.Defence - defence).Should().BeApproximately(200, 1);
        (expert.AccuracyRight - accuracy).Should().BeApproximately(40, 1, "the four ratios touch nothing else");

        scene.With(() =>
        {
            for (var i = 0; i < 2; i++) scene.Card.Equipment[i] = scene.Card.Equipment[i] with { Exhausted = true };
        }).AttackPointRight.Should().BeApproximately(attack, 1);
    }

    [Test]
    public void The_states_of_what_a_creature_wears_are_its_own_until_the_piece_is_worn_out()
    {
        const int strikes = 19999999; // its effect is a state of kind 26, in the shipped table
        var scene = new StatScene();
        scene.With(() => { });
        scene.H.Info.Summons.Single().Entry.GearStates.Should().BeEmpty();

        scene.With(() => scene.Card.Equipment.Add(new SummonWornItem(70, strikes, 0, 0, Worn: new WornItem(strikes, 1, 0))));
        scene.H.Info.Summons.Single().Entry.GearStates.Should().ContainSingle().Which.Rule.EffectType.Should().Be(26);
        scene.H.Info.GearStates.Should().BeEmpty("the master does not wear it");

        scene.With(() => scene.Card.Equipment[0] = scene.Card.Equipment[0] with { Exhausted = true });
        scene.H.Info.Summons.Single().Entry.GearStates.Should().BeEmpty();
    }

    [Test]
    public void An_armour_mastery_of_a_creature_needs_the_armour()
    {
        var scene = new StatScene(Passive(40281, 10010, 203, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0.5));
        var bare = scene.With(() => scene.Card.Skills[40281] = 1).MaxMp;
        scene.With(() => scene.Card.Equipment.Add(new SummonWornItem(71, Armour, 2, 0))).MaxMp.Should().BeApproximately(bare * 1.5f, 1);
        scene.With(() => scene.Card.Equipment[0] = scene.Card.Equipment[0] with { Exhausted = true }).MaxMp.Should().BeApproximately(bare, 1);
    }

    [Test]
    public void A_master_lends_a_part_of_its_own_strength_or_of_the_creatures()
    {
        // 10 % per level: the master's strength onto the creature's, then the creature's attack onto its own defence.
        const int strength = 1, attack = 1 << 7, defence = 1 << 9;
        var scene = new StatScene(Passive(50001, 32302, strength, 0, 0.1, 0, 0, 0, 0, 0, 0, 0, 0, 0, strength),
            Passive(50002, 32303, defence, 0, 0.1, 0, 0, 0, 0, 0, 0, 0, 0, 0, attack));
        A.CallTo(() => scene.Stats.Compute(A<ConnectionInfo>._)).Returns(new CharacterStatResult(new StatBlock { Strength = 500 }, new StatBlock()));
        var bare = scene.With(() => { });
        var (str, def, atk) = (bare.Strength, bare.Defence, bare.AttackPointRight);

        scene.With(() => scene.H.Info.LearnedSkills[50001] = 2).Strength.Should().BeApproximately(str + 100, 1);
        scene.With(() => { scene.H.Info.LearnedSkills.Clear(); scene.H.Info.LearnedSkills[50002] = 1; }).Defence
            .Should().BeApproximately(def + atk * 0.1f, 2);
    }

    [Test]
    public void A_worn_out_piece_of_a_creature_stops_counting_at_once()
    {
        var scene = new StatScene();
        var bare = scene.With(() => { }).AttackPointRight;
        scene.With(() => scene.Card.Equipment.Add(new SummonWornItem(70, Weapon, 0, 0)));

        scene.Service.OnEquipmentDurabilityChanged(scene.H.Client, new[] { new ItemEntity { Id = 99, ItemResourceId = Weapon } });
        scene.Block.AttackPointRight.Should().BeApproximately(bare + 100, 1, "another item");

        var piece = new ItemEntity { Id = 70, ItemResourceId = Armour, WearInfo = ItemWearType.Weapon };
        scene.Service.OnEquipmentDurabilityChanged(scene.H.Client, new[] { piece });
        scene.Card.Equipment.Single().ResourceId.Should().Be(Armour, "the row it was read from");
        scene.Block.AttackPointRight.Should().BeApproximately(bare, 1);
    }

    [Test]
    public void A_creature_left_in_its_card_learns_only_with_its_masters_skill()
    {
        var scene = new StatScene();
        var info = scene.H.Info;
        info.CharacterLevel = 50;
        info.CreatureCards[61] = new CreatureCard { ItemId = 61, Code = CardId, Amount = 1, SummonId = 10, SummonCode = SummonId,
            SummonName = "Rested", Flag = CreatureRules.WithSummonFlag(ItemFlag.None), Level = 1 };
        info.CreatureCards[62] = new CreatureCard { ItemId = 62, Code = CardId, Amount = 1, SummonId = 11, SummonCode = SummonId,
            SummonName = "Unformed", Flag = CreatureRules.WithSummonFlag(ItemFlag.None), Level = 1 };
        info.SummonSlots = new long[] { 60, 61, 0, 0, 0, 0 };
        scene.With(() => { });
        long Exp(long card) => info.CreatureCards[card].Exp;

        scene.Service.OnExperienceGained(scene.H.Client, 100);
        (Exp(60), Exp(61), Exp(62)).Should().Be((100, 0, 0));

        info.RulePassives = new[] { new ActivePassive(1821, 32001, new decimal[] { 0.5m, 0, 0.2m, 0 }, 1) };
        scene.Service.OnExperienceGained(scene.H.Client, 100);
        (Exp(60), Exp(61), Exp(62)).Should().Be((250, 20, 0));

        info.CreatureCards[61].Level = 50;
        scene.Service.OnExperienceGained(scene.H.Client, 100);
        Exp(61).Should().Be(20, "never past its master");
    }
}
