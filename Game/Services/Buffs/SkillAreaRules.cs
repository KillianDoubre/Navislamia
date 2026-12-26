using System;
using System.Collections.Generic;
using System.Linq;
using Navislamia.Game.DataAccess.Repositories.Interfaces;

namespace Navislamia.Game.Services.Buffs;

/// <summary>StructSkill's region testers, distribution and effect parameters (enhancement zero).</summary>
public readonly record struct SkillArea(float Radius, bool TargetOrigin = true, int Shape = -1,
    float Property = 0, bool IncludeOrigin = true, int Distribution = 0, int TargetMax = 0);

public static class SkillAreaRules
{
    public const float UnitSize = 12f;

    /// <summary>The effects that are one or several hits; what they do besides is in <see cref="SkillEffectRules"/>.</summary>
    public static bool IsSupportedDamage(int effect) => effect is
        101 or 102 or 111 or 112 or 113 or 117 or 151 or 152
        or 201 or 211 or 212 or 213 or 231 or 232 or 233 or 234 or 235 or 237 or 238 or 239 or 240 or 241
        or 261 or 262 or 263 or 265 or 267 or 268 or 271 or 273
        or 30001 or 30002 or 30004 or 30006 or 30008 or 30009 or 30011 or 30012 or 30013 or 30015 or 30016
        or 30017 or 30018 or 30019 or 30020 or 32021 or 32061 or 32062 or 32251;

    public static bool IsMagical(int effect) => effect is (>= 201 and <= 273) or 382 or 384 or 1001 or 32021 or 32062;

    public static bool IsArea(int effect) => effect is
        111 or 112 or 113 or 211 or 212 or 213 or 261 or 262 or 263 or 265 or 267 or 268 or 271 or 273
        or 1001 or 30008 or 30011 or 30012 or 30013 or 30015 or 30018 or 30020;

    /// <summary>Several hits in one <c>ST_Fire</c>.</summary>
    public static bool IsAtOnceMultiple(int effect) => effect is 102 or 112 or 212 or 241 or 30012 or 30015 or 30016;

    /// <summary>One <c>ST_Fire</c> per hit, the targets enumerated again each time.</summary>
    public static bool IsSequential(int effect) => effect is 232 or 233 or 263 or 30009 or 30017 or 30018;

    /// <summary>The caster runs to its target first; the hit comes on the second fire.</summary>
    public static bool IsRush(int effect) => effect is 151 or 152 or 30004;

    public static float Var(CastableBuffFields f, int i) => f.Vars is { } v && i < v.Length ? (float)v[i] : 0;

    public static SkillArea Area(CastableBuffFields f, int level = 1) => f.EffectType switch
    {
        111 => new(Var(f, 2) * UnitSize, Distribution: (int)Var(f, 3), TargetMax: (int)Var(f, 11)),
        112 or 212 => new(Var(f, 5) * UnitSize, Distribution: (int)Var(f, 6), TargetMax: (int)Var(f, 7)),
        113 or 213 => new(Var(f, 8) * UnitSize, Var(f, 6) != 0, (int)Var(f, 5), Var(f, 9),
            Var(f, 7) != 0, (int)Var(f, 2), (int)Var(f, 3)),
        211 => new(Var(f, 2) * UnitSize, Distribution: (int)Var(f, 3), TargetMax: (int)Var(f, 4)),
        261 or 263 or 265 => new(Var(f, 9) * UnitSize, Distribution: (int)Var(f, 10), TargetMax: (int)Var(f, 11)),
        262 => new(Var(f, 9) * UnitSize, Var(f, 6) != 0, (int)Var(f, 5), Var(f, 8),
            Var(f, 7) != 0, (int)Var(f, 10), (int)Var(f, 11)),
        267 => new((Var(f, 7) + Var(f, 8) * level) * UnitSize, Distribution: (int)Var(f, 9),
            TargetMax: (int)(Var(f, 10) + Var(f, 11) * level)),
        268 => new(Var(f, 12) * UnitSize, Distribution: (int)Var(f, 13), TargetMax: (int)Var(f, 14)),
        271 => new(Var(f, 9) * UnitSize, Distribution: (int)Var(f, 16), TargetMax: (int)Var(f, 17)),
        273 => new(Var(f, 15) * UnitSize, Distribution: (int)Var(f, 16), TargetMax: (int)Var(f, 17)),
        1001 => new(Var(f, 2) * UnitSize, Distribution: (int)Var(f, 3), TargetMax: (int)Var(f, 4)),
        30008 or 30015 => new(Var(f, 4) * UnitSize, TargetOrigin: false, (int)Var(f, 7), Var(f, 8),
            Distribution: (int)Var(f, 5), TargetMax: (int)Var(f, 6)),
        30011 or 30012 or 30018 or 30020 => new(Var(f, 4) * UnitSize, Distribution: (int)Var(f, 5), TargetMax: (int)Var(f, 6)),
        30013 => new(Var(f, 4) * UnitSize, Var(f, 8) != 0, (int)Var(f, 7), Var(f, 10),
            Var(f, 9) != 0, (int)Var(f, 5), (int)Var(f, 6)),
        32061 or 32062 => new(f.CastRange * 2f * UnitSize),
        _ => default
    };

    /// <summary>
    /// The base damage of one hit, <c>StructSkill.cpp</c>'s formula of each effect, its enhance terms folded in by <see cref="SkillEnhancement"/>.
    /// <paramref name="attack"/> is the point the effect is built on: the attack, the attack of the bare hand (151), of the
    /// strength alone (117) or the sacrificed summon's HP (267).
    /// </summary>
    public static float Damage(CastableBuffFields f, int level, float attack, float magic)
    {
        float Scaled(int a, int b) => Var(f, a) + Var(f, b) * level;
        return Math.Max(0, (int)(f.EffectType switch
        {
            101 or 102 or 111 or 112 or 113 or 117 or 151 or 152 => attack + Scaled(0, 1),
            201 or 211 or 212 or 213 => magic + Scaled(0, 1),
            237 or 238 => Scaled(3, 4),
            240 => magic * Scaled(5, 6) + Scaled(7, 8),
            30019 => attack * Scaled(5, 6) + Scaled(7, 8),
            267 => attack * Scaled(0, 1),
            271 => (int)(magic * Scaled(0, 1) + Scaled(3, 4)) * Var(f, 10),
            273 => (int)(magic * Scaled(6, 7) + Scaled(9, 10)) * Var(f, 18),
            1001 => Scaled(0, 1),
            32061 => SkillEffectRules.ChainBase(f, level, attack),
            32062 => SkillEffectRules.ChainBase(f, level, magic),
            30020 => attack * Scaled(0, 1) + Scaled(2, 3) + magic * Scaled(12, 13) + Scaled(15, 16),
            32021 => magic * Scaled(0, 1) + Scaled(3, 4) + attack * Scaled(6, 7) + Scaled(8, 9),
            _ => SkillDamageCurve.BaseDamage(f, level, attack, magic)
        }));
    }

    /// <summary>How far, in world units, and how long, in ticks, an effect pushes what it hits; 0 when it does not.</summary>
    public static (float Range, uint Ticks) KnockBack(CastableBuffFields f, int level)
    {
        (float, uint) Pushed(int range, int time) => ((Var(f, range) + Var(f, range + 1) * level) * UnitSize,
            ServerClock.FromSeconds((decimal)Math.Max(0f, Var(f, time) + Var(f, time + 1) * level)));
        return f.EffectType switch
        {
            151 or 152 => Pushed(5, 8),
            30006 or 30017 => Pushed(8, 10),
            30008 => Pushed(9, 11),
            _ => default
        };
    }

    public static int FireCount(CastableBuffFields f, int level) => f.EffectType switch
    {
        232 or 233 or 241 or 263 => Count(f, 6, level),
        102 or 112 or 212 => Count(f, 2, level),
        30009 or 30016 or 30017 => Count(f, 4, level),
        30012 or 30018 => Count(f, 7, level),
        30015 => Count(f, 9, level),
        // Ground damage fires immediately, then every interval until the duration (inclusive).
        271 => Math.Clamp((int)(Duration(f, level) / Interval(f)) + 1, 1, 65535),
        _ => 1
    };

    private static int Count(CastableBuffFields f, int first, int level) =>
        Math.Clamp((int)(Var(f, first) + Var(f, first + 1) * level), 1, 255);

    public static uint Interval(CastableBuffFields f) => Math.Max(1u, ServerClock.FromSeconds((decimal)Var(f,
        f.EffectType switch
        {
            102 or 112 or 212 => 4,
            30009 or 30016 or 30017 => 6,
            30012 or 30018 => 9,
            30015 => 13,
            _ => 8
        })));

    public static uint Duration(CastableBuffFields f, int level) =>
        ServerClock.FromSeconds((decimal)Math.Max(0, Var(f, 6) + Var(f, 7) * level));

    public static bool Contains(SkillArea area, float cx, float cy, float tx, float ty, float x, float y)
    {
        var ox = area.TargetOrigin ? tx : cx;
        var oy = area.TargetOrigin ? ty : cy;
        var dx = x - ox;
        var dy = y - oy;
        var distance = MathF.Sqrt(dx * dx + dy * dy);
        if (!float.IsFinite(distance) || distance > Math.Max(0, area.Radius)
            || (!area.IncludeOrigin && distance == 0)) return false;
        var vx = (area.TargetOrigin ? cx : tx) - ox;
        var vy = (area.TargetOrigin ? cy : ty) - oy;
        var length = MathF.Sqrt(vx * vx + vy * vy);
        if (length == 0) { vx = 1; vy = 0; } else { vx /= length; vy /= length; }
        var along = dx * vx + dy * vy;
        var across = MathF.Abs(dx * vy - dy * vx);
        var thickness = area.Property * UnitSize / 2;
        return area.Shape switch
        {
            0 => along >= 0 && across < thickness,
            1 => distance == 0 || along / distance >= MathF.Cos(area.Property),
            2 => across < thickness || MathF.Abs(along) < thickness,
            _ => true
        };
    }

    public static List<T> Select<T>(IEnumerable<T> source, SkillArea area, float cx, float cy, float tx, float ty,
        Func<T, (float X, float Y)> position, ref float damage, ICombatRandom random = null)
    {
        var targets = source.Where(t => { var p = position(t); return Contains(area, cx, cy, tx, ty, p.X, p.Y); }).ToList();
        if (area.Distribution is 3 or 4)
        {
            var ox = area.Distribution == 3 ? tx : cx;
            var oy = area.Distribution == 3 ? ty : cy;
            targets = targets.OrderBy(t => { var p = position(t); return (p.X-ox)*(p.X-ox)+(p.Y-oy)*(p.Y-oy); }).ToList();
        }
        if (area.Distribution is 2 or 3 or 4)
        {
            if (area.Distribution == 2)
            {
                random ??= CombatRandom.Shared;
                for (var i = targets.Count - 1; i > 0; i--)
                { var j = random.Next(i + 1); (targets[i], targets[j]) = (targets[j], targets[i]); }
            }
            targets = targets.Take(Math.Max(0, area.TargetMax)).ToList();
        }
        else if (area.Distribution == 1 && targets.Count > area.TargetMax)
            damage = Math.Max(0, (int)(damage * Math.Max(0, area.TargetMax) / targets.Count));
        return targets;
    }
}
