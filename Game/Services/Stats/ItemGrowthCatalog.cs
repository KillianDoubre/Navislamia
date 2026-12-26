using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Casting;
using Navislamia.Game.Services.Combat;

namespace Navislamia.Game.Services.Stats;

/// <summary>One worn item as its statistics read it: the instance, not only the resource.</summary>
public readonly record struct WornItem(int ResourceId, int Level, int Enhance, long[] Sockets = null, int Endurance = 0)
{
    public static WornItem From(ItemEntity item) => new((int)item.ItemResourceId, (int)Math.Min(item.Level, int.MaxValue),
        (int)Math.Min(item.Enhance, int.MaxValue), item.SocketItemIds, item.Endurance);
}

/// <summary>What the worn items give together beyond the options of their resources.</summary>
public sealed record WornGrowth(IReadOnlyList<StatEffect> Effects, IReadOnlyList<ActiveStateRule> States,
    IReadOnlyList<AddedSkillEntry> Skills)
{
    public static readonly WornGrowth None = new(Array.Empty<StatEffect>(), Array.Empty<ActiveStateRule>(),
        Array.Empty<AddedSkillEntry>());
}

/// <summary>
/// The part of <c>StructCreature::applyItemEffect</c> that depends on the item worn and not only on its resource: its level,
/// its enhancement, the effect it names, the soulstones in its chassis and the set it completes. The options of the resource
/// themselves stay <see cref="IItemStatCatalog"/>'s; everything here adds to them.
/// </summary>
public class ItemGrowthCatalog
{
    private const int OptionSlots = 4;

    /// <summary>The state effect that grants skills: triplets of skill, levels and "only if learned".</summary>
    private const int GrantedSkills = 203;

    private static readonly Lazy<Tables> Embedded = new(Load);

    private readonly FrozenDictionary<int, ItemEffectFields> _resources;
    private readonly Tables _tables;

    public ItemGrowthCatalog(IItemResourceRepository repository) : this(repository.GetEffectFields(), Embedded.Value)
    {
    }

    /// <summary>Over given resources, with the embedded tables: the tests.</summary>
    public ItemGrowthCatalog(IEnumerable<ItemEffectFields> resources) : this(resources, Embedded.Value)
    {
    }

    private ItemGrowthCatalog(IEnumerable<ItemEffectFields> resources, Tables tables)
    {
        _resources = resources.ToFrozenDictionary(resource => resource.Id);
        _tables = tables;
    }

    /// <summary>
    /// <c>IsWearable</c> at the statistics: a character who lost a level keeps the piece on, and it gives nothing until the
    /// level is back.
    /// </summary>
    public bool Counts(int resourceId, int wearerLevel) => !_resources.TryGetValue(resourceId, out var resource)
        || wearerLevel >= ItemLevelRules.LimitLevel(resource.Rank, resource.MinLevel);

    /// <summary>What one item gives beyond the options of its resource, its soulstones included.</summary>
    public WornGrowth Of(in WornItem item, int wearerLevel)
    {
        var effects = new List<StatEffect>();
        var states = new List<ActiveStateRule>();
        var skills = new List<AddedSkillEntry>();
        if (_resources.TryGetValue(item.ResourceId, out var resource))
        {
            AddLevel(resource, item.Level, resource, wearerLevel, effects);
        }

        if (item.Enhance > 0 && _tables.Enhance.TryGetValue(item.ResourceId, out var slots))
        {
            foreach (var slot in slots)
            {
                AddOption((short)slot[0], EnhanceBonus(slot, item.Enhance), 0m, effects);
            }
        }

        AddEffect(_tables.EffectOf.GetValueOrDefault(item.ResourceId), wearerLevel, effects, states, skills);

        // A stone gives its options while the wearer's level is within its own bounds, until the item's endurance is spent.
        if (item.Endurance > 0 && item.Sockets is { } sockets)
        {
            foreach (var code in sockets)
            {
                if (code == 0 || !_resources.TryGetValue((int)code, out var stone) || !stone.IsSoulstone
                    || wearerLevel < stone.MinLevel || wearerLevel > stone.MaxLevel)
                {
                    continue;
                }

                effects.AddRange(ItemStatCatalog.BuildEffects(stone));
                AddLevel(stone, item.Level, resource, wearerLevel, effects);
                AddEffect(_tables.EffectOf.GetValueOrDefault((int)code), wearerLevel, effects, states, skills);
            }
        }

        return effects.Count == 0 && states.Count == 0 && skills.Count == 0 ? WornGrowth.None
            : new WornGrowth(effects, states, skills);
    }

    /// <summary>The bonuses of the sets these items complete: every part of a row's mask must be worn, stones counting.</summary>
    public WornGrowth OfSets(IEnumerable<WornItem> worn, int wearerLevel)
    {
        Dictionary<int, int> parts = null;
        foreach (var item in worn)
        {
            AddPart(item.ResourceId, ref parts);
            foreach (var code in item.Sockets ?? Array.Empty<long>())
            {
                AddPart((int)code, ref parts);
            }
        }

        if (parts is null)
        {
            return WornGrowth.None;
        }

        var effects = new List<StatEffect>();
        var states = new List<ActiveStateRule>();
        var skills = new List<AddedSkillEntry>();
        foreach (var set in _tables.Sets)
        {
            if ((parts.GetValueOrDefault(set.Set) & set.Parts) != set.Parts)
            {
                continue;
            }

            foreach (var option in set.Options)
            {
                AddOption((short)option[0], option[1], option[2], effects);
            }

            AddEffect(set.Effect, wearerLevel, effects, states, skills);
        }

        return effects.Count == 0 && states.Count == 0 && skills.Count == 0 ? WornGrowth.None
            : new WornGrowth(effects, states, skills);

        void AddPart(int id, ref Dictionary<int, int> found)
        {
            if (id == 0 || !_tables.SetOf.TryGetValue(id, out var part)) return;
            found ??= new Dictionary<int, int>();
            found[part.Set] = found.GetValueOrDefault(part.Set) | part.Part;
        }
    }

    /// <summary>Enhancements 1-4, 5-8, 9-12 and 13-20 each add their own amount.</summary>
    public static decimal EnhanceBonus(decimal[] slot, int enhance)
    {
        var total = 0m;
        ReadOnlySpan<int> widths = stackalloc[] { 4, 4, 4, 8 };
        var left = enhance;
        for (var band = 0; band < widths.Length && left > 0; band++)
        {
            total += Math.Min(left, widths[band]) * slot[band + 1];
            left -= widths[band];
        }

        return total;
    }

    /// <summary>
    /// What the level of <paramref name="host"/> adds to the base options of <paramref name="source"/>, itself or a stone in
    /// it. The attack speed of a weapon does not grow.
    /// </summary>
    private static void AddLevel(in ItemEffectFields source, int itemLevel, in ItemEffectFields host, int wearerLevel,
        List<StatEffect> effects)
    {
        if (itemLevel <= 1 || source.BaseTypes is null || source.BaseVar2 is null)
        {
            return;
        }

        var share = ItemLevelRules.Share(wearerLevel, host.Rank, itemLevel, host.MinLevel);
        for (var slot = 0; slot < Math.Min(OptionSlots, Math.Min(source.BaseTypes.Length, source.BaseVar2.Length)); slot++)
        {
            var type = (ItemEffectPassive)source.BaseTypes[slot];
            // The parameter masks carry their amount in var2: it is no growth.
            if (source.BaseVar2[slot] == 0m || type is ItemEffectPassive.AttackSpeed or ItemEffectPassive.IncParameterA
                    or ItemEffectPassive.IncParameterB or ItemEffectPassive.AmpParameterA or ItemEffectPassive.AmpParameterB)
            {
                continue;
            }

            AddOption((short)type, source.BaseVar2[slot] * (itemLevel - 1) * share, 0m, effects);
        }
    }

    private void AddEffect(int effectId, int wearerLevel, List<StatEffect> effects, List<ActiveStateRule> states,
        List<AddedSkillEntry> skills)
    {
        if (effectId == 0 || !_tables.Effects.TryGetValue(effectId, out var rows))
        {
            return;
        }

        foreach (var row in rows)
        {
            if ((row.Min != 0 && wearerLevel < row.Min) || (row.Max != 0 && wearerLevel > row.Max))
            {
                continue;
            }

            if (row.State == GrantedSkills)
            {
                for (var i = 0; i + 1 < row.Values.Length; i += 3)
                {
                    if (row.Values[i] > 0 && row.Values[i + 1] > 0)
                    {
                        skills.Add(new AddedSkillEntry((int)row.Values[i], (sbyte)Math.Min(sbyte.MaxValue, row.Values[i + 1]),
                            row.Values.Length > i + 2 && row.Values[i + 2] != 0));
                    }
                }
            }
            else if (row.State != 0)
            {
                states.Add(row.Rule);
            }
            else
            {
                for (var i = 0; i + 1 < row.Values.Length; i += 3)
                {
                    AddOption((short)row.Values[i], row.Values[i + 1], row.Values.Length > i + 2 ? row.Values[i + 2] : 0m, effects);
                }
            }
        }
    }

    private static void AddOption(short type, decimal var1, decimal var2, List<StatEffect> effects)
    {
        if (type != 0)
        {
            effects.AddRange(ItemStatCatalog.BuildEffects(new ItemEffectFields(0, default, null, null, null,
                new[] { type }, new[] { var1 }, new[] { var2 })));
        }
    }

    private static Tables Load()
    {
        using var stream = typeof(ItemGrowthCatalog).Assembly.GetManifestResourceStream("Navislamia.ItemGrowth.json")
            ?? throw new InvalidOperationException("The embedded item growth tables are missing");
        var file = JsonSerializer.Deserialize<GrowthFile>(stream)!;
        return new Tables(
            file.Enhance.SelectMany(group => group.Items.Select(id => (id, group.Slots))).ToFrozenDictionary(e => e.id, e => e.Slots),
            file.Effects.SelectMany(effect => effect.Items.Select(id => (id, effect.Id))).ToFrozenDictionary(e => e.id, e => e.Id),
            file.Effects.ToFrozenDictionary(effect => effect.Id, effect => effect.Rows.Select(row => new EffectRow(row.State,
                row.Min, row.Max, row.Values, new ActiveStateRule(StateRule.None with
                {
                    EffectType = row.State, Values = row.Values
                }, Math.Max(1, row.Level)))).ToArray()),
            file.SetItems.SelectMany(set => set.Items.Select(item => (Id: item[0], set.Set, Part: item[1])))
                .ToFrozenDictionary(e => e.Id, e => (e.Set, e.Part)),
            file.Sets);
    }

    private sealed record Tables(FrozenDictionary<int, decimal[][]> Enhance, FrozenDictionary<int, int> EffectOf,
        FrozenDictionary<int, EffectRow[]> Effects, FrozenDictionary<int, (int Set, int Part)> SetOf, SetRow[] Sets);

    private readonly record struct EffectRow(int State, int Min, int Max, decimal[] Values, ActiveStateRule Rule);

    private sealed record GrowthFile(EnhanceGroup[] Enhance, Effect[] Effects, SetGroup[] SetItems, SetRow[] Sets);

    private sealed record EnhanceGroup(decimal[][] Slots, int[] Items);

    private sealed record Effect(int Id, Row[] Rows, int[] Items);

    private sealed record Row(int State, int Level, int Min, int Max, decimal[] Values);

    private sealed record SetGroup(int Set, int[][] Items);

    private sealed record SetRow(int Set, int Parts, decimal[][] Options, int Effect);
}

/// <summary>The levels an item asks of its wearer (<c>GameRule::GetItemValue</c>, <c>GetItemLevelPenalty</c>).</summary>
public static class ItemLevelRules
{
    /// <summary>How many character levels each level of an item recommends past its limit, by rank from 1 to 8.</summary>
    private static readonly int[] PerItemLevel = { 0, 3, 3, 2, 2, 3, 2, 2 };

    public static int LimitLevel(int rank, int minLevel) => Math.Max(ItemWearRules.RankLevelFloor(rank), minLevel);

    public static int RecommendedLevel(int rank, int itemLevel, int minLevel) => rank <= 1 ? 0
        : Math.Min(LimitLevel(rank, minLevel) + (itemLevel - 1) * PerItemLevel[Math.Clamp(rank, 1, PerItemLevel.Length) - 1],
            LimitLevel(rank + 1, 0));

    /// <summary>
    /// The share of its growth an item gives a wearer below the level recommended for it: none of the growth a level 1 item
    /// has, all of it from the recommended level on, less and less down to the level the item can be worn at.
    /// </summary>
    public static decimal Share(int wearerLevel, int rank, int itemLevel, int minLevel)
    {
        var limit = LimitLevel(rank, minLevel);
        var recommended = RecommendedLevel(rank, itemLevel, minLevel);
        if (itemLevel <= 1 || wearerLevel < limit || wearerLevel >= recommended)
        {
            return 1m;
        }

        return 1m - (decimal)(recommended - wearerLevel) / (recommended - limit) * (1m - 0.05m * itemLevel);
    }
}
