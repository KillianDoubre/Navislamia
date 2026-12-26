using System;
using System.Collections.Generic;
using System.Linq;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Buffs;
using Navislamia.Game.Services.Casting;
using Navislamia.Game.Services.Combat;
using Navislamia.Game.Services.Stats;

namespace Navislamia.Game.Services;

/// <summary>
/// What the states of a unit do to its spells and to those it receives, and what makes a state go or spread: the boosts one
/// spell uses up, hiding given away, the hit that wakes, the states a region puts around its bearer.
/// </summary>
public partial class SkillCastService
{
    private IReadOnlyList<ActiveStateRule> CombatStatesOf(EffectSource source) =>
        source.Summon is { } summon ? ActiveStatesOf(summon) : ActiveStatesOf(source.Info);

    private IReadOnlyList<ActiveStateRule> CombatStatesOf(SupportTarget unit) =>
        unit.Summon is { } summon ? ActiveStatesOf(summon) : ActiveStatesOf(unit.Owner.ConnectionInfo);

    private SkillBoost BoostOf(EffectSource source, CastableBuffFields fields) => BoostOf(CombatStatesOf(source), fields);

    private static SkillBoost BoostOf(IReadOnlyList<ActiveStateRule> states, CastableBuffFields fields) =>
        states.Count == 0 ? SkillBoost.None
            : StateCombatModifiers.OnCast(states, fields.IsSpellAct, fields.ElementalType, fields.IsHarmful);

    /// <summary>
    /// <c>StructSkill::FireSkill</c>'s hate: the skill's own points, its boost, then the caster's hate states. A skill always
    /// draws some attention: the least is 1.
    /// </summary>
    private int HateOf(EffectSource source, CastableBuffFields fields, int level, int amount)
    {
        var states = CombatStatesOf(source);
        var points = HateRules.SkillHate(fields.HateMod, fields.HateBasic, fields.HatePerSkl, level, amount);
        return HateFrom(states, source, fields, (int)(points * BoostOf(states, fields).Hate)) is var hate && hate == 0 ? 1 : hate;
    }

    private static int HateFrom(IReadOnlyList<ActiveStateRule> states, EffectSource source, CastableBuffFields fields, int points) =>
        states.Count == 0 ? points : StateCombatModifiers.Hate(states, points,
            fields.IsSpellAct ? HateAct.MagicalSkill : HateAct.PhysicalSkill, fields.IsHarmful,
            source.Summon is null ? source.Info.EquippedWeapon : null);

    /// <summary>A spell gives its hidden caster away as it lands (<c>StructSkill::FireSkill</c>).</summary>
    private void Reveal(SupportTarget unit)
    {
        foreach (var state in StatesOf(unit).Where(state => Stealth.IsHidingState(state.StateId)))
        {
            TakeOff(unit, state, null);
        }
    }

    /// <summary>The fusion with one's creature leaves nothing to call (<c>m_bIsSummonable</c>).</summary>
    private bool CannotCall(ConnectionInfo info) => ActiveStatesOf(info)
        .Any(state => state.Rule.EffectType == Stats.CodedStates.ChangingForm && state.Value(3) == 0m);

    public void RevealRider(GameClient client) => Reveal(new SupportTarget(client));

    /// <summary>The boosts this spell uses up, read before its effect and taken off after its first one.</summary>
    private int[] ExhaustedBy(EffectSource source, CastableBuffFields fields, int level)
    {
        var states = CombatStatesOf(source);
        return states.Count == 0 ? Array.Empty<int>()
            : StateCombatModifiers.Exhausted(states, fields.IsSpellAct, fields.ElementalType, fields.IsHarmful,
                BuffCurve.CastDelayTicks(fields, level)).Distinct().ToArray();
    }

    private void Exhaust(SupportTarget unit, int[] states)
    {
        if (states.Length == 0) return;
        foreach (var state in StatesOf(unit).Where(state => states.Contains(state.StateId)))
        {
            TakeOff(unit, state, null);
        }
    }

    /// <summary><c>StructCreature::onDamage</c>: the states of a unit still standing that the hit it took ends.</summary>
    public void Struck(CombatActor victim)
    {
        if (victim.IsMonster)
        {
            foreach (var state in _monsterState.GetStates(victim.MonsterId))
            {
                if (Wakes(state)) RemoveMonsterState(victim.Owner, victim.MonsterId, state);
            }

            return;
        }

        var summon = victim.IsSummon ? Array.Find(victim.Owner.ConnectionInfo.Summons, s => s.Handle == victim.SummonHandle) : null;
        if (victim.IsSummon && summon is null) return;
        var unit = new SupportTarget(victim.Owner, summon);
        foreach (var state in StatesOf(unit))
        {
            if (Wakes(state)) TakeOff(unit, state, null);
        }

        bool Wakes(ActiveBuff state) =>
            StateWaking.Breaks(new ActiveStateRule(_stateCatalog.GetRule(state.StateId), state.StateLevel), _random.Next);
    }

    /// <summary>Whether the unit's passives (a player's) and states make it resist this state.</summary>
    private bool Resists(SupportTarget unit, int stateId)
    {
        var chance = StateCombatModifiers.ResistChance(CombatStatesOf(unit), stateId);
        if (unit.Summon is null && unit.Owner.ConnectionInfo.RulePassives is { Count: > 0 } passives)
        {
            chance += PassiveModifiers.ResistChance(passives, stateId);
        }

        return chance > 0f && _random.Next(100) < (int)chance;
    }

    /// <summary><c>StructCreature::Heal</c>/<c>MPHeal</c>: what the healed unit's own states and passives make of a heal.</summary>
    private (float Hp, float Mp) Received(SupportTarget healed, float hp, float mp)
    {
        var passives = healed.Summon is null ? PassiveModifiers.Heals(healed.Owner.ConnectionInfo.RulePassives) : HealRatios.None;
        var reception = StateCombatModifiers.Healed(CombatStatesOf(healed), passives);
        return (hp > 0f ? hp * reception.HpRatio + reception.Hp : hp, mp > 0f ? mp * reception.MpRatio + reception.Mp : mp);
    }

    // ------------------------------------------------------------------------------------------ the states that act

    /// <summary>Whether <paramref name="interval"/> ticks have gone by since the state last acted; the beat is taken if so.</summary>
    private bool TakeBeat(SupportTarget unit, ref ActiveBuff state, uint interval, uint now)
    {
        var last = state.Pulse?.LastFire ?? state.StartTick;
        if (state.Pulse?.LastUpdateTick is { } update && unchecked((int)(now - update)) <= ServerClock.TicksPerSecond
            || unchecked((int)(now - last - interval)) < 0
            || state.EndTick != NeverExpires && unchecked((int)(state.EndTick - now)) < 0)
        {
            return false;
        }

        var list = unit.Summon?.ActiveBuffs ?? unit.Owner.ConnectionInfo.ActiveBuffs;
        lock (unit.Summon?.BuffLock ?? unit.Owner.ConnectionInfo.BuffLock)
        {
            var index = list.IndexOf(state);
            if (index < 0) return false;
            if (state.Pulse is null) list[index] = state = state with { Pulse = new StatePulse(state.StartTick, 0) };
            state.Pulse.LastFire = now;
            state.Pulse.LastUpdateTick = now;
        }

        return true;
    }

    /// <summary>
    /// <c>EF_ADD_REGION_STATE</c> (88): every <c>value_1</c> seconds, state <c>value_0</c> for <c>value_2 + value_3 × level</c>
    /// seconds on the bearer itself (<c>value_12</c> 1) or on the units within <c>value_4</c> metres: those that are not its
    /// enemies (<c>value_7</c> 1), its party (2) or its enemies (3), each under <c>value_8 + value_9 × level</c> percent.
    /// </summary>
    private void SpreadRegionState(SupportTarget bearer, ActiveBuff state, StateRule rule, uint now)
    {
        var values = new ActiveStateRule(rule, state.StateLevel);
        var spread = (int)values.Value(0);
        if (spread <= 0 || !TakeBeat(bearer, ref state, ServerClock.FromSeconds(values.Value(1)), now)) return;

        var end = unchecked(now + ServerClock.FromSeconds((decimal)Math.Max(0f, values.Scaled(2, 3))));
        var chance = (int)values.Scaled(8, 9);
        var level = state.StateLevel;
        var source = new EffectSource(bearer.Owner, bearer.Summon);
        bool Lands() => chance >= _random.Next(100);
        void Befriend(SupportTarget unit)
        {
            if (Lands() && ApplySupportState(unit, spread, 0, level, now, end, bearer.Handle)) RefreshSupportStats(unit);
        }

        if ((int)values.Value(12) == 1)
        {
            Befriend(bearer);
            return;
        }

        var (x, y) = bearer.Position(now);
        var radius = (float)values.Value(4) * CombatRange.PlayerUnitSize;
        var relation = (int)values.Value(7);
        if (relation != 3)
        {
            foreach (var unit in SupportUnits(bearer.Owner).Where(unit => unit.Layer == bearer.Layer && unit.Hp > 0
                         && (relation == 2 ? SameParty(bearer.Owner, unit.Owner) : !_combatService.ArePlayerEnemies(bearer.Owner, unit.Owner))
                         && unit.Position(now) is var at && CombatRange.Distance(x, y, at.X, at.Y) <= radius).ToArray())
            {
                Befriend(unit);
            }

            return;
        }

        var hate = (int)values.Scaled(10, 11);
        foreach (var enemy in EnemiesAround(source, new CastableBuffFields { UseOnCharacter = true }, x, y, radius, now))
        {
            if (!Lands()) continue;
            if (PutState(source, enemy, spread, 0, level, now, end) && enemy.Player is { } player)
                SendStatRefresh(player, player.ConnectionInfo);
            if (enemy.Player is null && hate > 0) AddHateFor(bearer, enemy.Id, hate);
        }
    }

    /// <summary>
    /// <c>EF_REMOVE_GOOD_STATE</c> (97): at each beat, under <c>value_0 + value_1 × level</c> percent, the bearer loses
    /// <c>value_3 + value_4 × level</c> of the good states a death would take, the oldest first, or at random when
    /// <c>value_5</c> says so.
    /// </summary>
    private void DispelGoodStates(SupportTarget bearer, ActiveBuff state, StateRule rule, uint now)
    {
        var interval = _stateCatalog.Periodic(state.StateId).Interval;
        if (interval == 0 || !TakeBeat(bearer, ref state, interval, now)) return;
        foreach (var lost in GoodStatesLost(new ActiveStateRule(rule, state.StateLevel), StatesOf(bearer)))
        {
            TakeOff(bearer, lost, null);
        }
    }

    private IReadOnlyList<ActiveBuff> GoodStatesLost(ActiveStateRule remover, IReadOnlyList<ActiveBuff> held)
    {
        if ((int)remover.Scaled(0, 1) <= _random.Next(100)) return Array.Empty<ActiveBuff>();
        var good = held.Where(state => _stateCatalog.GetRule(state.StateId) is var rule && !rule.IsHarmful
            && rule.EffectType != StateCombatModifiers.RemoveGoodState
            && (rule.TimeType & DataAccess.Entities.Enums.StateTimeType.EraseOnDead) != 0).ToList();
        var count = Math.Clamp((int)remover.Scaled(3, 4), 0, good.Count);
        for (var i = 0; i < count && remover.Value(5) != 0m; i++)
        {
            var drawn = i + _random.Next(good.Count - i);
            (good[i], good[drawn]) = (good[drawn], good[i]);
        }

        return good.GetRange(0, count);
    }

    /// <summary>
    /// The lightning congestion (163420) lives on its bearer: <c>value_6 + value_7 × level</c> HP and
    /// <c>value_8 + value_9 × level</c> MP every second, and it ends when either runs out.
    /// </summary>
    private void PayLightningCongestion(SupportTarget bearer, ActiveBuff state, StateRule rule, uint now)
    {
        if (!TakeBeat(bearer, ref state, ServerClock.TicksPerSecond, now)) return;
        var values = new ActiveStateRule(rule, state.StateLevel);
        int hp = (int)values.Scaled(6, 7), mp = (int)values.Scaled(8, 9);
        var held = bearer.Summon?.Mp ?? bearer.Owner.ConnectionInfo.CharacterMp;
        // The last point of HP is kept: a state one puts on oneself does not kill.
        if (bearer.Hp <= hp || held < mp)
        {
            TakeOff(bearer, state, null);
            return;
        }

        var final = state.EndTick != NeverExpires
                    && unchecked((int)(now + ServerClock.TicksPerSecond - state.EndTick)) > 0;
        if (hp > 0)
        {
            var left = bearer.Summon is null ? _combatService.DamagePlayer(bearer.Owner, hp)
                : _creatures?.DamageSummon(bearer.Owner, bearer.Handle, hp) ?? bearer.Hp;
            state.Pulse.Total = SaturatedAdd(state.Pulse.Total, hp);
            SendUnitPulse(bearer, state, bearer.Handle, StateResultType.DamageHp, hp, left, final, state.Pulse.Total, -1);
        }

        if (mp <= 0) return;
        int remaining;
        if (bearer.Summon is { } summon)
        {
            summon.Vitals.TakeMp(mp);
            remaining = summon.Mp;
            ShowSummonVitals(bearer);
            SendSupportProperty(bearer, "mp", remaining);
        }
        else
        {
            BurnMana(bearer.Owner, mp);
            remaining = bearer.Owner.ConnectionInfo.CharacterMp;
        }

        SendUnitPulse(bearer, state, bearer.Handle, StateResultType.DamageMp, mp, remaining, final, mp, -1);
    }
}
