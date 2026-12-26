using System;
using FluentAssertions;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Buffs;
using Navislamia.Game.Services.Progression;
using NUnit.Framework;

namespace Tests.Game;

/// <summary>
/// The EF_MISC savers of a kill (<c>StructPlayer::AddExp</c>): the growth potion (<c>m_bSuperSave</c>, line 4), the
/// creature cracker (<c>m_eSummonStaminaSaveType</c>, line 3) and the premium PC bang rule of the stamina bonus.
/// </summary>
[TestFixture]
public class ExpSaverBonusTests
{
    private const int Level = 5;
    private const int EnoughStamina = 100_000;

    [Test]
    public void A_growth_potion_works_only_inside_its_level_range_from_the_2012_binary()
    {
        ExpSavers.IsSuperSave(4102, 1).Should().BeTrue();
        ExpSavers.IsSuperSave(4102, 130).Should().BeTrue();
        ExpSavers.IsSuperSave(4102, 131).Should().BeFalse();
        ExpSavers.IsSuperSave(4110, 120).Should().BeFalse();
        ExpSavers.IsSuperSave(4110, 140).Should().BeTrue();
        ExpSavers.IsSuperSave(4111, 131).Should().BeTrue();
        ExpSavers.IsSuperSave(4112, 160).Should().BeTrue();
        ExpSavers.IsSuperSave(4113, 121).Should().BeTrue();
        ExpSavers.IsSuperSave(4113, 161).Should().BeFalse();
        ExpSavers.IsSuperSave(4116, 160).Should().BeFalse("SUPER_SAVE_5 is not in the 2012-11 server");
        ExpSavers.IsSuperSave(ExpSavers.StaminaSave, 50).Should().BeFalse();
    }

    [Test]
    public void A_growth_potion_adds_twice_the_gain_on_its_own_line()
    {
        var reward = MonsterRewardBonuses.Apply(100, 10, 0, Level, 1m, false, 0m, out var lines, superSave: true);

        reward.Should().Be(new BonusReward(300, 30, 0));
        lines.Should().Equal(new BonusLine(MonsterRewardBonuses.BonusSuperSave, 200, 200, 20));
    }

    [Test]
    public void The_lines_follow_the_official_order_and_share_the_gain_after_the_pc_bang()
    {
        var reward = MonsterRewardBonuses.Apply(100, 10, EnoughStamina, Level, 1m, false, 0m, out var lines,
            pcBangRate: 0.1m, inGameRate: 0.5m, pcBangMode: 1, superSave: true);

        reward.Exp.Should().Be(495, "100 x 1.1 x (1 + 1 + 2 + 0.5)");
        lines.Should().Equal(
            new BonusLine(MonsterRewardBonuses.BonusPcBang, 10, 10, 1),
            new BonusLine(MonsterRewardBonuses.BonusStamina, 100, 110, 11),
            new BonusLine(MonsterRewardBonuses.BonusSuperSave, 200, 220, 22),
            new BonusLine(MonsterRewardBonuses.BonusInGame, 50, 55, 5));
    }

    [Test]
    public void A_premium_pc_bang_neither_grants_nor_spends_stamina_unless_the_rule_allows_it()
    {
        var reward = MonsterRewardBonuses.Apply(100, 10, EnoughStamina, Level, 1m, false, 0m, out var lines,
            pcBangRate: 1.2m, pcBangMode: 2);

        reward.Should().Be(new BonusReward(220, 22, EnoughStamina));
        lines.Should().Equal(new BonusLine(MonsterRewardBonuses.BonusPremiumPcBang, 120, 120, 12));

        var saver = MonsterRewardBonuses.Apply(100, 10, 0, Level, 1m, false, 0m, out _, staminaSave: true,
            pcBangRate: 1.2m, pcBangMode: 2);
        saver.Exp.Should().Be(220, "the stamina saver lives in the same skipped block");

        var allowed = MonsterRewardBonuses.Apply(100, 10, EnoughStamina, Level, 1m, false, 0m, out lines,
            pcBangRate: 1.2m, pcBangMode: 2, staminaInPremiumPcBang: true);
        allowed.Exp.Should().Be(440);
        allowed.Stamina.Should().BeLessThan(EnoughStamina);
        lines.Should().HaveCount(2);
    }

    [Test]
    public void A_growth_potion_still_applies_in_a_premium_pc_bang()
    {
        MonsterRewardBonuses.Apply(100, 10, 0, Level, 1m, false, 0m, out _, pcBangRate: 1.2m, pcBangMode: 2,
            superSave: true).Exp.Should().Be(660, "100 x 2.2 x (1 + 2)");
    }

    [Test]
    public void The_cracker_kind_and_which_creatures_take_its_bonus()
    {
        ExpSavers.SummonSaveOf(ExpSavers.CrackerWithoutPenalty).Should().Be(SummonStaminaSave.WithoutPenalty);
        ExpSavers.SummonSaveOf(ExpSavers.CrackerWithPenalty).Should().Be(SummonStaminaSave.WithPenalty);
        ExpSavers.SummonSaveOf(4102).Should().Be(SummonStaminaSave.None);

        ExpSavers.SummonTakesBonus(SummonStaminaSave.None, 1, 10).Should().BeFalse();
        ExpSavers.SummonTakesBonus(SummonStaminaSave.WithoutPenalty, 12, 10).Should().BeTrue();
        ExpSavers.SummonTakesBonus(SummonStaminaSave.WithPenalty, 9, 10).Should().BeTrue();
        ExpSavers.SummonTakesBonus(SummonStaminaSave.WithPenalty, 10, 10).Should().BeFalse();

        ExpSavers.SummonBonus(101, 0.5m).Should().Be(50, "__int64 x float, truncated");
        ExpSavers.SummonBonus(-5, 0.5m).Should().Be(0);
    }

    [Test]
    public void The_savers_are_read_from_the_live_states()
    {
        var client = StorageTestHarness.NewGameClient(new StorageTestHarness.FrameConnection(Array.Empty<byte>()));
        var info = StorageTestHarness.Session(client);
        info.CharacterLevel = 50;
        ExpSavers.From(info).Should().Be(default(ExpSavers.Active));

        lock (info.BuffLock)
        {
            info.ActiveBuffs.Add(new ActiveBuff(1, 4102, 0, 1, 0, unchecked(ServerClock.Now + 360_000)));
            info.ActiveBuffs.Add(new ActiveBuff(2, ExpSavers.StaminaSave, 0, 1, 0, 0));
            info.ActiveBuffs.Add(new ActiveBuff(3, ExpSavers.CrackerWithPenalty, 0, 1, 0, unchecked(ServerClock.Now - 100)));
        }

        ExpSavers.From(info).Should().Be(new ExpSavers.Active(true, true, SummonStaminaSave.None),
            "the cracker has expired");

        info.CharacterLevel = 131;
        ExpSavers.From(info).SuperSave.Should().BeFalse("4102 stops at level 130");
    }
}
