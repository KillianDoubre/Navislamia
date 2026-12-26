using System;
using System.Linq;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Combat;
using Navislamia.Game.Services.Stats;

namespace Navislamia.Game.Services;

/// <summary><c>StructCreature::ReflectDamage</c>: what the states of a struck unit send back to whoever struck it.</summary>
public partial class CombatService
{
    /// <summary>
    /// Each reflection rolls its chance and only reaches an attacker within its range. A share of the blow goes through
    /// the attacker's defence like any direct hit, a flat amount only meets its resistance; none of them can miss, be
    /// blocked, be critical, nor be reflected in turn.
    /// </summary>
    /// <param name="bearer">The unit that was struck, still alive.</param>
    /// <param name="attacker">The one that struck it.</param>
    /// <param name="damage">What the blow took.</param>
    /// <param name="magical">Whether it was a spell of the magical kind.</param>
    public void Reflect(CombatActor bearer, CombatActor attacker, int damage, bool magical)
    {
        if (damage <= 0)
        {
            return;
        }

        foreach (var reflect in AttackMechanics.Reflects(StatesOf(bearer)))
        {
            if (HpOf(attacker) <= 0)
            {
                return;
            }

            if (_random.Next(101) >= reflect.Ratio || DistanceBetween(bearer, attacker) > reflect.Range)
            {
                continue;
            }

            var amount = ReflectedDamage(bearer, attacker, reflect, damage, magical);
            if (amount > 0)
            {
                SendBack(bearer, attacker, amount, magical);
            }
        }
    }

    private int ReflectedDamage(CombatActor bearer, CombatActor attacker, DamageReflect reflect, int damage, bool magical)
    {
        var amount = AttackMechanics.ReflectAmount(reflect, damage, magical);
        var stats = ActorStats(attacker) ?? new StatBlock();
        var betweenPlayers = !bearer.IsMonster && !attacker.IsMonster;
        if (amount <= 0)
        {
            return 0;
        }

        if (reflect.Flat != 0f)
        {
            amount = CombatFormulas.ResistedDamage(amount, stats.GetResistance(reflect.Element));
            return betweenPlayers ? PvpDamage(amount) : amount;
        }

        var ignore = HitIgnore.Avoid | HitIgnore.Block | HitIgnore.Critical | (reflect.IgnoresDefence ? HitIgnore.Defence : HitIgnore.None);
        return CombatFormulas.Resolve(Combatant.From(ActorStats(bearer) ?? new StatBlock(), ActorLevel(bearer)),
            Combatant.From(stats, ActorLevel(attacker)), amount, magical ? DamageKind.Magical : DamageKind.Physical, 0, 0, _random,
            reflect.Element, betweenPlayers ? new HitModifiers(RuleRatio: PvpRatio) : default, ignore).Damage;
    }

    private void SendBack(CombatActor bearer, CombatActor attacker, int amount, bool magical)
    {
        if (attacker.IsSummon)
        {
            _creatures?.SummonReflected(attacker.Owner, attacker.SummonHandle, amount);
            return;
        }

        var hadHp = HpOf(attacker);
        if (!attacker.IsMonster)
        {
            LandPlayerDamage(bearer.Owner, attacker.Owner, amount, magical, false, bearer.SummonHandle);
            var info = attacker.Owner.ConnectionInfo;
            var lost = info.CharacterHp - hadHp;
            var number = GameStatPackets.BuildHpMp(info.CharacterHandle, lost, info.CharacterHp, info.CharacterMaxHp, 0,
                info.CharacterMp, (int)(ActorStats(attacker)?.MaxMp ?? 0f), display: true);
            attacker.Owner.Connection.Send(number);
            bearer.Owner.Connection.Send(number);
            return;
        }

        var handle = attacker.Handle;
        if (handle == 0 || !_worldState.TryGetInstance(attacker.MonsterId, out var monster))
        {
            return;
        }

        // The number is that of the blow, the killing one included: the death itself announces a loss of 0.
        var left = ApplyDamage(bearer.Owner, attacker.MonsterId, handle, amount);
        byte[] Frame(uint seenAs, bool display) => GameStatPackets.BuildHpMp(seenAs, left - hadHp, left, Math.Max(1, monster.Hp), 0,
            _worldState.GetMp(attacker.MonsterId), monster.Combat?.MaxMp ?? 0, display);
        bearer.Owner.Connection.Send(Frame(handle, true));
        ObserverFrames.SendMonsterFrame(_players, bearer.Owner, attacker.MonsterId, (_, seenAs) => Frame(seenAs, false));
    }

    private float DistanceBetween(CombatActor one, CombatActor other)
    {
        var ((x, y), (otherX, otherY)) = (PlaceOf(one), PlaceOf(other));
        return CombatRange.Distance(x, y, otherX, otherY);
    }

    private (float X, float Y) PlaceOf(CombatActor actor)
    {
        if (actor.IsMonster)
        {
            return _worldState.GetPosition(actor.MonsterId);
        }

        var info = actor.Owner.ConnectionInfo;
        return actor.IsSummon && info.Summons.FirstOrDefault(s => s.Handle == actor.SummonHandle) is { } summon
            ? summon.PositionAt(ServerClock.Now) : info.PositionAt(ServerClock.Now);
    }
}
