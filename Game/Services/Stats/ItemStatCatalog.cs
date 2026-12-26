using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Serilog;

namespace Navislamia.Game.Services.Stats;

public class ItemStatCatalog : IItemStatCatalog
{
    private const int SlotCount = 4;
    private const short IncParameterA = (short)ItemEffectPassive.IncParameterA;
    private const short IncParameterB = (short)ItemEffectPassive.IncParameterB;
    private const short AmpParameterA = (short)ItemEffectPassive.AmpParameterA;
    private const short AmpParameterB = (short)ItemEffectPassive.AmpParameterB;

    private readonly ILogger _logger = Log.ForContext<ItemStatCatalog>();
    private readonly FrozenDictionary<int, IReadOnlyList<StatEffect>> _effects;
    private readonly FrozenDictionary<int, ItemType> _weaponTypes;
    private readonly FrozenSet<int> _shields;
    private readonly FrozenDictionary<int, (int Flat, int PerLevel)> _chaos;
    private readonly FrozenDictionary<int, int> _beltSlots;
    private readonly FrozenDictionary<int, float> _attackRanges = FrozenDictionary<int, float>.Empty;
    private readonly FrozenDictionary<int, float> _bowIntervals;

    public ItemStatCatalog(IItemResourceRepository repository)
    {
        var resources = repository.GetEffectFields();
        var effects = new Dictionary<int, IReadOnlyList<StatEffect>>(resources.Count);
        var weaponTypes = new Dictionary<int, ItemType>();
        var shields = new HashSet<int>();
        var chaos = new Dictionary<int, (int, int)>();
        var beltSlots = new Dictionary<int, int>();
        var bowIntervals = new Dictionary<int, float>();
        foreach (var resource in resources)
        {
            var resolved = BuildEffects(resource);
            if (resolved.Count > 0)
            {
                effects[resource.Id] = resolved;
            }

            for (var slot = 0; slot < Math.Min(resource.OptTypes?.Length ?? 0, resource.OptVar1?.Length ?? 0); slot++)
            {
                if (resource.OptTypes[slot] == (short)ItemEffectPassive.BeltSlot)
                {
                    beltSlots[resource.Id] = beltSlots.GetValueOrDefault(resource.Id) + (int)resource.OptVar1[slot];
                }
            }

            var rest = BowIntervalOf(resource);
            if (rest > 0f)
            {
                bowIntervals[resource.Id] = rest;
            }

            var (flat, perLevel) = ChaosOf(resource);
            if (flat != 0 || perLevel != 0)
            {
                chaos[resource.Id] = (flat, perLevel);
            }

            if (SkillWeaponGate.IsWeapon(resource.ItemType))
            {
                weaponTypes[resource.Id] = resource.ItemType;
            }

            if (resource.ItemType == ItemType.Shield)
            {
                shields.Add(resource.Id);
            }
        }

        _effects = effects.ToFrozenDictionary();
        _weaponTypes = weaponTypes.ToFrozenDictionary();
        _shields = shields.ToFrozenSet();
        _chaos = chaos.ToFrozenDictionary();
        _beltSlots = beltSlots.ToFrozenDictionary();
        _bowIntervals = bowIntervals.ToFrozenDictionary();
        var ranges = new Dictionary<int, float>();
        foreach (var (id, range) in repository.GetWeaponRanges() ?? new Dictionary<int, decimal>())
        {
            if (_weaponTypes.ContainsKey(id))
            {
                ranges[id] = (float)(range * 100m);
            }
        }

        _attackRanges = ranges.ToFrozenDictionary();
        _logger.Debug("Loaded stat effects for {count} item resources and {weapons} weapons", _effects.Count,
            _weaponTypes.Count);
    }

    public IReadOnlyList<StatEffect> GetEffects(int itemResourceId)
    {
        return _effects.TryGetValue(itemResourceId, out var effects) ? effects : Array.Empty<StatEffect>();
    }

    public float GetAttackRange(int itemResourceId) =>
        _attackRanges.TryGetValue(itemResourceId, out var range) ? range : 0f;

    public float GetBowInterval(int itemResourceId) =>
        _bowIntervals.TryGetValue(itemResourceId, out var rest) ? rest : 0f;

    public bool IsShield(int itemResourceId) => _shields.Contains(itemResourceId);

    /// <summary>
    /// <c>StructPlayer::onItemWearEffect</c> (<c>CalculateStat.cpp:5338</c>): <c>var1 + var2 × (level + 10 × enhance)</c>,
    /// unless the item has <c>ITEM_FLAG_NON_CHAOS_STONE</c>. The 7.3 client says the same: 5,000 more per enhance, up to
    /// 50,000 on a level 10 chaos stone (<c>db_string.rdb</c> 23620137).
    /// </summary>
    public int GetChaosCapacity(ItemEntity item)
    {
        // ItemFlag.None is -1: every bit would read as set.
        var withoutStone = item.Flag != ItemFlag.None && ((uint)item.Flag & (1u << (int)ItemFlag.NonChaosStone)) != 0;
        if (withoutStone || !_chaos.TryGetValue((int)item.ItemResourceId, out var chaos))
        {
            return 0;
        }

        // An item is never below level 1; rows older than item levels hold 0.
        var steps = Math.Max(1L, item.Level) + 10L * item.Enhance;
        return (int)Math.Clamp(chaos.Flat + chaos.PerLevel * steps, 0L, int.MaxValue);
    }

    public int GetBeltSlots(ItemEntity belt)
    {
        // CalculateStat.cpp: the BELT_SLOT options plus GetSocketCode(0), six at most.
        if (!_beltSlots.TryGetValue((int)belt.ItemResourceId, out var slots))
        {
            return 0;
        }

        var socket = belt.SocketItemIds is { Length: > 0 } sockets ? sockets[0] : 0L;
        return (int)Math.Clamp(slots + socket, 0L, Belt.BeltRules.Slots);
    }

    /// <summary><c>CalculateStat.cpp:5323</c>: <c>m_fBowInterval = var1</c>, the last slot that names it wins.</summary>
    private static float BowIntervalOf(ItemEffectFields resource)
    {
        var rest = 0f;
        Read(resource.BaseTypes, resource.BaseVar1);
        Read(resource.OptTypes, resource.OptVar1);
        return Math.Clamp(rest, 0f, 1f);

        void Read(short[] types, decimal[] var1)
        {
            for (var slot = 0; slot < Math.Min(types?.Length ?? 0, var1?.Length ?? 0); slot++)
            {
                if (types[slot] == (short)ItemEffectPassive.BowInterval) rest = (float)var1[slot];
            }
        }
    }

    private static (int Flat, int PerLevel) ChaosOf(ItemEffectFields resource)
    {
        var flat = 0;
        var perLevel = 0;
        Add(resource.BaseTypes, resource.BaseVar1, resource.BaseVar2);
        Add(resource.OptTypes, resource.OptVar1, resource.OptVar2);
        return (flat, perLevel);

        void Add(short[] types, decimal[] var1, decimal[] var2)
        {
            for (var slot = 0; slot < Math.Min(types?.Length ?? 0, Math.Min(var1?.Length ?? 0, var2?.Length ?? 0)); slot++)
            {
                if (types[slot] != (short)ItemEffectPassive.MaxChaos) continue;
                flat += (int)var1[slot];
                perLevel += (int)var2[slot];
            }
        }
    }

    public ItemType? GetWeaponType(int itemResourceId)
    {
        return _weaponTypes.TryGetValue(itemResourceId, out var itemType) ? itemType : null;
    }

    public static IReadOnlyList<StatEffect> BuildEffects(ItemEffectFields resource, int slotCount = SlotCount)
    {
        List<StatEffect> effects = null;
        AppendSlots(resource.BaseTypes, resource.BaseVar1, resource.BaseVar2, ref effects, slotCount);
        AppendSlots(resource.OptTypes, resource.OptVar1, resource.OptVar2, ref effects, slotCount);
        return (IReadOnlyList<StatEffect>)effects ?? Array.Empty<StatEffect>();
    }

    public static IReadOnlyList<StatEffect> RandomEffects(Navislamia.Game.DataAccess.Entities.Telecaster.ItemEntity item) =>
        BuildEffects(new ItemEffectFields((int)item.ItemResourceId, default,
            item.RandomOptionTypes?.Select(t => checked((short)t)).ToArray(),
            item.RandomOptionVars?.Select(v => (decimal)v).ToArray(), item.RandomOptionValues,
            null, null, null), 2);

    private static void AppendSlots(short[] types, decimal[] var1, decimal[] var2,
        ref List<StatEffect> effects, int slotCount)
    {
        if (types is null || var1 is null || var2 is null)
        {
            return;
        }

        for (var slot = 0; slot < slotCount && slot < types.Length && slot < var1.Length && slot < var2.Length; slot++)
        {
            var type = types[slot];
            if (type == 0 || slot >= var1.Length || slot >= var2.Length)
            {
                continue;
            }

            if (type is IncParameterA or AmpParameterA)
            {
                AppendParameter(false, type == AmpParameterA, var1[slot], var2[slot], ref effects);
                continue;
            }

            if (type is IncParameterB or AmpParameterB)
            {
                AppendParameter(true, type == AmpParameterB, var1[slot], var2[slot], ref effects);
                continue;
            }

            var target = ResolvePassive(type);
            var value = (float)var1[slot];
            if (target != StatTarget.None && value != 0f)
            {
                effects ??= new List<StatEffect>();
                effects.Add(new StatEffect(target, value, false));
            }
        }
    }

    private static void AppendParameter(bool second, bool isPercent, decimal mask, decimal amount,
        ref List<StatEffect> effects)
    {
        foreach (var template in ParameterBitset.Templates(mask, second, amount, 0m, isPercent))
        {
            effects ??= new List<StatEffect>();
            effects.Add(template.Resolve(0));
        }
    }

    private static StatTarget ResolvePassive(short type) => (ItemEffectPassive)type switch
    {
        ItemEffectPassive.AttackPoint => StatTarget.AttackPointRight,
        ItemEffectPassive.MagicPoint => StatTarget.MagicPoint,
        ItemEffectPassive.Accuracy => StatTarget.AccuracyRight,
        ItemEffectPassive.AttackSpeed => StatTarget.AttackSpeed,
        ItemEffectPassive.Defence => StatTarget.Defence,
        ItemEffectPassive.MagicDefence => StatTarget.MagicDefence,
        ItemEffectPassive.Avoid => StatTarget.Avoid,
        ItemEffectPassive.MoveSpeed => StatTarget.MoveSpeed,
        ItemEffectPassive.BlockChange => StatTarget.BlockChance,
        ItemEffectPassive.CarryWeight => StatTarget.MaxWeight,
        ItemEffectPassive.BlockDefence => StatTarget.BlockDefence,
        ItemEffectPassive.CastingSpeed => StatTarget.CastingSpeed,
        ItemEffectPassive.MagicAccuracy => StatTarget.MagicAccuracy,
        ItemEffectPassive.MagicAvoid => StatTarget.MagicAvoid,
        ItemEffectPassive.CooltimeSpeed => StatTarget.CoolTimeSpeed,
        ItemEffectPassive.MaxHp => StatTarget.MaxHp,
        ItemEffectPassive.MaxMp => StatTarget.MaxMp,
        ItemEffectPassive.MpRegenPoint => StatTarget.MpRegenPoint,
        _ => StatTarget.None
    };
}
