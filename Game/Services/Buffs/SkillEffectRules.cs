using System;
using System.Collections.Generic;
using Navislamia.Game.DataAccess.Repositories.Interfaces;

namespace Navislamia.Game.Services.Buffs;

/// <summary>How a chain jumps: how many hits, what each hop adds to the first one, how far and to whom.</summary>
public readonly record struct SkillChain(int Count, float HopStep, float HopRadius, float Radius, bool Revisits,
    SkillChainOrder Order, int Relation);

/// <summary>The next target of a chain (<c>var11</c>).</summary>
public enum SkillChainOrder
{
    Nearest = 0,
    Random = 1,
    MostHpLost = 2,
    MostHpShareLost = 3
}

/// <summary>An armed trap: how long it waits, what sets it off, and the blows it deals once set off.</summary>
public readonly record struct SkillTrap(uint Lifetime, float TriggerRadius, float Radius, float Damage, bool Magical,
    int Blows, uint Interval, int TargetMax);

/// <summary>A pool taken from or given to a creature, flat.</summary>
public readonly record struct SkillPools(int Hp, int Mp, int Sp = 0);

/// <summary>
/// What the effects of <c>StructSkill.cpp</c> do besides their damage: absorptions, burnt mana, consumed states, chains,
/// traps, hate, corpses and the heals with a formula of their own. Pure; the enhance terms are already folded into the
/// variables by <see cref="SkillEnhancement"/>.
/// </summary>
public static class SkillEffectRules
{
    /// <summary>The creature group that names every group (<c>CREATURE_ALL</c>).</summary>
    public const int EveryCreatureGroup = 99;

    private static float V(CastableBuffFields f, int i) => SkillAreaRules.Var(f, i);

    private static float Scaled(CastableBuffFields f, int a, int b, int level) => V(f, a) + V(f, b) * level;

    public static bool Absorbs(int effect) => effect is 30002 or 235;

    /// <summary>The part of the damage dealt that comes back to the caster.</summary>
    public static SkillPools Absorbed(CastableBuffFields f, int level, int damage) => f.EffectType switch
    {
        30002 => new((int)(damage * V(f, 4)), (int)(damage * V(f, 5))),
        235 => new((int)(damage * Scaled(f, 6, 7, level)), (int)(damage * Scaled(f, 9, 10, level))),
        _ => default
    };

    public static bool BurnsMana(int effect) => effect is 237 or 238;

    /// <summary>The MP the target loses: a flat amount (237) or a share of its maximum (238). Nobody gains them.</summary>
    public static int ManaBurnt(CastableBuffFields f, int level, float maxMp) => f.EffectType switch
    {
        237 => Math.Max(0, (int)Scaled(f, 0, 1, level)),
        238 => Math.Max(0, (int)(maxMp * Scaled(f, 0, 1, level))),
        _ => 0
    };

    public static bool ConsumesState(int effect) => effect is 240 or 30019;

    /// <summary>The first of <c>var0..var3</c> the target carries, 0 when it carries none: the blow then lands on nothing.</summary>
    public static int ConsumedState(CastableBuffFields f, Func<int, bool> carries)
    {
        for (var i = 0; i <= 3; i++)
        {
            var state = (int)V(f, i);
            if (state != 0 && carries(state)) return state;
        }

        return 0;
    }

    /// <summary>Whether the state the blow feeds on leaves the target.</summary>
    public static bool RemovesConsumedState(CastableBuffFields f) => V(f, 4) != 0;

    /// <summary>The MP spent on the blow (32251), never more than the caster has, and the damage it adds.</summary>
    public static (int Mp, float Damage) RemainingManaBlow(CastableBuffFields f, int level, int mp)
    {
        var cost = Math.Clamp((int)(Scaled(f, 6, 7, level) * mp), 0, Math.Max(0, mp));
        return (cost, Scaled(f, 4, 5, level) * cost);
    }

    /// <summary>
    /// The effects whose own <c>state_id</c> does not follow the blow: they put their states themselves.
    /// </summary>
    public static bool PutsItsOwnStates(int effect) => effect is 301 or 302 or 305 or 306 or 307 or 308 or 309 or 310
        or 311 or 312 or 313 or 117 or 30601;

    /// <summary>
    /// The states a skill puts on its target, all at the skill's state level. 239, 268, 312 and 313 pick one of theirs:
    /// <see cref="PicksOneState"/>.
    /// </summary>
    public static List<int> TargetStates(CastableBuffFields f)
    {
        var states = new List<int>();
        void Add(int state) { if (state != 0) states.Add(state); }
        Add(f.StateId);
        switch (f.EffectType)
        {
            case 301 or 302 or 307 or 311 or 312 or 313:
                for (var i = 0; i < 5; i++) Add((int)V(f, i));
                break;
            case 239 or 268:
                for (var i = 6; i <= 11; i++) Add((int)V(f, i));
                break;
        }

        return states;
    }

    /// <summary>One state drawn among those of the skill, instead of all of them: once for each target, or once for all of
    /// them for a region of 302 that says so (<c>var7</c>).</summary>
    public static bool PicksOneState(CastableBuffFields f) => f.EffectType is 239 or 268 or 312 or 313 || f.EffectType == 302 && V(f, 7) != 0;

    /// <summary>302 and 313: how far from the target their states reach, and whom (0 anyone, 1 not an enemy, 2 an ally,
    /// 3 an enemy).</summary>
    public static (float Radius, int Relation) StateRegion(CastableBuffFields f) => (V(f, 5) * SkillAreaRules.UnitSize, (int)V(f, 6));

    public static bool IsStateRegion(int effect) => effect is 302 or 313;

    /// <summary>605: the states the caster takes once its creature went back, and whether the creature stays.</summary>
    public static (List<int> States, bool KeepsTheSummon) Unsummoning(CastableBuffFields f)
    {
        var states = new List<int>();
        for (var i = 0; i < 6 && (int)V(f, i) != 0; i++) states.Add((int)V(f, i));
        return (states, V(f, 6) != 0);
    }

    /// <summary>The duration of the states 605 and 30601 put, a minute when the skill gives none.</summary>
    public static uint LastingTicks(CastableBuffFields f, int level) =>
        f.StateSecond + f.StateSecondPerLevel * level < 0m ? ServerClock.FromSeconds(60m) : BuffCurve.DurationTicks(f, level);

    /// <summary>The states 311 puts on its caster.</summary>
    public static List<int> CasterStates(CastableBuffFields f)
    {
        var states = new List<int>();
        if (f.EffectType != 311) return states;
        for (var i = 5; i < 10; i++)
        {
            var state = (int)V(f, i);
            if (state != 0) states.Add(state);
        }

        return states;
    }

    /// <summary>307 only touches the creature groups of <c>var6..var11</c>.</summary>
    public static bool TouchesGroup(CastableBuffFields f, int creatureGroup)
    {
        if (f.EffectType != 307) return true;
        for (var i = 6; i <= 11; i++)
        {
            if ((int)V(f, i) == creatureGroup) return true;
        }

        return false;
    }

    /// <summary>
    /// 310, the states climbed one at a time: the last step of the skill sets off a blow, and the target loses it. A
    /// lower step gives way to the next one, under the chance of the step held.
    /// </summary>
    public static (int Held, int Next, int Chance, bool Blows) Step(CastableBuffFields f, int level, Func<int, bool> carries)
    {
        var last = -1;
        for (var step = 3; step >= 0; step--)
        {
            if ((int)V(f, step * 3) == 0) continue;
            last = step;
            break;
        }

        if (last < 0) return default;
        for (var step = last; step >= 0; step--)
        {
            var state = (int)V(f, step * 3);
            if (state == 0 || !carries(state)) continue;
            if (step == last) return (state, 0, 100, true);
            var held = step * 3;
            return (state, (int)V(f, held + 3), (int)Scaled(f, held + 1, held + 2, level), false);
        }

        return (0, (int)V(f, 0), (int)Scaled(f, 1, 2, level), false);
    }

    /// <summary>The blow of 310's last step, and how long a step lasts, in ticks.</summary>
    public static float StepDamage(CastableBuffFields f, int level, float magic) => magic * Scaled(f, 12, 13, level);

    /// <inheritdoc cref="StepDamage"/>
    public static uint StepDuration(CastableBuffFields f, int level) => Ticks(Scaled(f, 15, 16, level));

    public static bool IsChain(int effect) => effect is 32061 or 32062 or 32063;

    public static SkillChain Chain(CastableBuffFields f, int level) => new(
        Math.Clamp((int)Scaled(f, 4, 5, level), 1, 255),
        Scaled(f, 6, 7, level),
        V(f, 9) * SkillAreaRules.UnitSize,
        f.CastRange * 2f * SkillAreaRules.UnitSize,
        V(f, 10) != 0,
        (SkillChainOrder)(int)V(f, 11),
        (int)V(f, 12));

    /// <summary>
    /// The first hit of a chain, damage or heal: <paramref name="point"/> × (var0 + var1 × level), and var3 per level of
    /// the skill's card. The hop <c>n</c> is worth that × (1 + n × <see cref="SkillChain.HopStep"/>).
    /// </summary>
    public static float ChainBase(CastableBuffFields f, int level, float point) =>
        point * Scaled(f, 0, 1, level) + V(f, 3) * f.Enhance;

    /// <summary>
    /// The next target of a chain: the closest to the last one, a random one, or the most wounded, among those not hit in
    /// this round. When none is left and the chain may come back, a new round starts without the target just hit.
    /// </summary>
    public static T NextOfChain<T, TKey>(SkillChain chain, IReadOnlyList<T> candidates, T last, HashSet<TKey> hit,
        Func<T, TKey> key, Func<T, float> distance, Func<T, (int Hp, int MaxHp)> health, ICombatRandom random) where T : class
    {
        var next = Pick(hit);
        if (next is not null || !chain.Revisits) return next;
        hit.Clear();
        hit.Add(key(last));
        return Pick(hit);

        T Pick(HashSet<TKey> excluded)
        {
            var open = new List<T>();
            foreach (var candidate in candidates)
            {
                if (!excluded.Contains(key(candidate)) && distance(candidate) < chain.HopRadius) open.Add(candidate);
            }

            if (open.Count == 0) return null;
            if (chain.Order == SkillChainOrder.Random) return open[random.Next(open.Count)];
            T best = null;
            var bestScore = float.NegativeInfinity;
            foreach (var candidate in open)
            {
                var (hp, maxHp) = health(candidate);
                var score = chain.Order switch
                {
                    SkillChainOrder.MostHpLost => maxHp - hp,
                    SkillChainOrder.MostHpShareLost => maxHp <= 0 ? 0f : 1f - (float)hp / maxHp,
                    _ => -distance(candidate)
                };
                if (score <= bestScore) continue;
                best = candidate;
                bestScore = score;
            }

            return best;
        }
    }

    /// <summary>381 and 382 strike once whatever stands around; 383 and 384 go on for a while, their damage shared.</summary>
    public static SkillTrap Trap(CastableBuffFields f, int level)
    {
        var lasting = f.EffectType is 383 or 384;
        var interval = Math.Max(1u, Ticks(V(f, 9)));
        return new SkillTrap(
            Ticks(Scaled(f, 3, 4, level)),
            V(f, 0) * SkillAreaRules.UnitSize,
            V(f, 5) * SkillAreaRules.UnitSize,
            Math.Max(0f, (int)Scaled(f, 1, 2, level)),
            f.EffectType is 382 or 384,
            lasting ? Math.Clamp((int)(Ticks(Scaled(f, 7, 8, level)) / interval) + 1, 1, 65535) : 1,
            interval,
            lasting ? (int)V(f, 6) : 0);
    }

    /// <summary>The gold a throw of the dice costs (30701).</summary>
    public static long Stake(CastableBuffFields f, int level) => Math.Max(0, (long)Scaled(f, 0, 1, level));

    /// <summary>
    /// What a stake brings back (<c>SKILL_LOTTO</c>): five shares of the hundred, each with its multiple, one drawn number
    /// from 1 to 10 000; past them all the stake is lost.
    /// </summary>
    public static long Winnings(CastableBuffFields f, int level, long stake, int drawn)
    {
        var upTo = 0m;
        for (var i = 0; i < 5 && i * 3 + 4 < f.Vars.Length; i++)
        {
            upTo += (f.Vars[i * 3 + 2] + f.Vars[i * 3 + 3] * level) * 100;
            if (drawn <= upTo) return (long)(f.Vars[i * 3 + 4] * stake);
        }

        return 0;
    }

    /// <summary>The hate a taunt adds (900, 901).</summary>
    public static int TauntHate(CastableBuffFields f, int level) => (int)Scaled(f, 0, 1, level);

    /// <summary>The share of its hate a target forgets, in percent (902, 903, 904).</summary>
    public static float ForgottenHate(CastableBuffFields f, int level) => Scaled(f, 0, 1, level);

    /// <summary>The chance, out of 100, that a hate skill takes, drawn for each target.</summary>
    public static int HateChance(CastableBuffFields f, int level) => (int)Scaled(f, 5, 6, level);

    public static float HateRadius(CastableBuffFields f) => V(f, 2) * SkillAreaRules.UnitSize;

    /// <summary>The state 903 and 904 may put on their target besides: its id, level and chance.</summary>
    public static (int StateId, int Level, int Chance) HateState(CastableBuffFields f, int level) =>
        ((int)V(f, 10), (int)Scaled(f, 11, 12, level), (int)Scaled(f, 13, 14, level));

    /// <summary>402: the good states it takes off, <c>null</c> for any of them, up to a level.</summary>
    public static (int Chance, int LevelCap, IReadOnlyList<int> States) GoodStatesRemoved(CastableBuffFields f, int level)
    {
        var chance = (int)Scaled(f, 9, 10, level);
        var cap = (int)(V(f, 1) * level + V(f, 2) * f.Enhance);
        if (V(f, 8) != 0) return (chance, cap, null);
        var states = new List<int>();
        if (V(f, 0) != 0) states.Add((int)V(f, 0));
        for (var i = 3; i <= 7; i++)
        {
            if (V(f, i) != 0) states.Add((int)V(f, i));
        }

        return (chance, cap, states);
    }

    /// <summary>
    /// 30601: how many states of the groups named it takes off, and in which order (0 at random, 1 the first to end, 2 the
    /// last to end).
    /// </summary>
    public static (int Chance, int Count, int Order, HashSet<int> Groups) GroupStatesRemoved(CastableBuffFields f, int level)
    {
        var groups = new HashSet<int>();
        for (var i = 5; i <= 9; i++)
        {
            if (V(f, i) != 0) groups.Add((int)V(f, i));
        }

        return ((int)Scaled(f, 0, 1, level), (int)Scaled(f, 3, 4, level), (int)V(f, 2), groups);
    }

    /// <summary>The states 30601 leaves on the target it cleansed: its own, then <c>var12..var14</c>.</summary>
    public static List<int> CleansingStates(CastableBuffFields f)
    {
        var states = new List<int>();
        if (f.StateId != 0) states.Add(f.StateId);
        for (var i = 12; i <= 14; i++)
        {
            if (V(f, i) != 0) states.Add((int)V(f, i));
        }

        return states;
    }

    /// <summary>The element a corpse explodes with (1001).</summary>
    public static int CorpseElement(CastableBuffFields f) => (int)V(f, 6);

    /// <summary>What a corpse gives (511), and whether the main summon receives it.</summary>
    public static (SkillPools Pools, bool ToSummon) CorpseAbsorbed(CastableBuffFields f, int level) =>
        (new SkillPools((int)Scaled(f, 0, 1, level), (int)Scaled(f, 2, 3, level)), V(f, 6) != 0);

    /// <summary>The effects that heal with the caster's own creature: 507 and 506 cost it HP, 512 its HP and MP.</summary>
    public static bool FeedsOnTheSummon(int effect) => effect is 506 or 507 or 512;

    /// <summary>What 512 takes from the summon, and the factor the target receives it with.</summary>
    public static (SkillPools Taken, float Factor) SummonOffering(CastableBuffFields f, int level) =>
        (new SkillPools((int)Scaled(f, 0, 1, level), (int)Scaled(f, 2, 3, level)), V(f, 6) + V(f, 7) * f.Enhance);

    /// <summary>
    /// What a heal is worth before the ratios of the caster and of the target. <paramref name="magic"/> is the caster's
    /// magic point; the pools are those of the target.
    /// </summary>
    public static (float Hp, float Mp, float Sp) Heal(CastableBuffFields f, int level, float magic, float maxHp, float maxMp,
        int hp = 0, int mp = 0)
    {
        float S(int a, int b) => Scaled(f, a, b, level);
        switch (f.EffectType)
        {
            case 505 or 506 or 507 or 508:
            {
                var hpAmount = magic * S(0, 1) + V(f, 2) * level + maxHp * V(f, 3) * level + V(f, 4) * f.Enhance;
                var mpAmount = magic * S(5, 6) + V(f, 7) * level + maxMp * V(f, 8) * level + V(f, 9) * f.Enhance;
                // 508 names its radius and its targets there, 506 the summon's share.
                if (f.EffectType is 505 or 507) { hpAmount += V(f, 10); mpAmount += V(f, 11); }
                if (f.EffectType == 507) { hpAmount += maxHp * V(f, 12); mpAmount += maxMp * V(f, 13); }
                return (hpAmount, mpAmount, 0);
            }
            case 502 or 522:
                return (0, magic * S(0, 1) + S(2, 3) + maxMp * S(4, 5), 0);
            case 521:
                return (magic * S(0, 1) + S(2, 3) + maxHp * S(4, 5), 0, 0);
            case 513:
                return (Math.Max(0, (int)(maxHp * S(0, 1)) - hp), Math.Max(0, (int)(maxMp * S(3, 4)) - mp), 0);
            case 353:
                return (S(0, 1), S(2, 3), S(4, 5));
            case 32063:
                return (ChainBase(f, level, magic), 0, 0);
            default:
                return (HealCurve.Amount(f.Vars, level, magic, maxHp), 0, 0);
        }
    }

    /// <summary>
    /// 32261: what each point of energy restored gives back. The official server reads its HP variables again for the MP;
    /// the MP ones are read here.
    /// </summary>
    public static (float Hp, float Mp) PerEnergy(CastableBuffFields f, int level, float maxHp, float maxMp) =>
        (Scaled(f, 0, 1, level) + Scaled(f, 2, 3, level) * maxHp, Scaled(f, 4, 5, level) + Scaled(f, 6, 7, level) * maxMp);

    /// <summary>353: how long the ground heals, every how many ticks, how far and whom (1 anyone but an enemy, 2 allies).</summary>
    public static (uint Duration, uint Interval, float Radius, int Relation) HealingGround(CastableBuffFields f, int level) =>
        (Ticks(Scaled(f, 7, 8, level)), Math.Max(1u, Ticks(V(f, 10))), V(f, 9) * SkillAreaRules.UnitSize, (int)V(f, 6));

    /// <summary>
    /// Whether the target of 234 may be struck at all: its creature group, never a boss, its share of HP between two
    /// bounds, and the states it must carry.
    /// </summary>
    public static bool DeathblowTouches(CastableBuffFields f, int level, int creatureGroup, bool boss, int hp, int maxHp,
        Func<int, bool> carries)
    {
        var group = (int)V(f, 8);
        if (boss || group != EveryCreatureGroup && group != creatureGroup) return false;
        var share = maxHp <= 0 ? 0f : (float)hp / maxHp * 100f;
        if (V(f, 9) != 0 && Scaled(f, 9, 16, level) > share) return false;
        if (V(f, 10) != 0 && Scaled(f, 10, 17, level) < share) return false;
        for (var i = 11; i <= 14; i++)
        {
            if (V(f, i) != 0 && !carries((int)V(f, i))) return false;
        }

        return true;
    }

    /// <summary>234: the chance, out of 10 000, that the blow is worth twice the target's HP.</summary>
    public static int DeathChance(CastableBuffFields f, int level) => (int)(Scaled(f, 6, 7, level) * 100);

    /// <summary>
    /// Where a rush ends: at the two bodies' reach of its target, which it does not cross.
    /// Null when the two already touch: there is no rush, and no blow.
    /// </summary>
    public static (float X, float Y, float Distance)? RushEnd(float x, float y, float targetX, float targetY, float bodies)
    {
        var dx = targetX - x;
        var dy = targetY - y;
        var distance = MathF.Sqrt(dx * dx + dy * dy);
        if (!float.IsFinite(distance) || distance <= bodies) return null;
        var run = distance - bodies;
        return (x + dx / distance * run, y + dy / distance * run, run);
    }

    /// <summary>The speed of a rush that names none (<c>DEFAULT_RUSH_SPEED</c>), and the pause before its blow, in ticks.</summary>
    public const float DefaultRushSpeed = 140f;

    private const uint RushBlowDelay = 20;
    private const float SpeedUnit = 30f;

    /// <summary>The speed of the run, the ticks before its blow, and what the distance adds to the damage (151, 152).</summary>
    public static (float Speed, uint Ticks, float Damage) Rush(CastableBuffFields f, float distance)
    {
        var speed = f.EffectType == 30004 && V(f, 5) > 0 ? V(f, 5) : DefaultRushSpeed;
        return (speed, (uint)(distance / (speed / SpeedUnit)) + RushBlowDelay,
            f.EffectType == 30004 ? 0f : (int)(distance / SkillAreaRules.UnitSize) * V(f, 2));
    }

    /// <summary>A rush needs room: its target may not stand closer than this.</summary>
    public static float RushMinimum(CastableBuffFields f) => V(f, f.EffectType == 30004 ? 4 : 3) * SkillAreaRules.UnitSize;

    /// <summary>117: whether the shield blow breaks the cast of its target; the state only follows then.</summary>
    public static int ShieldBreakChance(CastableBuffFields f, int level) => (int)Scaled(f, 2, 3, level);

    /// <inheritdoc cref="ShieldBreakChance"/>
    public static uint ShieldStateDuration(CastableBuffFields f, int level) => Ticks(Scaled(f, 7, 8, level));

    private static uint Ticks(float seconds) =>
        float.IsFinite(seconds) && seconds > 0 ? ServerClock.FromSeconds((decimal)seconds) : 0u;
}
