using System;
using System.Collections.Generic;
using System.Linq;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Buffs;
using Navislamia.Game.Services.Combat;
using Navislamia.Game.Services.Stats;

namespace Navislamia.Game.Services;

/// <summary>What the states and the passives of both sides do to one hit, whoever strikes and whoever is struck.</summary>
public partial class CombatService
{
    /// <summary>
    /// The modifiers of one hit (<c>ProvideAttackerInfo</c>, <c>ProvideTargetInfo</c>): the attacker's passives judged on this
    /// target, the share of player against player, the target's states, and for a swing the attacker's.
    /// </summary>
    public HitModifiers ModifiersOf(CombatActor attacker, CombatActor target, HitNature nature, bool ranged = false)
    {
        var targetStates = StatesOf(target);
        var result = StateCombatModifiers.Penalty(targetStates, nature, ranged, GroupOf(attacker), !target.IsMonster, _random.Next);
        if (nature == HitNature.State)
        {
            return result;
        }

        if (nature == HitNature.Swing)
        {
            result = result.With(StateCombatModifiers.SwingAdvantage(StatesOf(attacker), ranged, ActorStats(attacker)?.Critical ?? 0f));
        }

        if (IsPlayer(attacker) && attacker.Owner.ConnectionInfo.RulePassives is { Count: > 0 } rules)
        {
            result = result.With(PassiveModifiers.OnHit(rules, nature,
                new HitTarget(targetStates.Select(s => s.Rule.StateId).ToArray(), ActorHpPercent(target), GroupOf(target)), _random.Next));
        }

        // A sitting player takes every hit as a critical one.
        if (IsPlayer(target) && target.Owner.ConnectionInfo.IsSitting)
        {
            result = result.With(new HitModifiers(CriticalBonus: 100));
        }

        return attacker.IsMonster || target.IsMonster ? result : result.With(new HitModifiers(RuleRatio: PvpRatio));
    }

    /// <summary>
    /// <c>ProcessAdditionalDamage</c>: what the attacker's states add to a hit that landed. Each rolls, only meets the
    /// resistance to its own element and the share of player against player, and adds to its element's slot.
    /// </summary>
    public int AdditionalDamageOf(CombatActor attacker, CombatActor target, HitResult hit, HitNature nature, int element,
        bool ranged, ref int[] elemental)
    {
        if ((hit.Flags & (HitFlags.Miss | HitFlags.PerfectBlock)) != 0)
        {
            return 0;
        }

        var states = StatesOf(attacker);
        if (states.Count == 0)
        {
            return 0;
        }

        var stats = ActorStats(attacker);
        float attack = stats?.AttackPointRight ?? 0f, magic = stats?.MagicPoint ?? 0f;
        var extras = nature == HitNature.Swing
            ? AttackMechanics.AdditionalDamages(states, ranged, WeaponOf(attacker), attack, magic)
            : StateCombatModifiers.OnSkillHit(states, nature == HitNature.MagicalSkill, element, WeaponOf(attacker), attack, magic);
        var total = 0L;
        StatBlock defender = null;
        foreach (var extra in extras)
        {
            if (extra.Ratio <= _random.Next(100))
            {
                continue;
            }

            defender ??= ActorStats(target) ?? new StatBlock();
            // hit.Damage already carries the PvP share (ModifiersOf RuleRatio), so only flat additional damage
            // needs PvpDamage; percentage additional damage must not receive the PvP factor twice.
            var rawExtra = !attacker.IsMonster && !target.IsMonster && extra.Flat > 0f
                ? PvpDamage((int)extra.Flat) + hit.Damage * extra.Percent
                : AttackMechanics.AdditionalAmount(extra, hit.Damage);
            var amount = CombatFormulas.ResistedDamage((int)rawExtra, defender.GetResistance(extra.Element));

            total += amount;
            (elemental ??= new int[AttackMechanics.Elements])[extra.Element] += amount;
        }

        return (int)Math.Min(int.MaxValue - hit.Damage, total);
    }

    public int AdditionalSkillDamage(CombatActor attacker, CombatActor target, HitResult hit, HitNature nature, int element)
    {
        int[] elemental = null;
        return AdditionalDamageOf(attacker, target, hit, nature, element, false, ref elemental);
    }

    /// <summary>
    /// <c>StructCreature::OnAttack</c> and <c>OnCritical</c>: the HP and MP a landed hit brings its author. A share of the
    /// damage comes from nowhere; what is stolen is taken from the target, down to its last point.
    /// </summary>
    private void RecoverFromHit(CombatActor attacker, CombatActor target, HitResult hit, uint attackType, bool attackProcs)
    {
        var recovery = default(HitRecovery);
        var states = StatesOf(attacker);
        if (attackProcs && attackType == EnergyProcs.NormalAttack)
        {
            recovery = StateCombatModifiers.OnSwingHit(states, WeaponOf(attacker), _random.Next);
        }

        if (attackProcs && IsPlayer(attacker) && attacker.Owner.ConnectionInfo.RulePassives is { Count: > 0 } rules)
        {
            var absorb = PassiveModifiers.Absorbs(rules, WeaponOf(attacker) is { } weapon ? (int)weapon : 0, attackType, _random.Next);
            recovery = recovery.With(new HitRecovery(absorb.HpRatio, absorb.MpRatio, HpSteal: absorb.HpSteal, MpSteal: absorb.MpSteal));
        }

        if ((hit.Flags & HitFlags.Critical) != 0)
        {
            recovery = recovery.With(StateCombatModifiers.OnCritical(states, _random.Next));
        }

        if (recovery == default)
        {
            return;
        }

        int hpSteal = Math.Clamp(recovery.HpSteal, 0, Math.Max(0, HpOf(target))), mpSteal = Math.Clamp(recovery.MpSteal, 0, Math.Max(0, MpOf(target)));
        Give(attacker, (int)(recovery.HpRatio * hit.Damage) + recovery.Hp + hpSteal,
            (int)(recovery.MpRatio * hit.Damage) + recovery.Mp + mpSteal);
        if (mpSteal > 0)
        {
            Give(target, 0, -mpSteal);
        }

        if (hpSteal > 0)
        {
            Take(attacker, target, hpSteal);
        }
    }

    /// <summary>HP and MP added to a unit outside any damage, between 0 and its maximum; the dead get nothing.</summary>
    private void Give(CombatActor unit, int hp, int mp)
    {
        if ((hp == 0 && mp == 0) || HpOf(unit) <= 0)
        {
            return;
        }

        var stats = ActorStats(unit);
        if (unit.IsMonster)
        {
            if (hp > 0) _worldState.Heal(unit.MonsterId, hp, (int)(stats?.MaxHp ?? 0f));
            if (mp != 0) _worldState.ChangeMp(unit.MonsterId, mp, (int)(stats?.MaxMp ?? 0f));
            return;
        }

        if (unit.IsSummon)
        {
            _casts?.ChangeSummonVitals(unit, hp, mp);
            return;
        }

        var info = unit.Owner.ConnectionInfo;
        var change = info.Vitals.Give(hp, mp, (int)(stats?.MaxHp ?? 0f), (int)(stats?.MaxMp ?? 0f));
        if (change.HpGain != 0) unit.Owner.SendVitalProperty(GameStatPackets.BuildProperty(info.CharacterHandle, "hp", info.CharacterHp));
        if (change.MpGain != 0) unit.Owner.SendVitalProperty(GameStatPackets.BuildProperty(info.CharacterHandle, "mp", info.CharacterMp));
    }

    /// <summary><c>pStealTarget-&gt;damage(owner, hp)</c>: HP taken without a roll, a defence or a share.</summary>
    private void Take(CombatActor from, CombatActor target, int hp)
    {
        if (target.IsMonster)
        {
            ApplyDamage(target.Owner, target.MonsterId, target.Handle, hp, 0);
        }
        else if (target.IsSummon)
        {
            _creatures?.SummonReflected(target.Owner, target.SummonHandle, hp);
        }
        else if (from.IsMonster)
        {
            DamagePlayer(target.Owner, hp);
        }
        else
        {
            LandPlayerDamage(from.Owner, target.Owner, hp, false, false, from.SummonHandle);
        }
    }

    private static bool IsPlayer(CombatActor actor) => !actor.IsMonster && !actor.IsSummon;

    private static SummonPresence SummonOf(CombatActor actor) =>
        Array.Find(actor.Owner.ConnectionInfo.Summons, s => s.Handle == actor.SummonHandle);

    private int HpOf(CombatActor actor) => actor.IsMonster ? _worldState.IsAlive(actor.MonsterId) ? _worldState.GetHp(actor.MonsterId) : 0
        : actor.IsSummon ? SummonOf(actor)?.Hp ?? 0 : actor.Owner.ConnectionInfo.CharacterHp;

    private int MpOf(CombatActor actor) => actor.IsMonster ? _worldState.GetMp(actor.MonsterId)
        : actor.IsSummon ? SummonOf(actor)?.Mp ?? 0 : actor.Owner.ConnectionInfo.CharacterMp;

    /// <summary><c>GetCreatureGroup</c>.</summary>
    private int GroupOf(CombatActor actor) =>
        StateCombatModifiers.ChangedGroup(StatesOf(actor)) is var changed and not 0 ? changed : OwnGroupOf(actor);

    private int OwnGroupOf(CombatActor actor) => actor.IsMonster
        ? _worldState.TryGetInstance(actor.MonsterId, out var instance) ? instance.CreatureGroup : 0
        : actor.IsSummon ? SummonOf(actor)?.CreatureGroup ?? 0 : Creatures.CreatureExpertise.Human;

    /// <summary><c>GetWeaponClass</c>; a monster has none.</summary>
    private ItemType? WeaponOf(CombatActor actor)
    {
        if (IsPlayer(actor))
        {
            return actor.Owner.ConnectionInfo.EquippedWeapon;
        }

        if (actor.IsMonster)
        {
            return null;
        }

        var info = actor.Owner.ConnectionInfo;
        lock (info.SummonLock)
        {
            return info.CreatureCards.Values.FirstOrDefault(c => c.SummonHandle == actor.SummonHandle)?.Equipment
                .Where(item => !item.Exhausted).Select(item => _procItemStats?.GetWeaponType(item.ResourceId))
                .FirstOrDefault(type => type is not null);
        }
    }

    /// <summary>The active states of a unit with their rules, without those that have run out.</summary>
    private IReadOnlyList<ActiveStateRule> StatesOf(CombatActor actor)
    {
        if (_states is null || actor.Owner is null)
        {
            return Array.Empty<ActiveStateRule>();
        }

        IReadOnlyList<ActiveStateRule> gear = Array.Empty<ActiveStateRule>();
        IReadOnlyList<ActiveBuff> active;
        if (actor.IsMonster)
        {
            active = _worldState.GetStates(actor.MonsterId);
        }
        else if (actor.IsSummon)
        {
            if (SummonOf(actor) is not { } summon) return Array.Empty<ActiveStateRule>();
            lock (summon.BuffLock) active = summon.ActiveBuffs.ToArray();
            gear = summon.Entry.GearStates;
        }
        else
        {
            var info = actor.Owner.ConnectionInfo;
            lock (info.BuffLock) active = info.ActiveBuffs.ToArray();
            gear = info.GearStates;
        }

        if (active.Count == 0)
        {
            return gear;
        }

        var now = ServerClock.Now;
        var states = new List<ActiveStateRule>(gear);
        foreach (var state in _states.Effective(active))
        {
            if (state.EndTick == uint.MaxValue
                || unchecked(state.EndTick - state.StartTick) > int.MaxValue
                || unchecked((int)(now - state.EndTick)) <= 0)
            {
                states.Add(new ActiveStateRule(_states.GetRule(state.StateId), state.StateLevel));
            }
        }

        return states;
    }

    public bool IsUntouchable(CombatActor unit)
    {
        // StructPlayer::IsEnemy: in a siege, one's own side and a guarded core are no target at all.
        if (unit.IsMonster && _guilds?.CanDamage(unit.Owner, unit.MonsterId) == false)
        {
            return true;
        }

        // IsInvincible: a player who just arrived and its creatures, a monster on its way home.
        if (unit.IsMonster ? _worldState.IsInvincible(unit.MonsterId)
                : ArrivalProtection.Covers(unit.Owner.ConnectionInfo, ServerClock.Now))
        {
            return true;
        }

        foreach (var state in StatesOf(unit))
        {
            if (AttackMechanics.Untouchable(state.Rule.StateId, state.Rule.EffectType, state.Rule.Values))
            {
                return true;
            }
        }

        return false;
    }

    public bool IsHidden(CombatActor unit) => Stealth.IsHidden(StatesOf(unit));

    /// <summary><c>IsVisible</c>: the observer's own detection, or that of one of its summons, measured to the target.</summary>
    public bool Sees(GameClient observer, GameClient target)
    {
        if (!IsHidden(new CombatActor(target)))
        {
            return true;
        }

        var now = ServerClock.Now;
        var (x, y) = target.ConnectionInfo.PositionAt(now);
        var (ownX, ownY) = observer.ConnectionInfo.PositionAt(now);
        if (InSight(new CombatActor(observer), ownX, ownY))
        {
            return true;
        }

        foreach (var summon in observer.ConnectionInfo.Summons)
        {
            var (summonX, summonY) = summon.PositionAt(now);
            if (InSight(new CombatActor(observer, summon.Handle), summonX, summonY))
            {
                return true;
            }
        }

        return false;

        bool InSight(CombatActor eye, float fromX, float fromY) =>
            Stealth.IsSeen(true, Stealth.DetectRange(StatesOf(eye)), CombatRange.Distance(fromX, fromY, x, y));
    }

    private float PvpRatio => (float)(Math.Clamp(_rules?.CurrentValue?.PvpDamageRate ?? .05m, 0m, 1m) - 1m);

    /// <summary>A player as a target: it only blocks with a shield on its arm.</summary>
    private static Combatant PlayerTarget(ConnectionInfo info, StatBlock stats)
    {
        var target = Combatant.From(stats, info.CharacterLevel);
        return info.WearsShield ? target : target with { BlockChance = 0f };
    }
}
