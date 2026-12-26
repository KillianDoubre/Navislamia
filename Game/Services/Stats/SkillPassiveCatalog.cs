using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Serilog;

namespace Navislamia.Game.Services.Stats;

public class SkillPassiveCatalog : ISkillPassiveCatalog
{
    public const int WeaponMastery = 10001;
    public const int IncreaseBaseAttribute = 10008;
    public const int IncreaseElementalResistance = 10006;
    public const int IncreaseHpMp = 10021;
    public const int IncreaseExtensionAttribute = 10009;
    public const int AmplifyBaseAttribute = 10011;
    public const int HuntingTrainingEffect = 10013;
    public const int IncreaseSummonHpMpSp = 10031;
    public const int AmplifySummonHpMpSp = 10032;

    /// <summary><c>EF_PARAMETER_INC</c>/<c>EF_PARAMETER_AMP</c> as a passive: the triplets of the states 1 and 2.</summary>
    public const int ParameterIncrease = 3;
    public const int ParameterAmplify = 4;
    public const int ArmorMastery = 10010;
    public const int IncreaseStat = 10015;
    public const int SummonItemExpert = 10046;
    public const int WeaponTraining = 31001;
    public const int AmplifyExtensionAttribute = 31003;
    public const int ParamBasedParam = 32301;
    public const int SummonParamBasedParam = 32302;
    public const int SummonParamBasedSummonParam = 32303;
    public const int ParamBasedSummonParam = 32304;

    /// <summary><c>EF_INC_PARAM_AND_HEAL</c> (32271): four flat triplets, and heal ratios read as a rule.</summary>
    public const int ParameterAndHeal = 32271;

    /// <summary>32292: amplifiers under one of the states of <c>var12..var19</c>.</summary>
    public const int AmplifyWhileState = 32292;

    /// <summary>The passives kept as a row (<see cref="ActivePassive"/>) for the code that applies their rule.</summary>
    public static readonly int[] RuleEffectTypes =
    {
        PassiveModifiers.SummonExp, PassiveModifiers.IncreaseDamageByTargetState, PassiveModifiers.AmplifyDamageByTargetState,
        PassiveModifiers.SkillCost, PassiveModifiers.ResistState, PassiveModifiers.PetPickup,
        PassiveModifiers.IncreaseDamageOnLowHp, PassiveModifiers.DamageOnLowHp, PassiveModifiers.Absorb, PassiveModifiers.Steal,
        PassiveModifiers.EnergyUnconsumption, ParameterAndHeal
    };

    // EF_BELT_ON_*: a creature's passives that its master gets while the creature's card is on the belt.
    public const int BeltParameterInc = 10035;
    public const int BeltAttributeInc = 10036;
    public const int BeltAttributeExInc = 10037;
    public const int BeltAttributeEx2Inc = 10038;
    public const int BeltParameterAmp = 10042;
    public const int BeltAttributeAmp = 10043;
    public const int BeltAttributeExAmp = 10044;
    public const int BeltAttributeEx2Amp = 10045;

    /// <summary>
    /// <c>StructPlayer::applyPassiveSkillEffect</c>, <c>CalculateStat.cpp:1492-1500, 1555-1570</c>: six
    /// <c>(base, per level)</c> pairs. The SP regeneration (pair 6) has no stat here.
    /// </summary>
    private static readonly StatTarget[] SummonTargets =
        { StatTarget.MaxHp, StatTarget.MaxMp, StatTarget.MaxSp, StatTarget.HpRegenPoint, StatTarget.MpRegenPoint };

    public static readonly int[] SupportedEffectTypes = { WeaponMastery, IncreaseBaseAttribute, IncreaseHpMp,
        IncreaseElementalResistance, IncreaseExtensionAttribute, AmplifyBaseAttribute, HuntingTrainingEffect,
        IncreaseSummonHpMpSp, AmplifySummonHpMpSp, BeltParameterInc, BeltAttributeInc, BeltAttributeExInc,
        BeltAttributeEx2Inc, BeltParameterAmp, BeltAttributeAmp, BeltAttributeExAmp, BeltAttributeEx2Amp,
        ParameterIncrease, ParameterAmplify, ArmorMastery, IncreaseStat, SummonItemExpert, WeaponTraining,
        AmplifyExtensionAttribute, ParamBasedParam, SummonParamBasedParam, SummonParamBasedSummonParam,
        ParamBasedSummonParam, AmplifyWhileState, PassiveModifiers.SummonExp, PassiveModifiers.IncreaseDamageByTargetState,
        PassiveModifiers.AmplifyDamageByTargetState, PassiveModifiers.SkillCost, PassiveModifiers.ResistState,
        PassiveModifiers.PetPickup,
        PassiveModifiers.IncreaseDamageOnLowHp, PassiveModifiers.DamageOnLowHp, PassiveModifiers.Absorb, PassiveModifiers.Steal, PassiveModifiers.EnergyUnconsumption, ParameterAndHeal };

    /// <summary>
    /// <c>EF_INCREASE_EXTENSION_ATTRIBUTE</c>, <c>CalculateStat.cpp:749-765</c>: <c>var[i] × level</c> onto each target;
    /// the cool time speed is subtracted ("smaller is faster").
    /// </summary>
    private static readonly StatTarget[] ExtensionTargets =
    {
        StatTarget.HpRegenPercentage, StatTarget.HpRegenPoint, StatTarget.MpRegenPercentage, StatTarget.MpRegenPoint,
        StatTarget.BlockChance, StatTarget.BlockDefence, StatTarget.Critical, StatTarget.CriticalPower,
        StatTarget.CastingSpeed, StatTarget.CoolTimeSpeed
    };

    /// <summary>
    /// <c>EF_INCREASE_BASE_ATTRIBUTE</c> (<c>CalculateStat.cpp:681-722</c>, flat) and <c>EF_AMPLIFY_BASE_ATTRIBUTE</c>
    /// (<c>:724-747</c>, <c>m_AttributeAmplifier</c>): <c>var[i] × level</c> onto the same ten stats.
    /// </summary>
    private static readonly StatTarget[] BaseAttributeTargets =
    {
        StatTarget.AttackPointRight, StatTarget.Defence, StatTarget.MagicPoint, StatTarget.MagicDefence,
        StatTarget.AttackSpeed, StatTarget.MoveSpeed, StatTarget.AccuracyRight, StatTarget.MagicAccuracy,
        StatTarget.Avoid, StatTarget.MagicAvoid
    };

    private static readonly StatTarget[] BeltParameters =
    {
        StatTarget.Strength, StatTarget.Vitality, StatTarget.Agility, StatTarget.Dexterity, StatTarget.Intelligence,
        StatTarget.Wisdom, StatTarget.Luck
    };

    private static readonly StatTarget[] BeltExtensions =
    {
        StatTarget.HpRegenPercentage, StatTarget.HpRegenPoint, StatTarget.MpRegenPercentage, StatTarget.MpRegenPoint,
        StatTarget.BlockChance, StatTarget.BlockDefence, StatTarget.Critical, StatTarget.CriticalPower,
        StatTarget.MaxHp, StatTarget.MaxMp
    };

    private static readonly StatTarget[] BeltSpeeds = { StatTarget.CastingSpeed, StatTarget.CoolTimeSpeed };

    /// <summary>The belt effects, all <c>(base, per level)</c> pairs (<c>CalculateStat.cpp:6054-6090, 6216-6310</c>).</summary>
    private static readonly FrozenDictionary<int, (StatTarget[] Targets, bool Amplify)> BeltTargets =
        new Dictionary<int, (StatTarget[], bool)>
        {
            [BeltParameterInc] = (BeltParameters, false),
            [BeltAttributeInc] = (BaseAttributeTargets, false),
            [BeltAttributeExInc] = (BeltExtensions, false),
            [BeltAttributeEx2Inc] = (BeltSpeeds, false),
            [BeltParameterAmp] = (BeltParameters, true),
            [BeltAttributeAmp] = (BaseAttributeTargets, true),
            [BeltAttributeExAmp] = (BeltExtensions, true),
            [BeltAttributeEx2Amp] = (BeltSpeeds, true)
        }.ToFrozenDictionary();

    private static readonly FrozenDictionary<int, StatTarget[]> SlotTargets =
        new Dictionary<int, StatTarget[]>
        {
            [WeaponMastery] = WeaponTargets,
            [WeaponTraining] = WeaponTargets,
            [IncreaseHpMp] = new[]
            {
                StatTarget.MaxHp, StatTarget.MaxMp, StatTarget.None, StatTarget.HpRegenPoint, StatTarget.MpRegenPoint
            },
            [IncreaseStat] = BeltParameters
        }.ToFrozenDictionary();

    /// <summary><c>EF_WEAPON_MASTERY</c> (flat) and <c>EF_WEAPON_TRAINING</c> (amplifiers), five pairs.</summary>
    private static StatTarget[] WeaponTargets => new[]
    {
        StatTarget.AttackPointRight, StatTarget.AttackSpeed, StatTarget.AccuracyRight, StatTarget.MagicPoint,
        StatTarget.Critical
    };

    /// <summary><c>EF_ARMOR_MASTERY</c>: the amplifiers after <c>var0</c>, the class of the armour.</summary>
    private static readonly StatTarget[] ArmorTargets =
    {
        StatTarget.AttackSpeed, StatTarget.Critical, StatTarget.MaxHp, StatTarget.HpRegenPercentage,
        StatTarget.MpRegenPercentage, StatTarget.MaxMp
    };

    /// <summary>
    /// Armor Mastery and its Gaia twin, dispatched on their ids: <c>var0 × level</c> of defence once an armour is worn
    /// (<c>CalculateStat.cpp:1462-1468</c>).
    /// </summary>
    private static readonly int[] ArmorDefenceSkills = { 1201, 1202 };

    private readonly ILogger _logger = Log.ForContext<SkillPassiveCatalog>();
    private readonly FrozenDictionary<int, PassiveEntry> _passives;
    private readonly FrozenDictionary<int, StateEffectTemplate> _summonSp;
    private readonly FrozenDictionary<int, decimal> _firstVars;
    private readonly FrozenDictionary<int, StateEffectTemplate[]> _forSummon;
    private readonly FrozenDictionary<int, decimal[]> _hunting;
    private readonly FrozenDictionary<int, StateEffectTemplate[]> _belt;
    private readonly FrozenDictionary<int, ParamTemplate[]> _paramBased;
    private readonly FrozenDictionary<int, (StateEffectTemplate[] Templates, int[] States)> _whileState;
    private readonly FrozenDictionary<int, CreatureItemRatios> _itemExperts;
    private readonly FrozenDictionary<int, SkillPassiveFields> _rules;

    public SkillPassiveCatalog(ISkillResourceRepository repository)
    {
        var passives = new Dictionary<int, PassiveEntry>();
        var summonSp = new Dictionary<int, StateEffectTemplate>();
        var forSummon = new Dictionary<int, StateEffectTemplate[]>();
        var hunting = new Dictionary<int, decimal[]>();
        var belt = new Dictionary<int, StateEffectTemplate[]>();
        var paramBased = new Dictionary<int, ParamTemplate[]>();
        var whileState = new Dictionary<int, (StateEffectTemplate[], int[])>();
        var itemExperts = new Dictionary<int, CreatureItemRatios>();
        var rules = new Dictionary<int, SkillPassiveFields>();
        foreach (var passive in repository.GetStatPassives())
        {
            if (BeltTargets.TryGetValue(passive.EffectType, out var onBelt))
            {
                belt[passive.SkillId] = Pairs(passive.Vars, onBelt.Targets, onBelt.Amplify);
                continue;
            }

            if (passive.Vars is not null && RuleEffectTypes.Contains(passive.EffectType))
            {
                rules[passive.SkillId] = passive;
            }

            switch (passive.EffectType)
            {
                case ParamBasedParam or SummonParamBasedParam or SummonParamBasedSummonParam or ParamBasedSummonParam:
                    paramBased[passive.SkillId] = ParamTemplates(passive);
                    continue;
                case AmplifyWhileState when passive.Vars is { Length: > 12 }:
                    whileState[passive.SkillId] = (Triplets(passive.Vars, 4, amplify: true),
                        passive.Vars.Skip(12).Select(v => (int)v).Where(v => v != 0).ToArray());
                    continue;
                case SummonItemExpert when passive.Vars is { Length: > 3 } ratios:
                    itemExperts[passive.SkillId] = new CreatureItemRatios((float)ratios[0], (float)ratios[1],
                        (float)ratios[2], (float)ratios[3]);
                    continue;
            }

            if (passive.EffectType is 10031 or 10032 && passive.Vars is { Length: > 5 })
                summonSp[passive.SkillId] = new StateEffectTemplate(StatTarget.MaxSp,
                    (float)passive.Vars[4], (float)passive.Vars[5], passive.EffectType == 10032);
            if (passive.EffectType is IncreaseSummonHpMpSp or AmplifySummonHpMpSp && SummonTemplates(passive) is { Length: > 0 } summon)
                forSummon[passive.SkillId] = summon;
            if (passive.EffectType == HuntingTrainingEffect && passive.Vars is not null)
                hunting[passive.SkillId] = passive.Vars;
            var templates = BuildTemplates(passive);
            if (templates.Count > 0)
            {
                passives[passive.SkillId] = new PassiveEntry(templates.ToArray(), passive.Weapons,
                    passive.WeaponNotRequired,
                    passive.EffectType == ArmorMastery ? (ItemType)(int)passive.Vars[0] : null);
            }
        }

        var byId = repository.GetSkillRows(ArmorDefenceSkills.Append(Creatures.DoubleSummonRules.TechnicalCreatureControlSkill).ToArray())
                   ?? Array.Empty<DataAccess.Repositories.Interfaces.CastableSkillRow>();
        foreach (var row in byId.Where(row => ArmorDefenceSkills.Contains(row.SkillId) && row.Vars is { Length: > 0 }))
        {
            passives[row.SkillId] = new PassiveEntry(
                new[] { new StateEffectTemplate(StatTarget.Defence, 0f, (float)row.Vars[0], false) },
                default, WeaponNotRequired: true, Armor: null, NeedsArmor: true);
        }

        _passives = passives.ToFrozenDictionary();
        _summonSp = summonSp.ToFrozenDictionary();
        _forSummon = forSummon.ToFrozenDictionary();
        _hunting = hunting.ToFrozenDictionary();
        _belt = belt.ToFrozenDictionary();
        _paramBased = paramBased.ToFrozenDictionary();
        _whileState = whileState.ToFrozenDictionary();
        _itemExperts = itemExperts.ToFrozenDictionary();
        _rules = rules.ToFrozenDictionary();
        _firstVars = byId.Where(row => row.SkillId == Creatures.DoubleSummonRules.TechnicalCreatureControlSkill && row.Vars is { Length: > 0 })
            .ToFrozenDictionary(row => row.SkillId, row => row.Vars[0]);
        _logger.Debug("Loaded {count} stat passive skills", _passives.Count);
    }

    public decimal FirstVar(int skillId) => _firstVars.GetValueOrDefault(skillId);

    public IReadOnlyList<StatEffect> ResolveForSummon(int skillId, int skillLevel) =>
        skillLevel > 0 && _forSummon.TryGetValue(skillId, out var templates)
            ? templates.Select(t => t.Resolve(skillLevel)).ToArray() : Array.Empty<StatEffect>();

    public IReadOnlyList<StatEffect> ResolveBelt(int skillId, int skillLevel) =>
        skillLevel > 0 && _belt.TryGetValue(skillId, out var templates)
            ? templates.Select(t => t.Resolve(skillLevel)).Where(e => e.Value != 0f).ToArray() : Array.Empty<StatEffect>();

    public decimal[] HuntingTraining(int skillId) => _hunting.GetValueOrDefault(skillId);

    /// <summary>The pairs of 10031 (flat) or 10032 (amplifier) onto max HP, MP, SP and the HP/MP regeneration.</summary>
    public static StateEffectTemplate[] SummonTemplates(SkillPassiveFields passive)
    {
        return Pairs(passive.Vars, SummonTargets, passive.EffectType == AmplifySummonHpMpSp);
    }

    private static StateEffectTemplate[] Pairs(decimal[] vars, StatTarget[] targets, bool amplify)
    {
        if (vars is null) return Array.Empty<StateEffectTemplate>();
        var templates = new List<StateEffectTemplate>();
        for (var slot = 0; slot < targets.Length && slot * 2 + 1 < vars.Length; slot++)
        {
            var amountBase = (float)vars[slot * 2];
            var perLevel = (float)vars[slot * 2 + 1];
            if (amountBase == 0f && perLevel == 0f) continue;
            templates.Add(new StateEffectTemplate(targets[slot], amountBase, perLevel, amplify));
        }

        return templates.ToArray();
    }

    public IReadOnlyList<StatEffect> ResolveSummonSp(int skillId, int skillLevel) =>
        skillLevel > 0 && _summonSp.TryGetValue(skillId, out var template)
            ? new[] { template.Resolve(skillLevel) } : Array.Empty<StatEffect>();

    public IReadOnlyList<StatEffect> Resolve(int skillId, int skillLevel, ItemType? equippedWeapon) =>
        Resolve(skillId, skillLevel, equippedWeapon, wearsShield: false);

    public IReadOnlyList<StatEffect> Resolve(int skillId, int skillLevel, ItemType? equippedWeapon, bool wearsShield) =>
        Resolve(skillId, new PassiveWearer(equippedWeapon, wearsShield, null), skillLevel);

    public IReadOnlyList<ParamBasedEffect> ResolveParamBased(int skillId, int skillLevel) =>
        skillLevel > 0 && _paramBased.TryGetValue(skillId, out var templates)
            ? templates.Select(t => t.Resolve(skillLevel)).ToArray() : Array.Empty<ParamBasedEffect>();

    public IReadOnlyList<StatEffect> ResolveWhile(int skillId, int skillLevel, IReadOnlyCollection<int> activeStates) =>
        skillLevel > 0 && _whileState.TryGetValue(skillId, out var entry) && entry.States.Any(activeStates.Contains)
            ? entry.Templates.Select(t => t.Resolve(skillLevel)).ToArray() : Array.Empty<StatEffect>();

    public CreatureItemRatios? ItemExpert(int skillId) =>
        _itemExperts.TryGetValue(skillId, out var ratios) ? ratios : null;

    public ActivePassive ResolveRule(int skillId, int skillLevel, PassiveWearer wearer) =>
        skillLevel > 0 && _rules.TryGetValue(skillId, out var rule)
        && SkillWeaponGate.Allows(rule.Weapons, rule.WeaponNotRequired, wearer.Weapon, wearer.Shield)
            ? new ActivePassive(skillId, rule.EffectType, rule.Vars, skillLevel) : null;

    public IReadOnlyList<StatEffect> Resolve(int skillId, PassiveWearer wearer, int skillLevel)
    {
        if (skillLevel <= 0 || !_passives.TryGetValue(skillId, out var entry))
        {
            return Array.Empty<StatEffect>();
        }

        if (!SkillWeaponGate.Allows(entry.Weapons, entry.WeaponNotRequired, wearer.Weapon, wearer.Shield)
            || entry.Armor is { } armor && armor != wearer.Armor || entry.NeedsArmor && !wearer.Armored)
        {
            return Array.Empty<StatEffect>();
        }

        var effects = new StatEffect[entry.Templates.Length];
        for (var i = 0; i < entry.Templates.Length; i++)
        {
            effects[i] = entry.Templates[i].Resolve(skillLevel);
        }

        return effects;
    }

    /// <summary>
    /// <c>count</c> triplets of <c>(mask, base, per level)</c>: the first two and the last two read the first mask, the
    /// third and the fourth the second one (<c>incParameter2</c>).
    /// </summary>
    private static StateEffectTemplate[] Triplets(decimal[] vars, int count, bool amplify)
    {
        var templates = new List<StateEffectTemplate>();
        for (var i = 0; i < count && i * 3 + 2 < vars.Length; i++)
        {
            templates.AddRange(ParameterBitset.Templates(vars[i * 3], second: i is 2 or 3, vars[i * 3 + 1], vars[i * 3 + 2], amplify));
        }

        return templates.ToArray();
    }

    private static ParamTemplate[] ParamTemplates(SkillPassiveFields passive)
    {
        if (passive.Vars is not { Length: > 15 } v)
        {
            return Array.Empty<ParamTemplate>();
        }

        var source = passive.EffectType switch
        {
            SummonParamBasedParam => ParamSource.Master,
            SummonParamBasedSummonParam => ParamSource.Summon,
            ParamBasedSummonParam => ParamSource.MainSummon,
            _ => ParamSource.Self
        };
        return new[] { (Row: 0, Source: 12), (Row: 6, Source: 14) }
            .Select(set => new ParamTemplate(source, (uint)v[set.Source], (uint)v[set.Source + 1],
                (uint)v[set.Row], (float)v[set.Row + 1], (float)v[set.Row + 2],
                (uint)v[set.Row + 3], (float)v[set.Row + 4], (float)v[set.Row + 5]))
            .Where(t => t.TargetA != 0 || t.TargetB != 0)
            .ToArray();
    }

    private readonly record struct ParamTemplate(ParamSource Source, uint SourceA, uint SourceB, uint TargetA, float BaseA,
        float PerLevelA, uint TargetB, float BaseB, float PerLevelB)
    {
        public ParamBasedEffect Resolve(int level) => new(Source, SourceA, SourceB, TargetA, BaseA + PerLevelA * level,
            TargetB, BaseB + PerLevelB * level);
    }

    public static IReadOnlyList<StateEffectTemplate> BuildTemplates(SkillPassiveFields passive)
    {
        switch (passive.EffectType)
        {
            case ParameterIncrease or ParameterAmplify when passive.Vars is not null:
                return Triplets(passive.Vars, 6, passive.EffectType == ParameterAmplify);
            case ParameterAndHeal when passive.Vars is not null:
                return Triplets(passive.Vars, 4, amplify: false);
            case ArmorMastery when passive.Vars is { Length: > 12 }:
                return Pairs(passive.Vars.Skip(1).ToArray(), ArmorTargets, amplify: true);
            case WeaponTraining:
                return Pairs(passive.Vars, SlotTargets[WeaponTraining], amplify: true);
        }

        if (passive.EffectType == IncreaseElementalResistance && passive.Vars is not null)
        {
            var resistances = new List<StateEffectTemplate>();
            for (var i = 0; i < 12 && i + 2 < passive.Vars.Length; i += 3)
            {
                var element = (int)passive.Vars[i];
                if (element is < 0 or > 6) continue;
                resistances.Add(new StateEffectTemplate((StatTarget)((int)StatTarget.NoneResistance + element),
                    (float)passive.Vars[i + 1], (float)passive.Vars[i + 2], false));
            }
            return resistances;
        }
        if (passive.EffectType is IncreaseExtensionAttribute or AmplifyBaseAttribute or IncreaseBaseAttribute
                or AmplifyExtensionAttribute
            && passive.Vars is not null)
        {
            // Ten single per-level values, not (base, per level) pairs: var[i] × level.
            var amplify = passive.EffectType is AmplifyBaseAttribute or AmplifyExtensionAttribute;
            var slots = passive.EffectType is IncreaseExtensionAttribute or AmplifyExtensionAttribute ? ExtensionTargets : BaseAttributeTargets;
            var perLevel = new List<StateEffectTemplate>();
            for (var i = 0; i < slots.Length && i < passive.Vars.Length; i++)
            {
                var value = (float)passive.Vars[i];
                if (value == 0f) continue;
                if (!amplify && slots[i] == StatTarget.CoolTimeSpeed) value = -value;
                perLevel.Add(new StateEffectTemplate(slots[i], 0f, value, amplify));
            }
            return perLevel;
        }

        if (passive.Vars is null || !SlotTargets.TryGetValue(passive.EffectType, out var targets))
        {
            return Array.Empty<StateEffectTemplate>();
        }

        List<StateEffectTemplate> templates = null;
        for (var slot = 0; slot < targets.Length; slot++)
        {
            var baseIndex = slot * 2;
            if (baseIndex + 1 >= passive.Vars.Length)
            {
                break;
            }

            var amountBase = (float)passive.Vars[baseIndex];
            var perLevel = (float)passive.Vars[baseIndex + 1];
            if (amountBase == 0f && perLevel == 0f || targets[slot] == StatTarget.None)
            {
                continue;
            }

            templates ??= new List<StateEffectTemplate>();
            templates.Add(new StateEffectTemplate(targets[slot], amountBase, perLevel, false));
        }

        return (IReadOnlyList<StateEffectTemplate>)templates ?? Array.Empty<StateEffectTemplate>();
    }

    private readonly record struct PassiveEntry(
        StateEffectTemplate[] Templates,
        SkillWeaponFlag Weapons,
        bool WeaponNotRequired,
        ItemType? Armor,
        bool NeedsArmor = false);
}
