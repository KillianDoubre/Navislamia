using System;
using System.Collections.Generic;
using System.Linq;
using FakeItEasy;
using FluentAssertions;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Buffs;
using Navislamia.Game.Services.Casting;
using Navislamia.Game.Services.Combat;
using Navislamia.Game.Services.Party;
using NUnit.Framework;

namespace Tests.Game;

/// <summary>What makes a state go or spread: a hit, a mount, a resistance, and the states that act by themselves.</summary>
public partial class StateProcsTests
{
    private static decimal[] Values(params (int Index, double Value)[] values)
    {
        var array = new decimal[20];
        foreach (var (index, value) in values) array[index] = Math.Round((decimal)value, 6);
        return array;
    }

    private static void Know(Harness h, int id, int effect, bool harmful = false, StateTimeType time = StateTimeType.EraseOnDead,
        params (int, double)[] values) =>
        h.Rules[id] = new StateRule(id, Array.Empty<int>(), 0, time, effect, Values(values), harmful);

    [Test]
    public void A_hit_wakes_a_sleeping_player_and_a_hit_without_damage_does_not()
    {
        var h = new Harness();
        Know(h, StateWaking.Sleep, 0, harmful: true); Know(h, 6006, 0, harmful: true);
        var c = h.Client(1);
        h.Casts.ApplyState(c, StateWaking.Sleep, 1, 5_000);
        h.Casts.ApplyState(c, 6006, 1, 5_000);

        h.Combat.DamagePlayer(c, 0);
        States(c).Should().Equal(StateWaking.Sleep, 6006);
        h.Combat.DamagePlayer(c, 10);
        States(c).Should().Equal(6006);
    }

    [TestCase(0, 400, 400, 0)]
    [TestCase(AttackMechanics.ManaShield, 400, 240, 160)]
    [TestCase(AttackMechanics.ManaShield, 1_500, 1_300, 200)]
    [TestCase(StateCombatModifiers.Immortalize, 1_500, 1_500, 0)]
    public void The_swing_shows_what_the_hit_will_leave(int effect, int blow, int damage, int mana)
    {
        var h = new Harness();
        // A shield of 40 % of the physical damage, and an immortality of 100 HP: each reads its own columns.
        Know(h, 777, effect, values: effect == AttackMechanics.ManaShield ? new[] { (0, 0.4), (4, 1d) } : new[] { (0, 100d) });
        var c = h.Client(1);
        (Info(c).CharacterHp, Info(c).CharacterMaxHp, Info(c).CharacterMp) = (1_000, 1_000, 200);
        if (effect != 0) h.Casts.ApplyState(c, 777, 1, 5_000);
        (Info(c).CharacterHp, Info(c).CharacterMp) = (1_000, 200);

        var foreseen = h.Combat.Foresee(c, blow, false);
        (Info(c).CharacterHp, Info(c).CharacterMp).Should().Be((1_000, 200), "nothing has landed yet");
        h.Combat.DamagePlayer(c, blow, h.Monster, false);

        foreseen.Should().Be(new BlowTaken(damage, mana, Info(c).CharacterHp, Info(c).CharacterMp));
        if (effect == StateCombatModifiers.Immortalize) foreseen.Hp.Should().Be(100, "a protected player is not shown dead");
    }

    [Test]
    public void A_hit_wakes_a_sleeping_monster_and_a_sleeping_summon()
    {
        var h = new Harness();
        Know(h, StateWaking.Sleep, 0, harmful: true);
        var c = h.Client(1);
        var summon = h.Summon(c, 90);
        var now = ServerClock.Now;
        h.World.AddState(h.Monster, StateWaking.Sleep, 0, 1, now, now + 5_000);
        summon.ActiveBuffs.Add(new ActiveBuff(1, StateWaking.Sleep, 0, 1, now, now + 5_000));

        h.Combat.ApplyDamage(c, h.Monster, Info(c).SpawnedMonsters[h.Monster], 10);
        h.Casts.Struck(new CombatActor(c, 90));
        h.Casts.Struck(new CombatActor(c, 91));

        h.World.GetStates(h.Monster).Should().BeEmpty();
        summon.ActiveBuffs.Should().BeEmpty();
    }

    [Test]
    public void Mounting_gives_a_hidden_player_away()
    {
        var h = new Harness();
        Know(h, Stealth.Hide, 0); Know(h, Blessing, 1);
        var c = h.Client(1);
        h.Casts.ApplyState(c, Stealth.Hide, 1, 5_000);
        h.Casts.ApplyState(c, Blessing, 1, 5_000);

        h.Casts.RevealRider(c);

        States(c).Should().Equal(Blessing);
    }

    [Test]
    public void A_hidden_player_is_only_seen_by_the_one_who_detects_it_close_enough()
    {
        var h = new Harness();
        Know(h, Stealth.Hide, 0); Know(h, 145221, StateCombatModifiers.DetectInvisible, values: (0, 10));
        var (hidden, watcher) = (h.Client(1), h.Client(2));
        Info(hidden).Rebase(1000, 1000, 0); Info(watcher).Rebase(1100, 1000, 0);

        h.Combat.Sees(watcher, hidden).Should().BeTrue();
        h.Casts.ApplyState(hidden, Stealth.Hide, 1, 5_000);
        h.Combat.Sees(watcher, hidden).Should().BeFalse();
        h.Casts.ApplyState(watcher, 145221, 1, 5_000);
        h.Combat.Sees(watcher, hidden).Should().BeTrue("120 units are detected");
        Info(watcher).Rebase(1200, 1000, 0);
        h.Combat.Sees(watcher, hidden).Should().BeFalse();
    }

    [Test]
    public void A_summon_detects_for_its_master()
    {
        var h = new Harness();
        Know(h, Stealth.Hide, 0); Know(h, 145221, StateCombatModifiers.DetectInvisible, values: (0, 10));
        var (hidden, watcher) = (h.Client(1), h.Client(2));
        Info(hidden).Rebase(50, 0, 0); Info(watcher).Rebase(5000, 0, 0);
        h.Casts.ApplyState(hidden, Stealth.Hide, 1, 5_000);
        var summon = h.Summon(watcher, 90);

        h.Combat.Sees(watcher, hidden).Should().BeFalse();
        summon.ActiveBuffs.Add(new ActiveBuff(1, 145221, 0, 1, ServerClock.Now, ServerClock.Now + 5_000));
        h.Combat.Sees(watcher, hidden).Should().BeTrue();
    }

    // ---------------------------------------------------------------------------------------------- the region state

    private const int Emanation = 800, Spread = 801;

    private static Harness Emanating(int relation, out GameClient bearer, out GameClient other, double chance = 100, double onSelf = 0)
    {
        var h = new Harness();
        Know(h, Emanation, StateCombatModifiers.RegionState, values: new[]
            { (0, (double)Spread), (1, 3d), (2, 4d), (3, 1d), (4, 10d), (7, relation), (8, chance), (10, 7d), (12, onSelf) });
        Know(h, Spread, 1, harmful: relation == 3);
        bearer = h.Client(1); other = h.Client(2);
        Info(bearer).Rebase(0, 0, 0); Info(other).Rebase(60, 0, 0);
        h.Casts.ApplyState(bearer, Emanation, 2, 5_000);
        return h;
    }

    [Test]
    public void The_region_state_reaches_the_friends_around_at_each_of_its_beats()
    {
        var h = Emanating(1, out var bearer, out var friend);
        var start = Info(bearer).ActiveBuffs.Single().StartTick;

        h.Casts.ProcessPeriodicStates(start + 299);
        States(friend).Should().BeEmpty();
        h.Casts.ProcessPeriodicStates(start + 300);

        States(friend).Should().Equal(Spread);
        States(bearer).Should().Equal(Emanation, Spread);
        h.World.GetStates(h.Monster).Should().BeEmpty();
        var got = Info(friend).ActiveBuffs.Single();
        (got.StateLevel, got.EndTick - got.StartTick).Should().Be((2, 600u));
    }

    [Test]
    public void The_region_state_leaves_out_who_is_too_far_and_who_is_no_party_member()
    {
        var h = Emanating(1, out var bearer, out var friend);
        Info(friend).Rebase(121, 0, 0);
        h.Casts.ProcessPeriodicStates(ServerClock.Now + 300);
        States(friend).Should().BeEmpty();

        h = Emanating(2, out bearer, out friend);
        h.Casts.ProcessPeriodicStates(ServerClock.Now + 300);
        States(friend).Should().BeEmpty();
        States(bearer).Should().Contain(Spread);
    }

    [Test]
    public void The_region_state_of_an_enemy_kind_reaches_the_monsters_and_draws_them()
    {
        var h = Emanating(3, out var bearer, out var friend);

        h.Casts.ProcessPeriodicStates(ServerClock.Now + 300);

        h.World.GetStates(h.Monster).Select(s => s.StateId).Should().Equal(Spread);
        States(friend).Should().BeEmpty();
        States(bearer).Should().Equal(Emanation);
        h.World.SnapshotAggro().Should().ContainSingle().Which.Item1.Should().Be(h.Monster);
    }

    [Test]
    public void The_region_state_may_only_be_its_bearers_and_may_fail()
    {
        var h = Emanating(1, out var bearer, out var friend, onSelf: 1);
        h.Casts.ProcessPeriodicStates(ServerClock.Now + 300);
        States(bearer).Should().Equal(Emanation, Spread);
        States(friend).Should().BeEmpty();

        h = Emanating(1, out bearer, out friend, chance: -1);
        h.Casts.ProcessPeriodicStates(ServerClock.Now + 300);
        States(bearer).Should().Equal(Emanation);
    }

    // ------------------------------------------------------------------------------------------ the dispelling state

    private const int Dispeller = 13621;

    private static Harness Dispelling(double chance, double count)
    {
        var h = new Harness();
        Know(h, Dispeller, StateCombatModifiers.RemoveGoodState, harmful: true, values: new[] { (1, chance), (4, count) });
        Know(h, Blessing, 1); Know(h, Second, 1); Know(h, Curse, 1, harmful: true); Know(h, Lasting, 1, time: 0);
        A.CallTo(() => h.States.Periodic(Dispeller)).Returns(new PeriodicStateRule(Dispeller, 0, 3, 0, 0, 0, 0, 0, null));
        return h;
    }

    [Test]
    public void The_dispelling_state_takes_the_oldest_good_states_of_a_player()
    {
        var h = Dispelling(50, .5);
        var c = h.Client(1);
        foreach (var state in new[] { Curse, Lasting, Second, Blessing, Dispeller }) h.Casts.ApplyState(c, state, 2, 5_000);

        h.Casts.ProcessPeriodicStates(ServerClock.Now + 250);
        States(c).Should().HaveCount(5);
        h.Casts.ProcessPeriodicStates(ServerClock.Now + 310);
        States(c).Should().BeEquivalentTo(new[] { Curse, Lasting, Blessing, Dispeller });
    }

    [Test]
    public void The_dispelling_state_takes_the_good_states_of_a_monster()
    {
        var h = Dispelling(50, 5);
        h.Client(1);
        var now = ServerClock.Now;
        foreach (var state in new[] { Curse, Blessing, Second, Dispeller }) h.World.AddState(h.Monster, state, 0, 2, now, now + 5_000);

        h.Casts.ProcessPeriodicStates(now + 310);

        h.World.GetStates(h.Monster).Select(s => s.StateId).Should().BeEquivalentTo(new[] { Curse, Dispeller });
    }

    [Test]
    public void The_dispelling_state_without_a_chance_takes_nothing()
    {
        var h = Dispelling(0, 5);
        var c = h.Client(1);
        h.Casts.ApplyState(c, Blessing, 1, 5_000);
        h.Casts.ApplyState(c, Dispeller, 1, 5_000);

        h.Casts.ProcessPeriodicStates(ServerClock.Now + 310);

        States(c).Should().Equal(Blessing, Dispeller);
    }

    // -------------------------------------------------------------------------------------- the lightning congestion

    [Test]
    public void The_lightning_congestion_costs_hp_and_mp_every_second_and_ends_when_they_run_out()
    {
        var h = new Harness();
        Know(h, StateCombatModifiers.LightningCongestion, 0, values: new[] { (6, 100d), (7, 50d), (8, 0d), (9, 300d) });
        var c = h.Client(1);
        h.Casts.ApplyState(c, StateCombatModifiers.LightningCongestion, 1, 5_000);
        var start = Info(c).ActiveBuffs.Single().StartTick;

        h.Casts.ProcessPeriodicStates(start + 99);
        (Info(c).CharacterHp, Info(c).CharacterMp).Should().Be((1000, 1000));
        h.Casts.ProcessPeriodicStates(start + 100);
        (Info(c).CharacterHp, Info(c).CharacterMp).Should().Be((850, 700));
        h.Casts.ProcessPeriodicStates(start + 210);
        h.Casts.ProcessPeriodicStates(start + 320);
        (Info(c).CharacterHp, Info(c).CharacterMp).Should().Be((550, 100));
        States(c).Should().NotBeEmpty();
        h.Casts.ProcessPeriodicStates(start + 430);
        States(c).Should().BeEmpty("the MP cannot pay any more");
        Info(c).CharacterHp.Should().Be(550);
    }

    [Test]
    public void The_lightning_congestion_never_kills()
    {
        var h = new Harness();
        Know(h, StateCombatModifiers.LightningCongestion, 0, values: (6, 100));
        var c = h.Client(1);
        Info(c).CharacterHp = 100;
        h.Casts.ApplyState(c, StateCombatModifiers.LightningCongestion, 1, 5_000);

        h.Casts.ProcessPeriodicStates(ServerClock.Now + 110);

        Info(c).CharacterHp.Should().Be(100);
        States(c).Should().BeEmpty();
    }

    // ----------------------------------------------------------------------------------------- what the damage meets

    [Test]
    public void Nothing_takes_a_player_under_the_hp_a_state_keeps()
    {
        var h = new Harness();
        Know(h, 314015, StateCombatModifiers.Immortalize, values: (0, 1));
        var c = h.Client(1);
        h.Casts.ApplyState(c, 314015, 1, 5_000);

        h.Combat.DamagePlayer(c, 5_000).Should().Be(1);
        h.Combat.DamagePlayer(c, 5_000).Should().Be(1);
    }

    [Test]
    public void A_weakened_state_acts_with_the_levels_it_is_left_with()
    {
        var h = new Harness();
        Know(h, 314015, StateCombatModifiers.Immortalize, values: (0, 1));
        Know(h, 900, StateDampening.LowerStateLevel, values: new[] { (0, 1d), (2, 314015d) });
        var c = h.Client(1);
        h.Casts.ApplyState(c, 314015, 1, 5_000);
        h.Casts.ApplyState(c, 900, 1, 5_000);

        States(c).Should().Equal(900, 314015);
        h.Combat.DamagePlayer(c, 5_000).Should().Be(0, "its only level was taken");
    }

    [Test]
    public void Dampening_goes_through_the_instances_and_drops_what_has_no_level_left()
    {
        var catalog = A.Fake<Navislamia.Game.Services.Stats.IStateCatalog>();
        A.CallTo(() => catalog.GetRule(A<int>._)).ReturnsLazily((int id) => id == 900
            ? new StateRule(id, Array.Empty<int>(), 0, 0, StateDampening.LowerStateLevel, Values((0, 2), (1, 1), (2, 5), (10, 6)))
            : StateRule.None with { StateId = id });
        ActiveBuff State(ushort handle, int id, int level) => new(handle, id, 0, level, 0, 100);
        var states = new List<ActiveBuff> { State(1, 5, 4), State(2, 5, 9), State(3, 6, 8), State(4, 7, 3), State(5, 900, 3) };

        catalog.Effective(states).Select(s => (s.StateId, s.StateLevel)).Should().Equal((5, 8), (6, 3), (7, 3), (900, 3));
        var untouched = states.GetRange(0, 4);
        catalog.Effective(untouched).Should().BeSameAs(untouched);
    }

    [Test]
    public void A_monster_out_of_reach_takes_no_swing()
    {
        var h = new Harness();
        Know(h, 201085, 0);
        var c = h.Client(1);
        h.Combat.IsUntouchable(new CombatActor(c, MonsterId: h.Monster)).Should().BeFalse();
        h.World.AddState(h.Monster, 201085, 0, 1, ServerClock.Now, ServerClock.Now + 5_000);
        h.Combat.IsUntouchable(new CombatActor(c, MonsterId: h.Monster)).Should().BeTrue();
    }
}
