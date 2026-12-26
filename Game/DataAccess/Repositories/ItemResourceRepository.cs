using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Repositories.Interfaces;

namespace Navislamia.Game.DataAccess.Repositories;

public class ItemResourceRepository(DbContextOptions<ArcadiaContext> options) : ArcadiaReader(options), IItemResourceRepository
{
    public IReadOnlyList<ItemSortFields> GetSortFields()
    {
        using var context = Open();
        return context.ItemResources
            .AsNoTracking()
            .Select(item => new ItemSortFields((int)item.Id, (int)item.ItemBaseType))
            .ToList();
    }

    public IReadOnlyList<ItemEffectFields> GetEffectFields()
    {
        using var context = Open();
        return context.ItemResources
            .AsNoTracking()
            .Select(item => new ItemEffectFields((int)item.Id, item.ItemType, item.BaseTypes, item.BaseVar1,
                item.BaseVar2, item.OptTypes, item.OptVar1, item.OptVar2, item.Rank, item.UseMinLevel, item.UseMaxLevel))
            .ToList();
    }

    public IReadOnlyDictionary<int, decimal> GetWeaponRanges()
    {
        using var context = Open();
        return context.ItemResources
            .AsNoTracking()
            .Where(item => item.Range > 0)
            .Select(item => new { Id = (int)item.Id, item.Range })
            .ToDictionary(item => item.Id, item => item.Range);
    }

    public IReadOnlyList<ItemEffectFields> GetInstantSkillItems()
    {
        const short skill = (short)ItemEffectInstant.Skill;

        using var context = Open();
        return context.ItemResources
            .AsNoTracking()
            .Where(item => item.BaseTypes.Contains(skill) || item.OptTypes.Contains(skill))
            .Select(item => new ItemEffectFields((int)item.Id, item.ItemType, item.BaseTypes, item.BaseVar1,
                item.BaseVar2, item.OptTypes, item.OptVar1, item.OptVar2))
            .ToList();
    }

    public IReadOnlyList<ItemEffectFields> GetItemsWithInstantEffect(short effect)
    {
        using var context = Open();
        return context.ItemResources
            .AsNoTracking()
            .Where(item => item.BaseTypes.Contains(effect) || item.OptTypes.Contains(effect))
            .Select(item => new ItemEffectFields((int)item.Id, item.ItemType, item.BaseTypes, item.BaseVar1,
                item.BaseVar2, item.OptTypes, item.OptVar1, item.OptVar2))
            .ToList();
    }

    public IReadOnlyList<ItemGroupFields> GetGroupFields()
    {
        using var context = Open();
        return context.ItemResources
            .AsNoTracking()
            .Select(item => new ItemGroupFields((int)item.Id, item.Group))
            .ToList();
    }

    public IReadOnlyList<ItemWeightFields> GetWeightFields()
    {
        using var context = Open();
        return context.ItemResources
            .AsNoTracking()
            .Select(item => new ItemWeightFields((int)item.Id, item.Weight))
            .ToList();
    }

    public IReadOnlyList<ItemMatchFields> GetMatchFields()
    {
        using var context = Open();
        return context.ItemResources
            .AsNoTracking()
            .Select(item => new
            {
                item.Id, item.Group, item.ItemType, item.Rank, item.WearType, item.SkillId, item.ItemBaseType,
                item.Grade, item.Price, item.Endurance, item.EtherealDurability, item.RaceRestriction, item.SummonId,
                item.OptVar1, item.OptVar2, item.Level, item.Enhance, item.Status, item.ItemUseFlag,
                item.DecreaseType, item.AvailablePeriod
            })
            .AsEnumerable()
            .Select(item => new ItemMatchFields((int)item.Id, item.Group, item.ItemType, item.Rank,
                item.WearType, item.SkillId ?? 0)
            {
                Birth = new Services.ItemBirthFields(item.Level, item.Enhance, (int)item.Status,
                    !Services.ItemUseRules.HasFlag((int)item.ItemUseFlag, ItemUseFlag.Join),
                    item.DecreaseType == ItemDecreaseTimeType.Permanent ? 0 : item.AvailablePeriod, item.DecreaseType),
                Mix = new ItemMixFields((int)item.ItemBaseType, item.Grade, item.Price, item.Endurance,
                    item.EtherealDurability, (int)item.RaceRestriction, (int)(item.SummonId ?? 0),
                    At(item.OptVar1, 0), At(item.OptVar2, 0), At(item.OptVar1, 1), At(item.OptVar2, 1))
            })
            .ToList();
    }

    private static decimal At(decimal[] values, int index) =>
        values is not null && index < values.Length ? values[index] : 0m;

    public IReadOnlyList<ItemUseFields> GetUseFields()
    {
        using var context = Open();
        return context.ItemResources
            .AsNoTracking()
            .Select(item => new { item.Id, item.UseMinLevel, item.UseMaxLevel, item.ItemBaseType,
                item.CoolTime, item.CoolTimeGroup, item.BaseTypes, item.BaseVar1, item.BaseVar2,
                item.OptTypes, item.OptVar1, item.OptVar2, item.StateId, item.StateLevel, item.StateTime })
            .AsEnumerable()
            .Select(item => new ItemUseFields((int)item.Id, item.UseMinLevel, item.UseMaxLevel, item.ItemBaseType,
                item.OptTypes != null && Array.IndexOf(item.OptTypes, (short)ItemEffectInstant.RenamePet) >= 0,
                item.CoolTime, item.CoolTimeGroup, item.BaseTypes, item.BaseVar1, item.OptTypes,
                item.OptVar1, item.StateId, item.StateLevel, item.StateTime, item.BaseVar2,
                item.OptVar2))
            .ToList();
    }

    public IReadOnlyList<(int Id, int Flags)> GetUseFlags()
    {
        using var context = Open();
        return context.ItemResources
            .AsNoTracking()
            .Where(item => item.ItemUseFlag != 0)
            .Select(item => new { item.Id, item.ItemUseFlag })
            .AsEnumerable()
            .Select(item => ((int)item.Id, (int)item.ItemUseFlag))
            .ToList();
    }

    public IReadOnlyList<ItemSellFields> GetSellPriceFields()
    {
        using var context = Open();
        return context.ItemResources
            .AsNoTracking()
            .Select(item => new ItemSellFields((int)item.Id, item.Rank, item.Price, item.ItemBaseType))
            .ToList();
    }

    public IReadOnlyList<ItemSoulstoneCraftFields> GetSoulstoneCraftFields()
    {
        using var context = Open();
        return context.ItemResources
            .AsNoTracking()
            .Select(item => new ItemSoulstoneCraftFields((int)item.Id, item.ItemBaseType, item.Group,
                item.ItemType, item.SocketCount, item.Price, item.BaseTypes, item.BaseVar1, item.OptTypes,
                item.OptVar1))
            .ToList();
    }

    public IReadOnlyList<ItemFarmFields> GetFarmFields()
    {
        using var context = Open();
        return context.ItemResources
            .AsNoTracking()
            .Select(item => new ItemFarmFields((int)item.Id, item.ItemType, item.OptVar1, item.OptVar2, item.DecreaseType))
            .ToList();
    }

    public IReadOnlyList<ItemWearFields> GetWearFields()
    {
        using var context = Open();
        return context.ItemResources
            .AsNoTracking()
            .Select(item => new ItemWearFields((int)item.Id, item.WearType, item.Rank, item.UseMinLevel,
                item.UseMaxLevel, item.RaceRestriction, item.JobRestriction, item.JobDepth, item.ItemType))
            .ToList();
    }
}
