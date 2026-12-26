using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Entities.Arcadia;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Services.Buffs;
using Navislamia.Game.Services.Stats;

namespace Navislamia.Game.DataAccess.Repositories;

public class SkillResourceRepository(DbContextOptions<ArcadiaContext> options) : ArcadiaReader(options), ISkillResourceRepository
{
    public IReadOnlyList<ResurrectionSkillRow> GetResurrectionSkills()
    {
        using var context = Open();
        return context.SkillResources
            .AsNoTracking()
            .Where(skill => skill.UseOnCharacter
                            && (skill.EffectType == SkillEffectType.Resurrection
                                || skill.EffectType == SkillEffectType.ResurrectionWithRecover))
            .Select(skill => new ResurrectionSkillRow((int)skill.Id, (int)skill.EffectType, skill.Values))
            .ToList();
    }

    public IReadOnlyList<SkillPassiveFields> GetStatPassives()
    {
        var supported = SkillPassiveCatalog.SupportedEffectTypes;

        using var context = Open();
        return context.SkillResources
            .AsNoTracking()
            .Where(skill => !skill.IsToggle
                            && skill.IsValid != SkillState.Invalid
                            && supported.Contains((int)skill.EffectType))
            .Select(skill => new PassiveRow
            {
                Id = (int)skill.Id,
                EffectType = (int)skill.EffectType,
                Vars = skill.Values,
                OneHandSword = skill.UseWithOneHandSword,
                TwoHandSword = skill.UseWithTwoHandSword,
                DoubleSword = skill.UseWithDoubleSword,
                Dagger = skill.UseWithDagger,
                DoubleDagger = skill.UseWithDoubleDagger,
                Spear = skill.UseWithSpear,
                Axe = skill.UseWithAxe,
                OneHandAxe = skill.UseWithOneHandAxe,
                DoubleAxe = skill.UseWithDoubleAxe,
                OneHandMace = skill.UseWithOneHandMace,
                TwoHandMace = skill.UseWithTwoHandMace,
                Lightbow = skill.UseWithLightbow,
                Heavybow = skill.UseWithHeavybow,
                Crossbow = skill.UseWithCrossbow,
                OneHandStaff = skill.UseWithOneHandStaff,
                TwoHandStaff = skill.UseWithTwoHandStaff,
                Shield = skill.UseWithShieldOnly,
                WeaponNotRequired = skill.UseWithWeaponNotRequired
            })
            .AsEnumerable()
            .Select(row => new SkillPassiveFields(row.Id, row.EffectType, row.Vars, WeaponFlagsOf(row),
                row.WeaponNotRequired))
            .ToList();
    }

    public IReadOnlyList<CastableSkillRow> GetCastableSkills()
    {
        var effectTypes = BuffCatalog.CastableEffectTypes;

        using var context = Open();
        return context.SkillResources
            .AsNoTracking()
            .Where(skill => effectTypes.Contains((int)skill.EffectType)
                            && skill.IsValid != SkillState.Invalid)
            .Select(Row)
            .ToList();
    }

    public IReadOnlyList<CastableSkillRow> GetSkillRowsByEffectType(IReadOnlyCollection<int> effectTypes)
    {
        var wanted = effectTypes.ToArray();
        using var context = Open();
        var ids = context.SkillResources.AsNoTracking()
            .Where(skill => wanted.Contains((int)skill.EffectType))
            .Select(skill => (int)skill.Id)
            .ToList();
        return GetSkillRows(ids);
    }

    public IReadOnlyList<CastableSkillRow> GetSkillRows(IReadOnlyCollection<int> ids)
    {
        if (ids.Count == 0)
        {
            return Array.Empty<CastableSkillRow>();
        }

        var wanted = ids.Select(id => (long)id).ToArray();

        using var context = Open();
        return context.SkillResources
            .AsNoTracking()
            .Where(skill => wanted.Contains(skill.Id))
            .Select(Row)
            .ToList();
    }

    /// <summary>The one projection of a castable skill: a column left out reads as zero, so it is written once.</summary>
    private static readonly Expression<Func<SkillResourceEntity, CastableSkillRow>> Row = skill =>
        new CastableSkillRow(
            (int)skill.Id,
            (int)skill.EffectType,
            skill.IsHarmful,
            (int)skill.Target,
            (int?)skill.StateId,
            skill.ToggleGroup,
            skill.Values,
            skill.StateSecond,
            skill.StateSecondPerLevel,
            skill.StateLevelBase,
            skill.StateLevelPerSkill,
            skill.CostMp,
            skill.CostMpPerSkl,
            skill.DelayCast,
            skill.DelayCastPerSkl,
            skill.DelayCommon,
            skill.DelayCooltime,
            skill.DelayCooltimePerSkl,
            skill.RequiredLevel,
            skill.HitBonus,
            skill.Percentage,
            skill.CriticalBonus,
            skill.CriticalBonusPerSkl,
            (int)skill.RequiredTarget,
            skill.CastRange,
            skill.ProbabilityOnHit,
            skill.ProbabilityIncBySlv,
            skill.CastingType,
            skill.CastingLevel,
            skill.IsPassive,
            skill.UseOnCharacter,
            skill.HateMod,
            skill.HateBasic,
            skill.HatePerSkill, skill.ValidRange, skill.UseOnSelf, skill.UseOnParty,
            skill.UseOnNeutral, skill.UseOnSummon, (int)skill.ElementalType, skill.CostEnergy, skill.CostEnergyPerSkl,
            // The column named is_physical_act here is the table's is_spell_act: set on the spells, clear on the blows.
            skill.IsPhysicalAct, skill.IsCorpse, skill.CostHp, skill.CostHpPerSkl, skill.CostHpPer, skill.CostHpPerSklPer,
            skill.CostMpPer, skill.CostMpPerSklPer, skill.RequiredHp, skill.RequiredMp, skill.CoolTimeGroupId, new SkillNeeds(
            (skill.UseWithOneHandSword ? SkillWeaponFlag.OneHandSword : SkillWeaponFlag.None)
            | (skill.UseWithTwoHandSword ? SkillWeaponFlag.TwoHandSword : SkillWeaponFlag.None)
            | (skill.UseWithDoubleSword ? SkillWeaponFlag.DoubleSword : SkillWeaponFlag.None)
            | (skill.UseWithDagger ? SkillWeaponFlag.Dagger : SkillWeaponFlag.None)
            | (skill.UseWithDoubleDagger ? SkillWeaponFlag.DoubleDagger : SkillWeaponFlag.None)
            | (skill.UseWithSpear ? SkillWeaponFlag.Spear : SkillWeaponFlag.None)
            | (skill.UseWithAxe ? SkillWeaponFlag.Axe : SkillWeaponFlag.None)
            | (skill.UseWithOneHandAxe ? SkillWeaponFlag.OneHandAxe : SkillWeaponFlag.None)
            | (skill.UseWithDoubleAxe ? SkillWeaponFlag.DoubleAxe : SkillWeaponFlag.None)
            | (skill.UseWithOneHandMace ? SkillWeaponFlag.OneHandMace : SkillWeaponFlag.None)
            | (skill.UseWithTwoHandMace ? SkillWeaponFlag.TwoHandMace : SkillWeaponFlag.None)
            | (skill.UseWithLightbow ? SkillWeaponFlag.Lightbow : SkillWeaponFlag.None)
            | (skill.UseWithHeavybow ? SkillWeaponFlag.Heavybow : SkillWeaponFlag.None)
            | (skill.UseWithCrossbow ? SkillWeaponFlag.Crossbow : SkillWeaponFlag.None)
            | (skill.UseWithOneHandStaff ? SkillWeaponFlag.OneHandStaff : SkillWeaponFlag.None)
            | (skill.UseWithTwoHandStaff ? SkillWeaponFlag.TwoHandStaff : SkillWeaponFlag.None)
            | (skill.UseWithShieldOnly ? SkillWeaponFlag.Shield : SkillWeaponFlag.None),
            skill.UseWithWeaponNotRequired, skill.CostItem, skill.CostItemCount, skill.CostItemCountPerSkl,
            (int)(skill.RequiredStateId ?? 0)),
            new SkillEnhanceSteps(skill.CostMpPerEnhance, skill.DelayCastModePerEnhance, skill.DelayCooltimeModePerEnhance,
                skill.StateLevelPerEnhance, skill.StateSecondPerEnhance, skill.HitBonusPerEnhance, skill.HatePerEnhance));

    private static SkillWeaponFlag WeaponFlagsOf(PassiveRow row)
    {
        var flags = SkillWeaponFlag.None;
        if (row.OneHandSword) { flags |= SkillWeaponFlag.OneHandSword; }
        if (row.TwoHandSword) { flags |= SkillWeaponFlag.TwoHandSword; }
        if (row.DoubleSword) { flags |= SkillWeaponFlag.DoubleSword; }
        if (row.Dagger) { flags |= SkillWeaponFlag.Dagger; }
        if (row.DoubleDagger) { flags |= SkillWeaponFlag.DoubleDagger; }
        if (row.Spear) { flags |= SkillWeaponFlag.Spear; }
        if (row.Axe) { flags |= SkillWeaponFlag.Axe; }
        if (row.OneHandAxe) { flags |= SkillWeaponFlag.OneHandAxe; }
        if (row.DoubleAxe) { flags |= SkillWeaponFlag.DoubleAxe; }
        if (row.OneHandMace) { flags |= SkillWeaponFlag.OneHandMace; }
        if (row.TwoHandMace) { flags |= SkillWeaponFlag.TwoHandMace; }
        if (row.Lightbow) { flags |= SkillWeaponFlag.Lightbow; }
        if (row.Heavybow) { flags |= SkillWeaponFlag.Heavybow; }
        if (row.Crossbow) { flags |= SkillWeaponFlag.Crossbow; }
        if (row.OneHandStaff) { flags |= SkillWeaponFlag.OneHandStaff; }
        if (row.TwoHandStaff) { flags |= SkillWeaponFlag.TwoHandStaff; }
        if (row.Shield) { flags |= SkillWeaponFlag.Shield; }

        return flags;
    }

    private sealed class PassiveRow
    {
        public int Id { get; init; }
        public int EffectType { get; init; }
        public decimal[] Vars { get; init; }
        public bool OneHandSword { get; init; }
        public bool TwoHandSword { get; init; }
        public bool DoubleSword { get; init; }
        public bool Dagger { get; init; }
        public bool DoubleDagger { get; init; }
        public bool Spear { get; init; }
        public bool Axe { get; init; }
        public bool OneHandAxe { get; init; }
        public bool DoubleAxe { get; init; }
        public bool OneHandMace { get; init; }
        public bool TwoHandMace { get; init; }
        public bool Lightbow { get; init; }
        public bool Heavybow { get; init; }
        public bool Crossbow { get; init; }
        public bool OneHandStaff { get; init; }
        public bool TwoHandStaff { get; init; }
        public bool Shield { get; init; }
        public bool WeaponNotRequired { get; init; }
    }
}
