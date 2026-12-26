using System;
using System.Collections.Generic;
using Navislamia.Game.DataAccess.Repositories.Interfaces;

namespace Navislamia.Game.Services.Buffs;

/// <summary>What each enhancement of the bound skill card changes besides the effect's own values (<c>*_per_enhance</c>).</summary>
public readonly record struct SkillEnhanceSteps(int CostMp = 0, decimal DelayCastMode = 0m, decimal DelayCooltimeMode = 0m,
    decimal StateLevel = 0m, decimal StateSecond = 0m, int HitBonus = 0, decimal Hate = 0m);

/// <summary>
/// The enhancement of a bound skill card on the spell it carries (<c>StructSkill::GetEnhance</c>, set by
/// <c>StructCreature::BindSkillCard</c>).
/// </summary>
/// <remarks>
/// Every official formula adds the enhancement to a term as <c>var[a] + var[b] × level + var[c] × enhance</c>. It is
/// therefore folded into the constant <c>var[a]</c> once, when the cast is judged, and the formulas stay as they are. The
/// few that have no constant term read <see cref="CastableBuffFields.Enhance"/>.
/// </remarks>
public static class SkillEnhancement
{
    private static readonly (int Into, int From)[] Plain = { (0, 2), (3, 5) };
    private static readonly (int Into, int From)[] Physical = { (0, 10), (2, 11) };
    private static readonly (int Into, int From)[] Heal = { (2, 6), (4, 7) };

    /// <summary><c>StructSkill.cpp</c> and <c>StructSkillProp.cpp</c>: by effect, the constant each per-enhance value adds to.</summary>
    private static readonly Dictionary<int, (int Into, int From)[]> Terms = new()
    {
        [101] = new[] { (0, 4), (5, 7), (8, 10) },
        [103] = new[] { (0, 4), (2, 5) },
        [105] = new[] { (0, 5) },
        [106] = new[] { (0, 4), (5, 7), (8, 10) },
        [111] = new[] { (0, 4), (2, 7) },
        [112] = new[] { (0, 8), (5, 9) },
        [113] = new[] { (0, 4) },
        [117] = new[] { (0, 4), (2, 5) },
        [125] = new[] { (0, 4), (2, 5), (6, 8) },
        [131] = new[] { (0, 4), (5, 7), (8, 10) },
        [132] = new[] { (0, 4), (5, 7), (8, 10) },
        [151] = new[] { (0, 4), (5, 7), (8, 10) },
        [152] = new[] { (0, 4), (5, 7), (8, 10) },
        [201] = new[] { (0, 2) },
        [203] = new[] { (0, 4), (2, 5) },
        [211] = new[] { (0, 5) },
        [212] = new[] { (0, 8), (5, 9) },
        [213] = new[] { (0, 4) },
        [214] = new[] { (0, 8), (5, 9) },
        [231] = Plain, [232] = Plain, [233] = Plain, [234] = Plain,
        [235] = new[] { (0, 2), (3, 5), (6, 8), (9, 11) },
        [236] = new[] { (0, 2) },
        [237] = Plain, [238] = Plain, [239] = Plain,
        [240] = new[] { (5, 9), (7, 10) },
        [241] = Plain, [261] = Plain,
        [262] = new[] { (0, 2) },
        [263] = Plain,
        [264] = new[] { (0, 2) },
        [265] = Plain,
        [266] = new[] { (0, 2), (3, 5), (6, 8), (9, 11) },
        [267] = new[] { (0, 2) },
        [268] = Plain, [269] = Plain,
        [271] = new[] { (0, 2), (3, 5), (10, 11) },
        [272] = new[] { (0, 2), (3, 5), (10, 11) },
        [273] = new[] { (0, 2), (3, 5), (6, 8), (9, 11), (18, 19) },
        [304] = new[] { (1, 3), (5, 7), (8, 9), (11, 13) },
        [305] = new[] { (0, 2), (3, 5), (6, 8), (9, 11) },
        [306] = new[] { (0, 2), (3, 5), (6, 8) },
        [308] = new[] { (3, 5), (6, 8), (9, 11) },
        [309] = new[] { (1, 3), (4, 6) },
        [310] = new[] { (12, 14), (15, 17) },
        [401] = new[] { (1, 3) },
        [501] = Heal, [502] = Heal,
        [511] = new[] { (0, 4), (2, 5) },
        [512] = new[] { (0, 4), (2, 5) },
        [513] = Plain,
        [521] = Heal, [522] = Heal,
        [701] = new[] { (0, 2) },
        [702] = new[] { (0, 2) },
        [900] = new[] { (0, 7), (5, 9) },
        [901] = new[] { (0, 7), (2, 8), (5, 9) },
        [902] = new[] { (0, 7), (5, 9) },
        [903] = new[] { (0, 7), (2, 8), (5, 9) },
        [904] = new[] { (0, 7), (2, 8), (5, 9) },
        [1001] = new[] { (2, 5) },
        [30001] = Physical, [30002] = Physical, [30003] = Physical,
        [30006] = new[] { (0, 4), (2, 5) },
        [30009] = Physical, [30010] = Physical, [30011] = Physical, [30012] = Physical,
        [30013] = new[] { (0, 13), (2, 11) },
        [30014] = new[] { (0, 11), (2, 12) },
        [30015] = new[] { (0, 11), (2, 12) },
        [30016] = Physical, [30018] = Physical,
        [30019] = new[] { (5, 9), (7, 10) },
        [30020] = new[] { (0, 10), (2, 11), (12, 14), (15, 17) },
        [30501] = new[] { (0, 9), (2, 10), (4, 11) },
        [30601] = new[] { (0, 10), (3, 11) },
        [32021] = new[] { (0, 2), (3, 5), (6, 10), (8, 11) },
        [32061] = new[] { (0, 2) }, [32062] = new[] { (0, 2) }, [32063] = new[] { (0, 2) },
        [32141] = new[] { (0, 4), (2, 5) },
        [32251] = new[] { (0, 18), (2, 19) }
    };

    public static CastableBuffFields Apply(CastableBuffFields fields, int enhance)
    {
        if (enhance <= 0) return fields;
        var steps = fields.PerEnhance;
        return fields with
        {
            Enhance = enhance,
            Vars = Fold(fields.EffectType, fields.Vars, enhance),
            CostMp = fields.CostMp + steps.CostMp * enhance,
            // The cast delay is scaled whole, the cool time by its constant part alone (GetCastDelay, GetCoolTime).
            DelayCast = fields.DelayCast * Scale(steps.DelayCastMode, enhance),
            DelayCastPerSkl = fields.DelayCastPerSkl * Scale(steps.DelayCastMode, enhance),
            DelayCooltime = fields.DelayCooltime * Scale(steps.DelayCooltimeMode, enhance),
            StateLevelBase = fields.StateLevelBase + (int)(steps.StateLevel * enhance),
            // An untimed state (an aura) stays untimed.
            StateSecond = fields.StateSecond < 0m ? fields.StateSecond : fields.StateSecond + (int)(steps.StateSecond * enhance),
            HitBonus = fields.HitBonus + steps.HitBonus * enhance,
            HateBasic = fields.HateBasic + (int)(steps.Hate * enhance)
        };
    }

    private static decimal Scale(decimal mode, int enhance) => Math.Max(0m, mode * enhance + 1m);

    private static decimal[] Fold(int effectType, decimal[] vars, int enhance)
    {
        if (vars is null) return null;
        var folded = (decimal[])vars.Clone();
        decimal V(int i) => i < vars.Length ? vars[i] : 0m;
        if (effectType == 353)
        {
            // FIRE_AREA_EFFECT_HEAL multiplies its three heals.
            for (var i = 0; i < 6 && i < folded.Length; i++) folded[i] *= V(11) * enhance + 1m;
            return folded;
        }

        if (!Terms.TryGetValue(effectType, out var terms)) return vars;
        foreach (var (into, from) in terms)
        {
            if (into < folded.Length) folded[into] += V(from) * enhance;
        }

        return folded;
    }
}
