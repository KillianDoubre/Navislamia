using System;
using System.Collections.Generic;
using System.Linq;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Combat;
using Navislamia.Game.Services.Stats;

namespace Navislamia.Game.Services.Belt;

/// <summary>
/// A card of the belt as the session keeps it: a creature card with its creature's skills, or a boss card
/// (<c>GROUP_EQUIPMENT_ON_BELT</c>) with what it gives. The level limits are judged again at every stat computation, so
/// they stay with the card.
/// </summary>
public sealed record BeltCard(long ItemId, bool IsBoss)
{
    public bool Exhausted { get; init; }
    public int MinLevel { get; init; }

    /// <summary>0 for none.</summary>
    public int MaxLevel { get; init; }

    /// <summary>What a boss card gives like a worn item.</summary>
    public IReadOnlyList<StatEffect> Effects { get; init; } = Array.Empty<StatEffect>();

    /// <summary>The states a boss card puts on at a hit.</summary>
    public IReadOnlyList<StateProcTag> Procs { get; init; } = Array.Empty<StateProcTag>();

    /// <summary>The skills a boss card grants while active (<c>effect_type = 3, effect_id = 203</c>).</summary>
    public IReadOnlyList<AddedSkillEntry> AddedSkills { get; init; } = Array.Empty<AddedSkillEntry>();

    /// <summary>The belt effects of a creature's passives (<see cref="ISkillPassiveCatalog.ResolveBelt"/>).</summary>
    public IReadOnlyList<StatEffect> CreatureEffects { get; init; } = Array.Empty<StatEffect>();
}

/// <summary>What <see cref="BeltRules.MayPutOn"/> reads of an item.</summary>
public readonly record struct BeltItem(long ItemId, ItemGroup Group, bool Bound, int Enhance, bool Exhausted, int Rank,
    int UseMinLevel, int UseMaxLevel);

/// <summary>The official belt rules: <c>StructPlayer::PutOnBelt</c> and <c>onApplyStat</c>.</summary>
public static class BeltRules
{
    public const int Slots = 6;

    /// <summary>The most one stat is amplified by the creatures' passives, before the bonus of the cards.</summary>
    public const float AmplifierCap = 0.3f;

    /// <summary>Added on top of the cap for every passive that amplifies the stat, from two of them on.</summary>
    public const float AmplifierPerCard = 0.01f;

    /// <summary>
    /// Whether the item may go on slot <paramref name="position"/>: the slot exists and is empty; a creature card is
    /// bound, not worn out and, on the third and fourth slots, of enhance 1 and 2; a boss card is usable at
    /// <paramref name="level"/> and the only one; no card is formed or on the belt already.
    /// </summary>
    public static bool MayPutOn(int position, int slotCount, IReadOnlyList<long> belt, IReadOnlyCollection<long> formation,
        BeltItem item, int level, Func<long, bool> isBoss)
    {
        if (position < 0 || position >= Math.Min(slotCount, belt.Count) || belt[position] != 0
            || belt.Contains(item.ItemId) || formation.Contains(item.ItemId) || item.Exhausted)
        {
            return false;
        }

        return item.Group switch
        {
            ItemGroup.Summoncard => item.Bound && item.Enhance >= (position switch { 2 => 1, 3 => 2, _ => 0 }),
            // A boss card declares wear type -1 or 198, which no slot takes: only its level is judged.
            ItemGroup.EquipmentOnBelt => ItemWearRules.IsWearAllowed(ItemWearType.Belt, item.Rank, item.UseMinLevel,
                item.UseMaxLevel, level) && !belt.Any(id => id != 0 && isBoss(id)),
            _ => false
        };
    }

    /// <summary>The slots opened by the belt worn among <paramref name="items"/>; none for a worn out one.</summary>
    public static int SlotCount(IEnumerable<ItemEntity> items, IItemStatCatalog itemStats, IItemMatchCatalog templates)
    {
        var belt = items?.FirstOrDefault(item => ItemWearRules.IsWornByPlayerAt(item, ItemWearType.Belt));
        return belt is null || EtherealWearRules.Exhausted(belt, templates) ? 0 : itemStats.GetBeltSlots(belt);
    }

    /// <summary>The creatures' amplifiers of one stat summed, capped, then raised by the number of them.</summary>
    public static IReadOnlyList<StatEffect> Combine(IEnumerable<StatEffect> creatureEffects)
    {
        var result = new List<StatEffect>();
        var amplifiers = new Dictionary<StatTarget, (float Sum, int Count)>();
        foreach (var effect in creatureEffects)
        {
            if (!effect.IsPercent)
            {
                result.Add(effect);
                continue;
            }

            var (sum, count) = amplifiers.GetValueOrDefault(effect.Target);
            amplifiers[effect.Target] = (sum + effect.Value, count + 1);
        }

        foreach (var (target, (sum, count)) in amplifiers)
        {
            var bonus = count >= 2 ? count * AmplifierPerCard : 0f;
            result.Add(new StatEffect(target, Math.Min(sum, AmplifierCap) + bonus, true));
        }

        return result;
    }

    /// <summary>The cards that count now: on a slot the worn belt opens, a boss card usable at the character's level.</summary>
    public static IEnumerable<BeltCard> Active(ConnectionInfo info)
    {
        var level = info.CharacterLevel;
        return info.BeltCards.Take(info.BeltSlotCount).Where(card => card is not null && (!card.IsBoss
            || !card.Exhausted && level >= card.MinLevel && (card.MaxLevel == 0 || level <= card.MaxLevel)));
    }

    /// <summary>Skills currently granted by the active boss cards of the belt and by the worn items.</summary>
    public static IReadOnlyList<AddedSkillEntry> ActiveAddedSkills(ConnectionInfo info)
    {
        List<AddedSkillEntry> result = null;
        foreach (var added in Active(info).Select(card => card.AddedSkills).Append(info.GearSkills))
        {
            if (added.Count == 0) continue;
            result ??= new List<AddedSkillEntry>(added.Count);
            foreach (var entry in added)
            {
                if (entry.SkillId <= 0 || entry.Level <= 0) continue;
                var idx = result.FindIndex(existing => existing.SkillId == entry.SkillId);
                if (idx >= 0)
                {
                    var prev = result[idx];
                    result[idx] = prev with
                    {
                        Level = (sbyte)Math.Min(sbyte.MaxValue, prev.Level + entry.Level),
                        RestrictedToType = prev.RestrictedToType && entry.RestrictedToType
                    };
                }
                else
                {
                    result.Add(entry);
                }
            }
        }

        return (IReadOnlyList<AddedSkillEntry>)result ?? Array.Empty<AddedSkillEntry>();
    }

    /// <summary>
    /// Computes the signed <c>TS_SC_ADDED_SKILL_LIST</c> (404) delta between <paramref name="before"/> and
    /// <paramref name="after"/>: the client accumulates <c>added_skill_level</c> (<c>int8</c>) additively, so
    /// removed skills must be sent with a negative delta (e.g. <c>-2</c>) rather than an empty list.
    /// </summary>
    public static IReadOnlyList<AddedSkillEntry> DiffAddedSkills(
        IReadOnlyList<AddedSkillEntry> before, IReadOnlyList<AddedSkillEntry> after)
    {
        if (before.Count == 0)
        {
            return after;
        }

        var delta = new List<AddedSkillEntry>(before.Count + after.Count);
        var seen = new HashSet<int>(before.Count + after.Count);

        foreach (var prev in before)
        {
            if (!seen.Add(prev.SkillId)) continue;
            var next = after.FirstOrDefault(entry => entry.SkillId == prev.SkillId);
            var diff = (next.SkillId == prev.SkillId ? next.Level : 0) - prev.Level;
            if (diff != 0)
            {
                var restricted = next.SkillId == prev.SkillId ? next.RestrictedToType : prev.RestrictedToType;
                delta.Add(new AddedSkillEntry(prev.SkillId, (sbyte)Math.Clamp(diff, sbyte.MinValue, sbyte.MaxValue),
                    restricted));
            }
        }

        foreach (var next in after)
        {
            if (!seen.Add(next.SkillId) || next.Level == 0) continue;
            delta.Add(next);
        }

        return delta;
    }

    /// <summary>Effective skill level of a player: learned level plus any active boss-card bonus.</summary>
    public static byte EffectiveSkillLevel(ConnectionInfo info, int skillId)
    {
        var learned = info.LearnedSkills.GetValueOrDefault(skillId);
        var bonus = 0;
        foreach (var added in Active(info).Select(card => card.AddedSkills).Append(info.GearSkills))
        {
            foreach (var entry in added)
            {
                if (entry.SkillId == skillId && (!entry.RestrictedToType || learned > 0))
                {
                    bonus += entry.Level;
                }
            }
        }

        return (byte)Math.Min(byte.MaxValue, learned + bonus);
    }

    /// <summary>Learned skills combined with active boss-card granted skills (zero-allocation fast path when none).</summary>
    public static IReadOnlyDictionary<int, byte> EffectiveSkills(ConnectionInfo info)
    {
        var added = ActiveAddedSkills(info);
        if (added.Count == 0)
        {
            return info.LearnedSkills;
        }

        var combined = new Dictionary<int, byte>(info.LearnedSkills.Count + added.Count);
        foreach (var (id, level) in info.LearnedSkills)
        {
            combined[id] = level;
        }

        foreach (var entry in added)
        {
            var learned = combined.GetValueOrDefault(entry.SkillId);
            if (entry.RestrictedToType && learned == 0) continue;
            combined[entry.SkillId] = (byte)Math.Min(byte.MaxValue, learned + entry.Level);
        }

        return combined;
    }
}
