using System.Collections.Generic;
using Navislamia.Game.DataAccess.Entities.Enums;

namespace Navislamia.Game.Services.Stats;

public interface ISkillPassiveCatalog
{
    IReadOnlyList<StatEffect> ResolveSummonSp(int skillId, int skillLevel) => System.Array.Empty<StatEffect>();

    /// <summary>
    /// A master's <c>EF_INCREASE_SUMMON_HP_MP_SP</c> (10031) or <c>EF_AMPLIFY_SUMMON_HP_MP_SP</c> (10032) as its summons
    /// get it (<c>m_ParameterForSummon</c>): max HP, MP and SP, HP and MP regeneration.
    /// </summary>
    IReadOnlyList<StatEffect> ResolveForSummon(int skillId, int skillLevel) => ResolveSummonSp(skillId, skillLevel);

    /// <summary>
    /// What a creature's passive gives its master from the belt (<c>EF_BELT_ON_*</c>, 10035-10038 flat and 10042-10045
    /// amplifiers), empty for any other skill. <see cref="Belt.BeltRules.Combine"/> sums the amplifiers.
    /// </summary>
    IReadOnlyList<StatEffect> ResolveBelt(int skillId, int skillLevel) => System.Array.Empty<StatEffect>();

    /// <summary>The <c>var</c> row of an <c>EF_HUNTING_TRAINING</c> skill (10013), null for any other skill.</summary>
    decimal[] HuntingTraining(int skillId) => null;
    IReadOnlyList<StatEffect> Resolve(int skillId, int skillLevel, ItemType? equippedWeapon);

    /// <summary>The same, with the shield slot known: a shield-only passive needs a shield worn.</summary>
    IReadOnlyList<StatEffect> Resolve(int skillId, int skillLevel, ItemType? equippedWeapon, bool wearsShield) =>
        Resolve(skillId, skillLevel, equippedWeapon);

    /// <summary>
    /// <c>var0</c> of a passive read by a rule rather than as a stat: Technical Creature Control (1881), whose
    /// seconds lengthen the double summon. 0 for any other skill.
    /// </summary>
    decimal FirstVar(int skillId) => 0m;

    /// <summary>The same, with the armour known too (<c>EF_ARMOR_MASTERY</c>, 10010, a creature's).</summary>
    IReadOnlyList<StatEffect> Resolve(int skillId, PassiveWearer wearer, int skillLevel) =>
        Resolve(skillId, skillLevel, wearer.Weapon, wearer.Shield);

    /// <summary>The effects a passive takes from other stats (32301-32304), empty for any other skill.</summary>
    IReadOnlyList<ParamBasedEffect> ResolveParamBased(int skillId, int skillLevel) => System.Array.Empty<ParamBasedEffect>();

    /// <summary>What a passive bound to states (32292) gives while one of them is active.</summary>
    IReadOnlyList<StatEffect> ResolveWhile(int skillId, int skillLevel, IReadOnlyCollection<int> activeStates) =>
        System.Array.Empty<StatEffect>();

    /// <summary>The item ratios of an <c>EF_SUMMON_ITEM_EXPERT</c> skill (10046), null for any other.</summary>
    CreatureItemRatios? ItemExpert(int skillId) => null;

    /// <summary>A passive that is a rule (<see cref="PassiveModifiers"/>), null for any other or without its weapon.</summary>
    ActivePassive ResolveRule(int skillId, int skillLevel, PassiveWearer wearer) => null;
}
