using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Serilog;

namespace Navislamia.Game.Services.Buffs;

/// <summary>
/// The castable skills, frozen at startup like every other catalog, so a cast never queries the database.
/// </summary>
/// <remarks>
/// Classifies each skill into a <see cref="SkillCastKind"/> once, so the cast path switches on an enum
/// rather than re-deriving effect types per request. Everything not classified is simply not castable.
/// </remarks>
public class BuffCatalog : IBuffCatalog
{
    public const int MagicSingleDamage = 231;
    public const int AddState = 301;
    public const int AddRegionState = 302;
    public const int AddHp = 501;
    public const int AddHpMp = 505;
    public const int AddRegionHpMp = 508;
    public const int AddRegionHp = 521;
    public const int Summon = 601;
    public const int Unsummon = 602;
    public const int Taming = 603;
    public const int ToggleAura = 701;
    public const int ToggleDifferentialAura = 702;
    public const int PhysicalSingleDamage = 30001;
    public const int Resurrection = 504;
    public const int ResurrectionWithRecover = 30501;

    /// <summary>
    /// EF_ACTIVATE_FIELD_PROP (0x251D). This is how a portal is used: the client casts the prop's
    /// activate skill at the prop's handle.
    /// </summary>
    public const int ActivateFieldProp = 9501;

    /// <summary>
    /// <c>EF_REGION_HEAL_BY_FIELD_PROP</c> (9502) and <c>EF_AREA_EFFECT_HEAL_BY_FIELD_PROP</c> (9503): the HuntaHolic
    /// healing props' skills, cast at the prop like 9501 (<see cref="SkillCastKind.PropHeal"/>).
    /// </summary>
    public const int RegionHealByFieldProp = 9502;

    /// <inheritdoc cref="RegionHealByFieldProp"/>
    public const int AreaEffectHealByFieldProp = 9503;

    /// <summary>
    /// The three creature spells of Epic 7.3 — summon (4001), unsummon (4002) and taming (4003) — whose
    /// effect types are 601/602/603. The skill id is part of the classification key: effect type 603
    /// alone would also cover 4004, a second taming skill that the 7.3 client's skill table does not
    /// carry, and our key (the effect type) is wider than the reference's per-skill entry.
    /// </summary>
    public const int SummonSkill = 4001;

    /// <inheritdoc cref="SummonSkill"/>
    public const int UnsummonSkill = 4002;

    /// <inheritdoc cref="SummonSkill"/>
    public const int TamingSkill = 4003;

    /// <summary>Effect 604 of the two instance game spells (<see cref="SkillCastKind.InstanceGame"/>).</summary>
    public const int InstanceGameEffect = 604;

    /// <summary>The official effect types of <see cref="SkillCastKind.RespawnMonster"/>, <see cref="SkillCastKind.CastingCancel"/>,
    /// <see cref="SkillCastKind.StateByItem"/> and <see cref="SkillCastKind.RemoveBadState"/> (SkillBase.h).</summary>
    public const int RespawnMonsterWithDiffCode = 6;

    /// <inheritdoc cref="RespawnMonsterWithDiffCode"/>
    public const int CastingCancelWithAddState = 304;

    /// <inheritdoc cref="RespawnMonsterWithDiffCode"/>
    public const int AddStateByUsingItem = 314;

    /// <inheritdoc cref="RespawnMonsterWithDiffCode"/>
    public const int RemoveBadStateEffect = 401;
    public const int RemoveGoodStateEffect = 402;
    public const int RemoveBadStateWithStateEffect = 30601;
    public const int RegionHealGroundEffect = 353;
    public const int HealMpEffect = 512;
    public const int HealPercentEffect = 507;
    public const int HealByTargetHpEffect = 502;
    public const int HealAreaPercentEffect = 522;
    public const int ChainHealEffect = 32063;
    public const int EnergyHealEffect = 32261;
    public const int UnsummonAndAddStateEffect = 605;
    public const int CorpseExplosionEffect = 1001;
    public const int CorpseAbsorbEffect = 511;
    public const int CorpseBlastEffect = 265;
    public const int CreateItemEffect = 9001;
    public const int LottoEffect = 30701;

    /// <summary><c>SKILL_TOWN_PORTAL</c>, <c>SKILL_RETURN_FEATHER</c>, <c>SKILL_RETURN_BACK_FEATHER</c> (StructSkill.h:323-338).</summary>
    public const int TownPortalSkill = 6007;

    /// <inheritdoc cref="TownPortalSkill"/>
    public const int ReturnFeatherSkill = 6020;

    /// <inheritdoc cref="TownPortalSkill"/>
    public const int ReturnBackFeatherSkill = 6021;

    public const int WarpToDeathmatchRankedSkill = 64816;
    public const int WarpToDeathmatchFreeSkill = 64817;
    public const int WarpToHuntaholicLobbySkill = 64818;
    public const int InstanceGameExitSkill = 64827;

    public static readonly int[] CastableEffectTypes =
    {
        0, 117, 125, 151, 152, 233, 234, 235, 237, 238, 239, 240, 265, 267, 273,
        307, 310, 311, 312, 313, 353, 381, 382, 383, 384, 402, 502, 507, 511, 512, 522, 605,
        900, 901, 902, 903, 904, 1001, 9001,
        30002, 30003, 30004, 30006, 30008, 30009, 30015, 30017, 30018, 30019, 30020,
        30601, 30701, 32021, 32061, 32062, 32063, 32251, 32261,
        MagicSingleDamage, AddState, AddRegionState, AddHp, AddHpMp, AddRegionHpMp, AddRegionHp, ToggleAura, ToggleDifferentialAura,
        PhysicalSingleDamage, ActivateFieldProp, Summon, Unsummon, Taming, Resurrection, ResurrectionWithRecover,
        InstanceGameEffect, RegionHealByFieldProp, AreaEffectHealByFieldProp,
        RespawnMonsterWithDiffCode, CastingCancelWithAddState, AddStateByUsingItem, RemoveBadStateEffect,
        30011, 30012, 30013, 30016, 232, 241, 261, 262, 263, 271
    };

    /// <summary>
    /// Player, party, region and summon targets resolved by the support cast path.
    /// </summary>
    public static readonly int[] SupportedTargets =
    {
        (int)SkillTarget.Target,
        (int)SkillTarget.RegionWith,
        (int)SkillTarget.RegionWithout,
        (int)SkillTarget.Region,
        (int)SkillTarget.ExceptCaster,
        (int)SkillTarget.Party,
        (int)SkillTarget.Summon,
        (int)SkillTarget.PartySummon,
        (int)SkillTarget.SelfWithSummon,
        (int)SkillTarget.PartyWithSummon,
        (int)SkillTarget.Master,
        (int)SkillTarget.SelfWithMaster
    };

    private readonly ILogger _logger = Log.ForContext<BuffCatalog>();
    private readonly FrozenDictionary<int, CastableBuffFields> _skills;

    public BuffCatalog(ISkillResourceRepository repository)
    {
        var skills = new Dictionary<int, CastableBuffFields>();
        foreach (var row in repository.GetCastableSkills())
        {
            if (TryClassify(row, out var fields))
            {
                skills[row.SkillId] = fields;
            }
        }

        _skills = skills.ToFrozenDictionary();
        _logger.Debug("Loaded {count} castable skills: {kinds}", _skills.Count,
            string.Join(", ", _skills.Values.CountBy(skill => skill.Kind).Select(pair => $"{pair.Value} {pair.Key}")));
    }

    public int Count => _skills.Count;

    /// <summary><c>casting_type</c> and <c>casting_level</c> are text columns holding 0, 1 or 2.</summary>
    private static byte SmallNumber(string value) =>
        byte.TryParse(value, System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out var number) ? number : (byte)0;

    public bool TryGet(int skillId, out CastableBuffFields fields)
    {
        return _skills.TryGetValue(skillId, out fields);
    }

    public static bool TryClassify(CastableSkillRow row, out CastableBuffFields fields)
    {
        fields = default;
        if (!TryResolveKind(row, out var kind))
        {
            return false;
        }

        // A buff, an aura and a debuff ARE a state; a heal, an attack, a prop activation and a creature
        // spell carry their effect themselves.
        if (kind is not (SkillCastKind.Heal or SkillCastKind.PhysicalAttack or SkillCastKind.MagicAttack
                or SkillCastKind.ActivateProp or SkillCastKind.PropHeal or SkillCastKind.Summon or SkillCastKind.Unsummon
                or SkillCastKind.Taming or SkillCastKind.Resurrection or SkillCastKind.InstanceGame or SkillCastKind.Energy
                or SkillCastKind.Return or SkillCastKind.RemoveBadState or SkillCastKind.CastingCancel
                or SkillCastKind.RespawnMonster or SkillCastKind.Hate or SkillCastKind.Trap
                or SkillCastKind.UnsummonWithState or SkillCastKind.Corpse or SkillCastKind.CreateItem
                or SkillCastKind.Lotto)
            && row.EffectType is not (310 or 311 or 312)
            && (row.StateId is null || row.StateId == 0))
        {
            return false;
        }

        fields = new CastableBuffFields(
            row.SkillId,
            kind,
            row.StateId ?? 0,
            row.ToggleGroup,
            row.Vars,
            row.StateSecond,
            row.StateSecondPerLevel,
            row.StateLevelBase,
            row.StateLevelPerSkill,
            row.CostMp,
            row.CostMpPerSkl,
            row.DelayCast,
            row.DelayCastPerSkl,
            row.DelayCommon,
            row.DelayCooltime,
            row.DelayCooltimePerSkl,
            row.RequiredLevel,
            row.HitBonus,
            row.Percentage,
            row.CriticalBonus,
            row.CriticalBonusPerSkl,
            row.EffectType,
            row.Target,
            row.RequiredTarget,
            row.CastRange,
            row.ProbabilityOnHit,
            row.ProbabilityIncBySlv,
            SmallNumber(row.CastingType),
            SmallNumber(row.CastingLevel),
            // is_passive marks the cancellable skills in this data: 976 of the 977 with a cast delay carry it,
            // and StructSkill::Cancel refuses a skill without it.
            row.IsPassive,
            row.IsHarmful,
            row.HateMod,
            row.HateBasic,
            row.HatePerSkl, row.ValidRange, row.UseOnSelf, row.UseOnParty,
            row.UseOnNeutral, row.UseOnCharacter, row.UseOnSummon, row.ElementalType, row.CostEnergy, row.CostEnergyPerSkl,
            row.IsSpellAct, row.IsCorpse, row.CostHp, row.CostHpPerSkl, row.CostHpPer, row.CostHpPerSklPer,
            row.CostMpPer, row.CostMpPerSklPer, row.RequiredHp, row.RequiredMp, row.CoolTimeGroup, row.Needs,
            row.PerEnhance);
        return true;
    }

    private static bool TryResolveKind(CastableSkillRow row, out SkillCastKind kind)
    {
        if (row.SkillId == 2631 && row.EffectType == 0) { kind = SkillCastKind.Energy; return true; }
        kind = default;

        if (row.EffectType is ToggleAura or ToggleDifferentialAura)
        {
            kind = SkillCastKind.Aura;
            return true;
        }

        // The prop itself decides what the cast does, so the target is a prop handle rather than one
        // of the SkillTargets, and no state is involved.
        if (row.EffectType == ActivateFieldProp)
        {
            kind = SkillCastKind.ActivateProp;
            return true;
        }

        if (row.EffectType is RegionHealByFieldProp or AreaEffectHealByFieldProp)
        {
            kind = SkillCastKind.PropHeal;
            return true;
        }

        // The three creature spells (4001/4002/4003), keyed on the skill id as well as the effect type:
        // 603 alone would also cover 4004, which the 7.3 client does not carry.
        if (row.SkillId is SummonSkill or UnsummonSkill or TamingSkill)
        {
            if (row.EffectType is not (Summon or Unsummon or Taming))
            {
                return false;
            }

            kind = row.EffectType switch
            {
                Summon => SkillCastKind.Summon,
                Unsummon => SkillCastKind.Unsummon,
                _ => SkillCastKind.Taming
            };
            return true;
        }

        switch (row.EffectType)
        {
            case RemoveBadStateEffect or RemoveGoodStateEffect or RemoveBadStateWithStateEffect:
                kind = SkillCastKind.RemoveBadState; return true;
            case CastingCancelWithAddState: kind = SkillCastKind.CastingCancel; return true;
            case RespawnMonsterWithDiffCode: kind = SkillCastKind.RespawnMonster; return true;
            case AddStateByUsingItem: kind = SkillCastKind.StateByItem; return true;
            case 900 or 901 or 902 or 903 or 904: kind = SkillCastKind.Hate; return true;
            case 381 or 382 or 383 or 384: kind = SkillCastKind.Trap; return true;
            case UnsummonAndAddStateEffect: kind = SkillCastKind.UnsummonWithState; return true;
            case CorpseExplosionEffect or CorpseAbsorbEffect or CorpseBlastEffect: kind = SkillCastKind.Corpse; return true;
            case CreateItemEffect: kind = SkillCastKind.CreateItem; return true;
            case LottoEffect: kind = SkillCastKind.Lotto; return true;
        }

        // The return items' spells, dispatched on their ids too (StructSkill.cpp:2748-2759).
        if (row.SkillId is TownPortalSkill or ReturnFeatherSkill or ReturnBackFeatherSkill)
        {
            kind = SkillCastKind.Return;
            return row.EffectType == InstanceGameEffect;
        }

        // StructSkill::ProcSkill dispatches the instance-game warp spells on their ids (effect 604).
        if (row.SkillId is WarpToDeathmatchRankedSkill or WarpToDeathmatchFreeSkill
            or WarpToHuntaholicLobbySkill or InstanceGameExitSkill)
        {
            kind = SkillCastKind.InstanceGame;
            return row.EffectType == InstanceGameEffect;
        }

        // A resurrection on a character (tf_avatar) or on a summon (4202 / tf_summon).
        if (row.EffectType is Resurrection or ResurrectionWithRecover)
        {
            if (!row.UseOnCharacter && !row.UseOnSummon)
            {
                return false;
            }

            kind = SkillCastKind.Resurrection;
            return true;
        }

        if (SkillAreaRules.IsSupportedDamage(row.EffectType) && row.EffectType is not (101 or 201 or 30001 or 231))
        {
            if (!row.IsHarmful && row.EffectType is not (261 or 267 or 30011)) return false;
            if (row.Target is not (1 or 2 or 3 or 4 or 6 or 31 or 41)) return false;
            if (!SkillAreaRules.IsArea(row.EffectType) && row.Target is not (1 or 6 or 41)) return false;
            kind = SkillAreaRules.IsMagical(row.EffectType)
                ? SkillCastKind.MagicAttack : SkillCastKind.PhysicalAttack;
            return true;
        }

        // Existing single-target families retain their target gate.
        if (row.EffectType is PhysicalSingleDamage or 125 or 30003 or 30006 or MagicSingleDamage)
        {
            if (row.Target != (int)SkillTarget.Target || !row.IsHarmful)
            {
                return false;
            }

            kind = row.EffectType is PhysicalSingleDamage or 125 or 30003 or 30006
                ? SkillCastKind.PhysicalAttack
                : SkillCastKind.MagicAttack;
            return true;
        }

        if (row.EffectType is AddHp or AddHpMp or AddRegionHpMp or AddRegionHp
            or RegionHealGroundEffect or HealByTargetHpEffect or HealPercentEffect
            or HealMpEffect or HealAreaPercentEffect or ChainHealEffect or EnergyHealEffect)
        {
            if (row.IsHarmful || !SupportedTargets.Contains(row.Target))
            {
                return false;
            }

            kind = SkillCastKind.Heal;
            return true;
        }

        if (row.EffectType is not (AddState or AddRegionState or 307 or 310 or 311 or 312 or 313))
        {
            return false;
        }

        if (row.IsHarmful)
        {
            if (row.Target is not (1 or 2 or 3 or 4 or 6 or 31))
            {
                return false;
            }

            kind = SkillCastKind.Debuff;
            return true;
        }

        if (!SupportedTargets.Contains(row.Target))
        {
            return false;
        }

        kind = SkillCastKind.Buff;
        return true;
    }
}
