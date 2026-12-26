using System.Linq;
using FluentAssertions;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Services.Buffs;

namespace Tests.Game;

/// <summary>The enhancement of a bound skill card, folded into the constants of its spell, and what an aura costs and puts.</summary>
[TestFixture]
public class SkillEnhancementTests
{
    private static decimal[] Vars(params (int Index, decimal Value)[] values)
    {
        var vars = new decimal[20];
        foreach (var (index, value) in values) vars[index] = value;
        return vars;
    }

    [Test]
    public void Without_a_card_nothing_changes()
    {
        var skill = new CastableBuffFields { EffectType = 30001, Vars = Vars((0, 1), (10, 5)), CostMp = 40 };
        SkillEnhancement.Apply(skill, 0).Should().Be(skill);
    }

    [Test]
    public void The_damage_cost_and_delays_follow_the_enhancement()
    {
        var skill = new CastableBuffFields
        {
            EffectType = 30001, Vars = Vars((0, 1.8m), (1, 0.1m), (3, 14), (10, 0.1m), (11, 70)), CostMp = 100, HitBonus = 1, HateBasic = 10,
            DelayCast = 2, DelayCastPerSkl = 1, DelayCooltime = 30, DelayCooltimePerSkl = 2, StateLevelBase = 1, StateSecond = 20,
            PerEnhance = new SkillEnhanceSteps(-10, -0.1m, -0.05m, 1, 5, 2, 3)
        };

        var strong = SkillEnhancement.Apply(skill, 4);

        (strong.Vars[0], strong.Vars[2], strong.Vars[3]).Should().Be((2.2m, 280m, 14m));
        (strong.CostMp, strong.HitBonus, strong.HateBasic, strong.StateLevelBase, strong.StateSecond).Should().Be((60, 9, 22, 5, 40m));
        (strong.DelayCast, strong.DelayCastPerSkl).Should().Be((1.2m, 0.6m), "the whole cast delay shrinks");
        (strong.DelayCooltime, strong.DelayCooltimePerSkl).Should().Be((24m, 2m), "the part of the cool time per level stays");
        skill.Vars[0].Should().Be(1.8m, "the catalogue is shared");
    }

    [Test]
    public void An_untimed_state_stays_untimed_and_a_delay_never_goes_below_zero()
    {
        var skill = new CastableBuffFields { EffectType = 701, Vars = Vars(), StateSecond = -1, DelayCast = 2,
            PerEnhance = new SkillEnhanceSteps(StateSecond: 5, DelayCastMode: -0.5m) };
        var strong = SkillEnhancement.Apply(skill, 10);
        (strong.StateSecond, strong.DelayCast).Should().Be((-1m, 0m));
    }

    [Test]
    public void The_area_heal_multiplies_its_three_heals()
    {
        var strong = SkillEnhancement.Apply(new CastableBuffFields { EffectType = 353, Vars = Vars((0, 10), (5, 20), (6, 7), (11, 0.1m)) }, 5);
        (strong.Vars[0], strong.Vars[5], strong.Vars[6]).Should().Be((15m, 30m, 7m));
    }

    [Test]
    public void An_aura_costs_its_level_and_puts_its_two_other_states()
    {
        var aura = new CastableBuffFields { SkillId = 2671, EffectType = 701, StateId = 12673, Vars = Vars((0, 11), (1, 2), (3, 6508)) };
        AuraToggle.Upkeep(aura, 3).Should().Be(17m);
        AuraToggle.States(aura, onSummon: false).Should().Equal(12673, 6508);
        AuraToggle.States(aura, onSummon: true).Should().Equal(12673, 6508);
    }

    [Test]
    public void The_differential_aura_gives_the_creature_other_states_than_its_master()
    {
        var aura = new CastableBuffFields { EffectType = 702, StateId = 100, Vars = Vars((3, 101), (4, 102), (5, 201), (7, 203)) };
        AuraToggle.States(aura, onSummon: false).Should().Equal(100, 101, 102);
        AuraToggle.States(aura, onSummon: true).Should().Equal(201, 203);
    }

    [Test]
    public void Auras_without_a_group_do_not_exclude_each_other()
    {
        int Group(int skill, int group) => AuraToggle.Group(new CastableBuffFields { SkillId = skill, ToggleGroup = group });
        Group(1, 0).Should().NotBe(Group(2, 0));
        Group(1, 7).Should().Be(Group(2, 7)).And.Be(7);
    }
}
