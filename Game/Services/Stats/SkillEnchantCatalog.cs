using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Navislamia.Game.DataAccess.Repositories.Interfaces;

namespace Navislamia.Game.Services.Stats;

/// <summary>
/// One <c>EF_ENHANCE_SKILL</c> (effect_type 32011) master-class skill enchant row: when the character has learned
/// <see cref="EnchantId"/>, its deltas are added to <see cref="TargetId"/> (<c>skill_enchant_link_id</c>).
/// </summary>
public sealed record SkillEnchantDelta(
    int EnchantId,
    int TargetId,
    int CostMp = 0,
    int CostMpPerSkl = 0,
    decimal DelayCastPerSkl = 0m,
    decimal DelayCooltime = 0m,
    int HitBonus = 0,
    int ProbabilityOnHit = 0,
    int StateLevelBase = 0,
    decimal StateLevelPerSkl = 0m,
    decimal StateSecond = 0m,
    decimal StateSecondPerLevel = 0m,
    IReadOnlyDictionary<int, decimal> Vars = null);

/// <summary>
/// Embedded catalogue of all 45 <c>effect_type = 32011</c> master skill enchantments (<c>skill-enchants.json</c>).
/// Applies deltas to both active skills (<see cref="Apply"/>) and passive skill <c>var</c> arrays
/// (<see cref="ApplyVars"/>) with a zero-allocation fast path when no enchant matches.
/// </summary>
public static class SkillEnchantCatalog
{
    public const int EffectType = 32011;

    private static readonly Lazy<FrozenDictionary<int, SkillEnchantDelta[]>> ByTarget = new(() =>
    {
        using var stream = typeof(SkillEnchantCatalog).Assembly
            .GetManifestResourceStream("Navislamia.SkillEnchants.json")
            ?? throw new InvalidOperationException("The embedded skill enchant list is missing");
        var rows = JsonSerializer.Deserialize<Row[]>(stream) ?? Array.Empty<Row>();
        return rows.Select(r => new SkillEnchantDelta(
                r.EnchantId, r.TargetId, r.CostMp, r.CostMpPerSkl, r.DelayCastPerSkl, r.DelayCooltime,
                r.HitBonus, r.ProbabilityOnHit, r.StateLevelBase, r.StateLevelPerSkl,
                r.StateSecond, r.StateSecondPerLevel,
                r.Vars?.ToDictionary(kv => int.Parse(kv.Key, CultureInfo.InvariantCulture), kv => kv.Value)))
            .GroupBy(d => d.TargetId)
            .ToFrozenDictionary(g => g.Key, g => g.ToArray());
    });

    private static readonly Lazy<FrozenSet<int>> KnownEnchantIds = new(() =>
        ByTarget.Value.Values.SelectMany(list => list).Select(d => d.EnchantId).ToFrozenSet());

    public static bool IsEnchantSkill(int skillId) => KnownEnchantIds.Value.Contains(skillId);

    public static IReadOnlyList<SkillEnchantDelta> ForTarget(int targetSkillId) =>
        ByTarget.Value.TryGetValue(targetSkillId, out var list) ? list : Array.Empty<SkillEnchantDelta>();

    /// <summary>Applies all learned <c>32011</c> enchant deltas for <paramref name="fields"/>.</summary>
    public static CastableBuffFields Apply(CastableBuffFields fields, IReadOnlyDictionary<int, byte> learnedSkills)
    {
        if (learnedSkills is null || learnedSkills.Count == 0
            || !ByTarget.Value.TryGetValue(fields.SkillId, out var enchants))
        {
            return fields;
        }

        decimal[] patchedVars = null;
        var modified = false;
        foreach (var delta in enchants)
        {
            if (!learnedSkills.TryGetValue(delta.EnchantId, out var level) || level == 0)
            {
                continue;
            }

            modified = true;
            fields = fields with
            {
                CostMp = fields.CostMp + delta.CostMp * level,
                CostMpPerSkl = fields.CostMpPerSkl + delta.CostMpPerSkl * level,
                DelayCastPerSkl = fields.DelayCastPerSkl + delta.DelayCastPerSkl * level,
                DelayCooltime = fields.DelayCooltime + delta.DelayCooltime * level,
                HitBonus = fields.HitBonus + delta.HitBonus * level,
                ProbabilityOnHit = fields.ProbabilityOnHit + delta.ProbabilityOnHit * level,
                StateLevelBase = fields.StateLevelBase + delta.StateLevelBase * level,
                StateLevelPerSkill = fields.StateLevelPerSkill + delta.StateLevelPerSkl * level,
                StateSecond = fields.StateSecond + delta.StateSecond * level,
                StateSecondPerLevel = fields.StateSecondPerLevel + delta.StateSecondPerLevel * level
            };

            if (delta.Vars is { Count: > 0 })
            {
                if (patchedVars is null)
                {
                    patchedVars = new decimal[Math.Max(20, fields.Vars?.Length ?? 0)];
                    if (fields.Vars is not null)
                    {
                        Array.Copy(fields.Vars, patchedVars, fields.Vars.Length);
                    }
                }

                foreach (var (index, value) in delta.Vars)
                {
                    if (index >= 0 && index < patchedVars.Length)
                    {
                        patchedVars[index] += value * level;
                    }
                }
            }
        }

        return modified && patchedVars is not null ? fields with { Vars = patchedVars } : fields;
    }

    /// <summary>Applies all learned <c>32011</c> var deltas for a passive skill (e.g. 31212 → 31211, 21221 → 21220, 21522 → 21521).</summary>
    public static IReadOnlyList<decimal> ApplyVars(int targetSkillId, IReadOnlyList<decimal> vars,
        IReadOnlyDictionary<int, byte> learnedSkills)
    {
        if (vars is null || learnedSkills is null || learnedSkills.Count == 0
            || !ByTarget.Value.TryGetValue(targetSkillId, out var enchants))
        {
            return vars;
        }

        decimal[] patched = null;
        foreach (var delta in enchants)
        {
            if (delta.Vars is not { Count: > 0 }
                || !learnedSkills.TryGetValue(delta.EnchantId, out var level) || level == 0)
            {
                continue;
            }

            if (patched is null)
            {
                patched = new decimal[Math.Max(20, vars.Count)];
                for (var i = 0; i < vars.Count; i++) patched[i] = vars[i];
            }

            foreach (var (index, value) in delta.Vars)
            {
                if (index >= 0 && index < patched.Length)
                {
                    patched[index] += value * level;
                }
            }
        }

        return patched ?? vars;
    }

    /// <summary>Applies <c>32011</c> var deltas to an <see cref="ActivePassive"/> rule (e.g. 31212 → 31211, 21221 → 21220).</summary>
    public static ActivePassive ApplyRule(ActivePassive rule, IReadOnlyDictionary<int, byte> learnedSkills)
    {
        if (rule is null) return null;
        var updated = ApplyVars(rule.SkillId, rule.Vars, learnedSkills);
        return ReferenceEquals(updated, rule.Vars) ? rule : rule with { Vars = updated };
    }

    /// <summary>Applies <c>32011</c> var deltas to a <see cref="ParamBasedEffect"/> (e.g. 21522 → 21521).</summary>
    public static ParamBasedEffect ApplyParam(int targetSkillId, int skillLevel, ParamBasedEffect effect,
        IReadOnlyDictionary<int, byte> learnedSkills)
    {
        if (learnedSkills is null || learnedSkills.Count == 0
            || !ByTarget.Value.TryGetValue(targetSkillId, out var enchants))
        {
            return effect;
        }

        var ratioA = effect.RatioA;
        var ratioB = effect.RatioB;
        var changed = false;
        foreach (var delta in enchants)
        {
            if (delta.Vars is not { Count: > 0 }
                || !learnedSkills.TryGetValue(delta.EnchantId, out var enchantLevel) || enchantLevel == 0)
            {
                continue;
            }

            // Set 1: var1 (baseA), var2 (perLevelA), var4 (baseB), var5 (perLevelB)
            // Set 2: var7 (baseA), var8 (perLevelA), var10 (baseB), var11 (perLevelB)
            if (delta.Vars.TryGetValue(1, out var da0)) { ratioA += (float)da0 * enchantLevel; changed = true; }
            if (delta.Vars.TryGetValue(2, out var da1)) { ratioA += (float)da1 * enchantLevel * skillLevel; changed = true; }
            if (delta.Vars.TryGetValue(4, out var db0)) { ratioB += (float)db0 * enchantLevel; changed = true; }
            if (delta.Vars.TryGetValue(5, out var db1)) { ratioB += (float)db1 * enchantLevel * skillLevel; changed = true; }
            if (delta.Vars.TryGetValue(7, out var da2)) { ratioA += (float)da2 * enchantLevel; changed = true; }
            if (delta.Vars.TryGetValue(8, out var da3)) { ratioA += (float)da3 * enchantLevel * skillLevel; changed = true; }
            if (delta.Vars.TryGetValue(10, out var db2)) { ratioB += (float)db2 * enchantLevel; changed = true; }
            if (delta.Vars.TryGetValue(11, out var db3)) { ratioB += (float)db3 * enchantLevel * skillLevel; changed = true; }
        }

        return changed ? effect with { RatioA = ratioA, RatioB = ratioB } : effect;
    }

    private sealed record Row(
        int EnchantId,
        int TargetId,
        int CostMp = 0,
        int CostMpPerSkl = 0,
        decimal DelayCastPerSkl = 0m,
        decimal DelayCooltime = 0m,
        int HitBonus = 0,
        int ProbabilityOnHit = 0,
        int StateLevelBase = 0,
        decimal StateLevelPerSkl = 0m,
        decimal StateSecond = 0m,
        decimal StateSecondPerLevel = 0m,
        Dictionary<string, decimal> Vars = null);
}
