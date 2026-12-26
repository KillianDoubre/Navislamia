using System;
using System.Linq;
using FakeItEasy;
using FluentAssertions;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Services.Stats;
using NUnit.Framework;

namespace Tests.Game;

/// <summary>The passives of the advanced and master classes, on the Epic 7 <c>SkillResource</c> rows.</summary>
[TestFixture]
public class SkillPassiveMasterTests
{
    private static decimal[] Vars(params double[] values) =>
        values.Select(v => (decimal)v).Concat(Enumerable.Repeat(0m, 20)).Take(20).ToArray();

    private static SkillPassiveCatalog Catalog(params SkillPassiveFields[] rows)
    {
        var repository = A.Fake<ISkillResourceRepository>();
        A.CallTo(() => repository.GetStatPassives()).Returns(rows);
        return new SkillPassiveCatalog(repository);
    }

    private static SkillPassiveFields Row(int id, int effect, params double[] values) =>
        new(id, effect, Vars(values), SkillWeaponFlag.None, true);

    private static void ShouldBe(StatEffect effect, StatTarget target, float value, bool percent)
    {
        effect.Target.Should().Be(target);
        effect.Value.Should().BeApproximately(value, 0.0001f);
        effect.IsPercent.Should().Be(percent);
    }

    [Test]
    public void Parameter_increase_reads_its_three_kinds_of_triplets()
    {
        // 21109: block defence +90 per level and perfect block +1 per level.
        var effects = Catalog(Row(21109, 3, 0, 0, 0, 262144, 0, 90, 512, 0, 1)).Resolve(21109, 3, null);

        effects.Should().HaveCount(2);
        ShouldBe(effects[0], StatTarget.BlockDefence, 270f, false);
        ShouldBe(effects[1], StatTarget.PerfectBlock, 3f, false);
    }

    [Test]
    public void Parameter_amplification_gives_ratios_and_percent_points_to_the_defence_flags()
    {
        // 31110: both attacks +3 % per level, both defences ignored by 1 % + 7 % per level.
        var effects = Catalog(Row(31110, 4, 384, 0, 0.03, 0, 0, 0, 3072, 0.01, 0.07)).Resolve(31110, 2, null);

        effects.Should().HaveCount(4);
        ShouldBe(effects[0], StatTarget.AttackPointRight, 0.06f, true);
        ShouldBe(effects[1], StatTarget.MagicPoint, 0.06f, true);
        ShouldBe(effects[2], StatTarget.PhysicalDefIgnoreRatio, 15f, false);
        ShouldBe(effects[3], StatTarget.MagicalDefIgnoreRatio, 15f, false);
    }

    [Test]
    public void Weapon_training_amplifies_with_its_weapon_only()
    {
        // 1157: attack speed +1 % per level.
        var catalog = Catalog(new SkillPassiveFields(1157, 31001, Vars(0, 0, 0, 0.01), SkillWeaponFlag.Spear, false));

        ShouldBe(catalog.Resolve(1157, 5, ItemType.TwohandSpear).Single(), StatTarget.AttackSpeed, 0.05f, true);
        catalog.Resolve(1157, 5, ItemType.Dagger).Should().BeEmpty();
        catalog.Resolve(1157, 5, null).Should().BeEmpty();
    }

    [Test]
    public void Extension_amplifiers_are_per_level_values()
    {
        // 1451: cool time speed -2 % per level.
        ShouldBe(Catalog(Row(1451, 31003, 0, 0, 0, 0, 0, 0, 0, 0, 0, -0.02)).Resolve(1451, 4, null).Single(),
            StatTarget.CoolTimeSpeed, -0.08f, true);
    }

    [Test]
    public void Weapon_mastery_also_gives_accuracy_magic_attack_and_critical()
    {
        // 21118 Mace Mastery and 21119.
        var catalog = Catalog(Row(21118, 10001, 0, 30, 0, 0, 0, 0, 0, 120), Row(21119, 10001, 0, 30, 0, 0, 0, 0, 0, 0, 0, 1.5));

        catalog.Resolve(21118, 2, null).Should().Equal(
            new StatEffect(StatTarget.AttackPointRight, 60f, false), new StatEffect(StatTarget.MagicPoint, 240f, false));
        catalog.Resolve(21119, 2, null).Should().Equal(
            new StatEffect(StatTarget.AttackPointRight, 60f, false), new StatEffect(StatTarget.Critical, 3f, false));
    }

    [Test]
    public void Armor_mastery_protects_whoever_wears_an_armour()
    {
        // 1201 and its Gaia twin carry no effect type: the official server knows them by their ids.
        var repository = A.Fake<ISkillResourceRepository>();
        A.CallTo(() => repository.GetSkillRows(A<IReadOnlyCollection<int>>.That.Contains(1201))).Returns(new[] { ById(1201, 4), ById(1202, 4), ById(1881, 7) });
        var catalog = new SkillPassiveCatalog(repository);
        var armored = new PassiveWearer(null, false, null, Armored: true);

        ShouldBe(catalog.Resolve(1201, armored, 5).Single(), StatTarget.Defence, 20f, false);
        ShouldBe(catalog.Resolve(1202, armored, 1).Single(), StatTarget.Defence, 4f, false);
        catalog.Resolve(1201, 5, null).Should().BeEmpty("no armour is worn");
        catalog.Resolve(1881, armored, 1).Should().BeEmpty("a rule, not a stat");
        catalog.FirstVar(1881).Should().Be(7m);
        catalog.FirstVar(1201).Should().Be(0m);
    }

    private static CastableSkillRow ById(int id, double first) =>
        new(id, 0, false, 41, 0, 0, Vars(first), 0, 0m, 0, 0, 0, 0, 0m, 0m, 0m, 0m, 0m, 1);

    [Test]
    public void Armor_mastery_needs_its_class_of_armor()
    {
        // 40281: magician armour, max MP +5 %.
        var catalog = Catalog(Row(40281, 10010, 203, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0.05),
            Row(40221, 10010, 201, 0, 0, 0, 0, 0.05));

        ShouldBe(catalog.Resolve(40281, new PassiveWearer(null, false, ItemType.MagicianArmor), 1).Single(), StatTarget.MaxMp, 0.05f, true);
        catalog.Resolve(40281, new PassiveWearer(null, false, ItemType.FighterArmor), 1).Should().BeEmpty();
        catalog.Resolve(40281, 1, null).Should().BeEmpty("no armour is worn");
        ShouldBe(catalog.Resolve(40221, new PassiveWearer(null, false, ItemType.FighterArmor), 1).Single(), StatTarget.MaxHp, 0.05f, true);
    }

    [Test]
    public void Increase_stat_follows_the_official_order_of_the_stats()
    {
        // 40905 vitality, 40904 agility, 40906 dexterity.
        var catalog = Catalog(Row(40905, 10015, 0, 0, 0, 1), Row(40904, 10015, 0, 0, 0, 0, 0, 1), Row(40906, 10015, 0, 0, 0, 0, 0, 0, 0, 1));

        ShouldBe(catalog.Resolve(40905, 7, null).Single(), StatTarget.Vitality, 7f, false);
        ShouldBe(catalog.Resolve(40904, 7, null).Single(), StatTarget.Agility, 7f, false);
        ShouldBe(catalog.Resolve(40906, 7, null).Single(), StatTarget.Dexterity, 7f, false);
    }

    [TestCase(32301, ParamSource.Self)]
    [TestCase(32302, ParamSource.Master)]
    [TestCase(32303, ParamSource.Summon)]
    [TestCase(32304, ParamSource.MainSummon)]
    public void Parameter_based_passives_read_two_sets(int effect, ParamSource source)
    {
        // 21507's shape: STR from STR and INT from INT, 2.5 % per level.
        var catalog = Catalog(Row(21507, effect, 1, 0, 0.025, 0, 0, 0, 16, 0, 0.025, 0, 0, 0, 1, 0, 16));

        catalog.Resolve(21507, 4, null).Should().BeEmpty("it is no fixed bonus");
        catalog.ResolveParamBased(21507, 4).Should().Equal(
            new ParamBasedEffect(source, 1, 0, 1, 0.1f, 0, 0f), new ParamBasedEffect(source, 16, 0, 16, 0.1f, 0, 0f));
        catalog.ResolveParamBased(21507, 0).Should().BeEmpty();
    }

    [Test]
    public void A_passive_bound_to_states_only_counts_under_one_of_them()
    {
        // 41527: HP regeneration +50 % per level under 164001, 164002 or 164003.
        var catalog = Catalog(Row(41527, 32292, 16777216, 0, 0.5, 0, 0, 0, 0, 0, 0, 0, 0, 0, 164001, 164002, 164003));

        catalog.Resolve(41527, 2, null).Should().BeEmpty();
        catalog.ResolveWhile(41527, 2, new[] { 5 }).Should().BeEmpty();
        ShouldBe(catalog.ResolveWhile(41527, 2, new[] { 5, 164002 }).Single(), StatTarget.HpRegenPoint, 1f, true);
    }

    [Test]
    public void The_creature_item_expert_gives_four_ratios()
    {
        var catalog = Catalog(Row(44002, 10046, 0.9, 0.8, 0.7, 0.6));

        catalog.ItemExpert(44002).Should().Be(new CreatureItemRatios(0.9f, 0.8f, 0.7f, 0.6f));
        catalog.ItemExpert(1).Should().BeNull();
    }

    [Test]
    public void The_rules_that_are_no_stat_keep_their_row()
    {
        var catalog = Catalog(Row(21419, 32171, 0, 0, 0, 0, 0, 0, 0, 0, -0.1, 1));

        var passive = catalog.ResolveRule(21419, 3, default);
        passive.Should().NotBeNull();
        passive!.EffectType.Should().Be(32171);
        passive.PerLevel(7).Should().BeApproximately(-0.3f, 0.0001f);
        catalog.ResolveRule(21419, 0, default).Should().BeNull();
    }
}
