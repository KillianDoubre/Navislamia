using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using FakeItEasy;
using FluentAssertions;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Buffs;
using Navislamia.Game.Services.Casting;
using Navislamia.Game.Services.Combat;
using Navislamia.Game.Services.Stats;

namespace Tests.Game;

/// <summary>What a spell asks of its caster and what paces it, judged by the server whatever the client lets through.</summary>
public partial class CastMechanicsTests
{
    private static SkillNeeds Needs(SkillWeaponFlag weapons = SkillWeaponFlag.None, int item = 0, int count = 0, int state = 0) =>
        new(weapons, weapons == SkillWeaponFlag.None, item, count, 0, state);

    private static void Refused(Harness h, ResultCode code)
    {
        ErrorOf(h.Connection.Sent.Last()).Should().Be((ushort)code);
        h.Info.CharacterMp.Should().Be(1000, "a refusal spends nothing");
        h.Info.PendingCast.Should().BeNull();
    }

    private static int Fires(Harness h) => Steps(h).Count(step => step == SkillPacketType.Fire);

    [Test]
    public void A_sword_spell_needs_the_sword()
    {
        var h = Build(Attack(0m) with { Needs = Needs(SkillWeaponFlag.OneHandSword) });

        h.Service.Cast(h.Client, Request());
        Refused(h, ResultCode.LimitWeapon);
        h.Info.EquippedWeapon = ItemType.TwohandStaff;
        h.Service.Cast(h.Client, Request());
        Refused(h, ResultCode.LimitWeapon);
        h.Info.EquippedWeapon = ItemType.OnehandSword;
        h.Service.Cast(h.Client, Request());

        Fires(h).Should().Be(1);
    }

    [Test]
    public void A_weapon_put_away_during_the_cast_shoots_nothing()
    {
        var h = Build(Attack() with { Needs = Needs(SkillWeaponFlag.OneHandSword), DelayCooltime = 60m });
        h.Info.EquippedWeapon = ItemType.OnehandSword;
        h.Service.Cast(h.Client, Request());
        h.Info.EquippedWeapon = null;

        h.Service.ProcessCasts(unchecked(ServerClock.Now + 200));

        Steps(h).Should().Equal(SkillPacketType.Casting, SkillPacketType.Cancel);
        h.Info.SkillCooldowns.Should().BeEmpty();
    }

    [Test]
    public void The_life_a_spell_costs_is_asked_then_taken()
    {
        // 100 + 40 x level 1 + 10 % of 1 000.
        var h = Build(Attack(0m) with { CostHp = 100, CostHpPerSkl = 40, CostHpPer = 10m });
        h.Info.CharacterHp = 240;
        h.Service.Cast(h.Client, Request());
        Refused(h, ResultCode.NotEnoughHP);

        h.Info.CharacterHp = 241;
        h.Service.Cast(h.Client, Request());

        h.Info.CharacterHp.Should().Be(1);
        Fires(h).Should().Be(1);
    }

    [Test]
    public void The_life_a_spell_costs_never_kills_a_caster_hurt_meanwhile()
    {
        var h = Build(Attack() with { CostHp = 100 });
        h.Service.Cast(h.Client, Request());
        h.Info.CharacterHp = 30;

        h.Service.ProcessCasts(unchecked(ServerClock.Now + 200));

        h.Info.CharacterHp.Should().Be(1);
    }

    [Test]
    public void A_bow_spell_asks_for_its_arrows_and_shoots_them()
    {
        var h = Build(Attack(0m) with { Needs = Needs(item: SkillNeeds.Bullet, count: 3) });
        h.Service.Cast(h.Client, Request());
        Refused(h, ResultCode.NotEnoughBullet);
        h.Info.LeftHand = new LeftHandItem(9, 100001, null, 2, []);
        h.Service.Cast(h.Client, Request());
        Refused(h, ResultCode.NotEnoughBullet);

        h.Info.LeftHand.Amount = 3;
        h.Service.Cast(h.Client, Request());

        Fires(h).Should().Be(1);
        A.CallTo(() => h.Combat.SpendArrows(h.Client, 3)).MustHaveHappenedOnceExactly();
    }

    [Test]
    public void A_spell_that_consumes_a_state_needs_it_and_takes_it()
    {
        var h = Build(Attack(0m) with { Needs = Needs(state: 6016) });
        h.Service.Cast(h.Client, Request());
        Refused(h, ResultCode.NotActable);
        h.Info.ActiveBuffs.Add(new ActiveBuff(1, 6016, 0, 1, ServerClock.Now, unchecked(ServerClock.Now + 6000)));

        h.Service.Cast(h.Client, Request());

        Fires(h).Should().Be(1);
        h.Info.ActiveBuffs.Should().BeEmpty();
    }

    [Test]
    public void A_spell_may_spend_only_some_levels_of_the_state_it_needs()
    {
        // 48127 asks for eight levels of 147175 and leaves the others.
        var h = Build(Attack(0m) with { SkillId = 48127, Needs = Needs(state: 147175) });
        h.Info.ActiveBuffs.Add(new ActiveBuff(1, 147175, 0, 7, ServerClock.Now, unchecked(ServerClock.Now + 6000)));
        h.Service.Cast(h.Client, Request());
        Refused(h, ResultCode.NotActable);

        h.Info.ActiveBuffs[0] = h.Info.ActiveBuffs[0] with { StateLevel = 10 };
        h.Service.Cast(h.Client, Request());

        Fires(h).Should().Be(1);
        h.Info.ActiveBuffs.Should().ContainSingle().Which.StateLevel.Should().Be(2);
        var told = h.Connection.Sent.Single(frame => BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(4)) == 505);
        BinaryPrimitives.ReadUInt16LittleEndian(told.AsSpan(17)).Should().Be(2);
        h.Info.ActiveBuffs[0] = h.Info.ActiveBuffs[0] with { StateLevel = 8 };
        h.Info.SkillCooldowns.Clear();
        h.Service.ProcessCasts(unchecked(ServerClock.Now + 1000));
        h.Service.Cast(h.Client, Request());
        h.Info.ActiveBuffs.Should().BeEmpty("nothing of it is left");
    }

    [TestCase(1, 0)] [TestCase(3, 100)] [TestCase(20, 950)]
    public void A_spell_priced_on_the_mana_held_takes_its_share(int level, int left)
    {
        // 63206: 105 % less 5 % a level of the MP held.
        var h = Build(Attack(0m) with { CostMp = 0, CostMpPerSkl = 0, CostMpPer = 105m, CostMpPerSklPer = -5m });
        h.Info.LearnedSkills[SkillId] = (byte)level;
        h.Service.Cast(h.Client, Request() with { SkillLevel = (byte)level });

        Fires(h).Should().Be(1);
        h.Info.CharacterMp.Should().Be(left);
    }

    [Test]
    public void A_spell_paid_in_items_is_refused_without_them_and_does_nothing_when_they_left_meanwhile()
    {
        var costs = A.Fake<IItemCostLedger>();
        var h = Build(Attack() with { Needs = Needs(item: 800001, count: 5) }, costs: costs);
        A.CallTo(() => costs.CountAsync(A<string>._, 800001)).Returns(4L);
        h.Service.Cast(h.Client, Request());
        Refused(h, ResultCode.NotEnoughItem);

        A.CallTo(() => costs.CountAsync(A<string>._, 800001)).Returns(5L);
        A.CallTo(() => costs.SpendAsync(h.Client, 800001, 5L)).Returns(false);
        h.Service.Cast(h.Client, Request());
        h.Service.ProcessCasts(unchecked(ServerClock.Now + 200));

        Fires(h).Should().Be(0);
        Steps(h).Last().Should().Be(SkillPacketType.Cancel);

        A.CallTo(() => costs.SpendAsync(h.Client, 800001, 5L)).Returns(true);
        h.Service.Cast(h.Client, Request());
        h.Service.ProcessCasts(unchecked(ServerClock.Now + 200));

        Fires(h).Should().Be(1);
    }

    [Test]
    public void The_common_delay_keeps_the_caster_busy_until_the_spell_completes()
    {
        var h = Build(Attack(0m) with { DelayCommon = 1.5m });
        var now = ServerClock.Now;

        h.Service.Cast(h.Client, Request());
        Steps(h).Should().Equal(SkillPacketType.Casting, SkillPacketType.Fire);
        h.Info.IsUsingSkill.Should().BeTrue();
        h.Service.Cast(h.Client, Request());
        ErrorOf(h.Connection.Sent.Last()).Should().Be((ushort)ResultCode.NotActable);
        Fires(h).Should().Be(1, "the next spell waits");

        h.Service.ProcessCasts(unchecked(now + 200));
        Steps(h).Last().Should().Be(SkillPacketType.Complete);
        h.Info.IsUsingSkill.Should().BeFalse();
        h.Service.Cast(h.Client, Request());
        Fires(h).Should().Be(2);
    }

    [Test]
    public void The_casting_and_cool_time_speeds_shorten_the_spell()
    {
        var h = Build(Attack(2m) with { DelayCooltime = 60m },
            total: new StatBlock { AttackRange = 50f, CastingSpeed = 200f, CoolTimeSpeed = 80f, MaxHp = 1000f });
        h.Service.Cast(h.Client, Request());

        unchecked(h.Info.PendingCast.FireTick - h.Info.PendingCast.StartTick).Should().Be(100);
        h.Service.ProcessCasts(unchecked(ServerClock.Now + 300));

        unchecked(h.Info.SkillCooldowns[SkillId] - ServerClock.Now).Should().BeInRange(4700, 4800, "60 s x 0.8");
    }

    [Test]
    public void A_cool_time_group_cools_every_learned_spell_of_it()
    {
        var h = Build(Attack(0m) with { DelayCooltime = 60m, CoolTimeGroup = 4 },
            others: [Attack(0m) with { SkillId = 7002, CoolTimeGroup = 4 }, Attack(0m) with { SkillId = 7003, CoolTimeGroup = 5 }]);
        h.Info.LearnedSkills[7002] = 1;
        h.Info.LearnedSkills[7003] = 1;

        h.Service.Cast(h.Client, Request());

        h.Info.SkillCooldowns.Keys.Should().BeEquivalentTo([(int)SkillId, 7002]);
        h.Info.SkillCooldowns[7002].Should().Be(h.Info.SkillCooldowns[SkillId]);
    }

    [Test]
    public void A_magic_silence_blocks_the_spells_and_leaves_the_skills()
    {
        var states = A.Fake<IStateCatalog>();
        var silence = new decimal[20];
        silence[4] = 1m;
        A.CallTo(() => states.GetRule(77)).Returns(new StateRule(77, new[] { 0, 0, 0 }, 0, 0, 82, silence));
        foreach (var (spell, fires) in new[] { (true, 0), (false, 1) })
        {
            var h = Build(Attack(0m) with { IsSpellAct = spell }, states: states);
            h.Info.ActiveBuffs.Add(new ActiveBuff(1, 77, 0, 1, ServerClock.Now, unchecked(ServerClock.Now + 6000)));

            h.Service.Cast(h.Client, Request());

            Fires(h).Should().Be(fires);
        }
    }

    [Test]
    public void A_sitting_or_walking_caster_stands_still()
    {
        var h = Build(Attack());
        h.Info.IsSitting = true;
        var now = ServerClock.Now;
        h.Info.BeginWalk(0f, 0f, [(5000f, 0f)], now);

        h.Service.Cast(h.Client, Request());

        h.Info.IsSitting.Should().BeFalse();
        unchecked((int)(h.Info.WalkEndTick - now)).Should().BeLessThan(50, "the walk is over");
        h.Info.PositionAt(unchecked(now + 1000)).X.Should().BeLessThan(50f);
    }

    [Test]
    public void Switching_an_aura_off_is_free()
    {
        var h = Build(new CastableBuffFields(SkillId, SkillCastKind.Aura, 42, 3, new decimal[20], -1m, 0m, 1, 0m, 100, 0, 0m, 0m, 0m,
            0m, 0m, 0, EffectType: 701), total: new StatBlock { MaxHp = 1000f, MaxMp = 1000f });
        var request = Request() with { Target = 1 };

        h.Service.Cast(h.Client, request);
        h.Info.ActiveAuras.Should().ContainKey(3);
        h.Info.CharacterMp = 40;
        h.Service.Cast(h.Client, request);

        h.Info.ActiveAuras.Should().BeEmpty();
        h.Info.CharacterMp.Should().Be(40);
    }

    [Test]
    public void The_columns_of_a_skill_reach_the_cast()
    {
        var needs = Needs(SkillWeaponFlag.Axe, 800001, 2, 6016);
        var row = new CastableSkillRow(1, 30001, true, 1, null, 0, new decimal[20], 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0)
        {
            IsSpellAct = true, CostHp = 5, CostHpPerSkl = 6, CostHpPer = 7m, CoolTimeGroup = 8, Needs = needs, RequiredHp = 9
        };

        BuffCatalog.TryClassify(row, out var fields).Should().BeTrue();

        fields.IsSpellAct.Should().BeTrue();
        (fields.CostHp, fields.CostHpPerSkl, fields.CostHpPer, fields.CoolTimeGroup, fields.RequiredHp).Should().Be((5, 6, 7m, 8, 9));
        fields.Needs.Should().BeSameAs(needs);
    }
}
