using System.Linq;
using FluentAssertions;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Buffs;
using Navislamia.Game.Services.Casting;
using Navislamia.Game.Services.Combat;
using NUnit.Framework;

namespace Tests.Game;

/// <summary>What a landed blow brings its author: shares of the damage, flat gains, HP and MP taken from the target.</summary>
public partial class StateProcsTests
{
    private const int AddOnAttack = 27, AddOnCritical = 34, Absorb = 41, Steal = 42;

    private static decimal[] Recovery(decimal hp, decimal mp, int chance = 100)
    {
        var v = new decimal[20];
        (v[0], v[2], v[6], v[8]) = (hp, mp, chance, 99);
        return v;
    }

    private static void Bear(Harness h, GameClient c, int effect, decimal[] values)
    {
        h.Rules[90] = new StateRule(90, System.Array.Empty<int>(), 0, 0, effect, values);
        Info(c).ActiveBuffs.Add(new ActiveBuff(1, 90, 0, 1, ServerClock.Now, uint.MaxValue));
    }

    private static HitResult Blow(int damage, HitFlags flags = HitFlags.None) => new(damage, flags);

    [Test]
    public void A_state_gives_back_a_share_of_the_damage_dealt_within_the_maximum()
    {
        var h = new Harness(); var c = h.Client(1); var target = new CombatActor(c, MonsterId: h.Monster);
        Bear(h, c, Absorb, Recovery(0.5m, 0.25m));
        (Info(c).CharacterHp, Info(c).CharacterMp) = (500, 500);

        h.Combat.NotifyHit(new CombatActor(c), target, Blow(200));
        (Info(c).CharacterHp, Info(c).CharacterMp).Should().Be((600, 550));

        h.Combat.NotifyHit(new CombatActor(c), target, Blow(5000));
        (Info(c).CharacterHp, Info(c).CharacterMp).Should().Be((1000, 1000), "never above the maximum");
    }

    [Test]
    public void A_missed_blow_or_a_dead_author_gets_nothing()
    {
        var h = new Harness(); var c = h.Client(1); var target = new CombatActor(c, MonsterId: h.Monster);
        Bear(h, c, Absorb, Recovery(0.5m, 0.25m));
        (Info(c).CharacterHp, Info(c).CharacterMp) = (500, 500);
        h.Combat.NotifyHit(new CombatActor(c), target, Blow(200, HitFlags.Miss));
        (Info(c).CharacterHp, Info(c).CharacterMp).Should().Be((500, 500));

        Info(c).CharacterHp = 0;
        h.Combat.NotifyHit(new CombatActor(c), target, Blow(200));
        (Info(c).CharacterHp, Info(c).CharacterMp).Should().Be((0, 500), "a blow does not raise the dead");
    }

    [Test]
    public void HP_and_MP_stolen_from_a_player_are_the_ones_it_loses_and_no_more()
    {
        var h = new Harness(); var thief = h.Client(1); var victim = h.Client(2);
        Bear(h, thief, Steal, Recovery(300, 40));
        (Info(thief).CharacterHp, Info(thief).CharacterMp) = (100, 100);
        Info(victim).CharacterMp = 30;
        Info(thief).PkMode = Info(victim).PkMode = true;

        h.Combat.NotifyHit(new CombatActor(thief), new CombatActor(victim), Blow(10));

        (Info(thief).CharacterHp, Info(thief).CharacterMp).Should().Be((400, 130), "the target only had 30 MP to lose");
        (Info(victim).CharacterHp, Info(victim).CharacterMp).Should().Be((700, 0));
    }

    [Test]
    public void HP_stolen_from_a_monster_leave_it()
    {
        var h = new Harness(); var c = h.Client(1);
        Bear(h, c, Steal, Recovery(300, 0));
        Info(c).CharacterHp = 100;
        var before = h.World.GetHp(h.Monster);

        h.Combat.NotifyHit(new CombatActor(c), new CombatActor(c, MonsterId: h.Monster), Blow(10));

        Info(c).CharacterHp.Should().Be(400);
        h.World.GetHp(h.Monster).Should().Be(before - 300);
    }

    [Test]
    public void A_monster_steals_from_a_player_and_is_healed_within_its_maximum()
    {
        var h = new Harness(); var c = h.Client(1);
        h.Rules[90] = new StateRule(90, System.Array.Empty<int>(), 0, 0, Steal, Recovery(300, 50));
        h.World.AddState(h.Monster, 90, 0, 1, ServerClock.Now, uint.MaxValue);
        var full = h.World.GetHp(h.Monster);

        h.Combat.NotifyHit(new CombatActor(c, MonsterId: h.Monster), new CombatActor(c), Blow(10));

        (Info(c).CharacterHp, Info(c).CharacterMp).Should().Be((700, 950));
        h.World.GetHp(h.Monster).Should().Be(full);
    }

    [Test]
    public void A_summon_keeps_what_its_own_state_gives_and_loses_the_MP_stolen_from_it()
    {
        var h = new Harness(); var c = h.Client(1); var summon = h.Summon(c, 10); var thief = h.Client(2);
        h.Rules[91] = new StateRule(91, System.Array.Empty<int>(), 0, 0, AddOnAttack, Recovery(25, 15));
        summon.ActiveBuffs.Add(new ActiveBuff(1, 91, 0, 1, ServerClock.Now, uint.MaxValue));
        (summon.Hp, summon.Mp) = (500, 500);
        h.Combat.NotifyHit(new CombatActor(c, 10), new CombatActor(c, MonsterId: h.Monster), Blow(10));
        (summon.Hp, summon.Mp).Should().Be((525, 515));
        Info(c).CharacterHp.Should().Be(1000);

        Bear(h, thief, Steal, Recovery(0, 100));
        Info(thief).CharacterMp = 0;
        h.Combat.NotifyHit(new CombatActor(thief), new CombatActor(c, 10), Blow(10));
        (Info(thief).CharacterMp, summon.Mp).Should().Be((100, 415));
    }

    [Test]
    public void Only_a_critical_blow_brings_the_gain_of_a_critical()
    {
        var h = new Harness(); var c = h.Client(1); var target = new CombatActor(c, MonsterId: h.Monster);
        var v = new decimal[20]; (v[0], v[2], v[4]) = (30, 20, 100);
        Bear(h, c, AddOnCritical, v);
        (Info(c).CharacterHp, Info(c).CharacterMp) = (500, 500);
        h.Combat.NotifyHit(new CombatActor(c), target, Blow(10));
        Info(c).CharacterHp.Should().Be(500);
        h.Combat.NotifyHit(new CombatActor(c), target, Blow(10, HitFlags.Critical));
        (Info(c).CharacterHp, Info(c).CharacterMp).Should().Be((530, 520));
    }
}
