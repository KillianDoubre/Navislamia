using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Navislamia.Game.Services.Stats;

namespace Navislamia.Game.Services.Progression;

/// <summary>
/// The titles as the chat commands show them. The 7.3 client has no title window and names titles 1-99 only
/// (<c>db_string.rdb</c>); a title it does not name reads <c>Title &lt;id&gt;</c>.
/// </summary>
public static class TitleTexts
{
    private static readonly Dictionary<StatTarget, string> StatNames = new()
    {
        [StatTarget.Strength] = "Strength", [StatTarget.Vitality] = "Vitality", [StatTarget.Agility] = "Agility",
        [StatTarget.Dexterity] = "Dexterity", [StatTarget.Intelligence] = "Intelligence", [StatTarget.Wisdom] = "Wisdom",
        [StatTarget.Luck] = "Luck", [StatTarget.AttackPointRight] = "P.Atk", [StatTarget.MagicPoint] = "M.Atk",
        [StatTarget.Defence] = "P.Def", [StatTarget.MagicDefence] = "M.Def", [StatTarget.AttackSpeed] = "Atk Spd",
        [StatTarget.CastingSpeed] = "Cast Spd", [StatTarget.MoveSpeed] = "Move Spd", [StatTarget.AccuracyRight] = "Accuracy",
        [StatTarget.MagicAccuracy] = "M.Acc", [StatTarget.Critical] = "Critical", [StatTarget.BlockChance] = "Block",
        [StatTarget.BlockDefence] = "Block Def", [StatTarget.Avoid] = "Evasion", [StatTarget.MagicAvoid] = "M.Res",
        [StatTarget.MaxHp] = "Max HP", [StatTarget.MaxMp] = "Max MP", [StatTarget.MaxStamina] = "Max SP",
        [StatTarget.HpRegenPoint] = "HP Regen", [StatTarget.MpRegenPoint] = "MP Regen",
        [StatTarget.HpRegenPercentage] = "HP Regen %", [StatTarget.MpRegenPercentage] = "MP Regen %",
        [StatTarget.MaxWeight] = "Max Weight"
    };

    public static string Name(TitleCatalog catalog, int id) =>
        catalog is not null && catalog.Titles.TryGetValue(id, out var title) && !string.IsNullOrEmpty(title.Name) ? title.Name : null;

    /// <summary>"Slayer of Vulcanus (1)", or "Title 150" for a title the client does not name.</summary>
    public static string Label(TitleCatalog catalog, int id) => Name(catalog, id) is { } name ? $"{name} ({id})" : $"Title {id}";

    /// <summary>"Strength +2, P.Def +40, Max HP +5%": a percentage effect carries a ratio (0.05 is 5 %).</summary>
    public static string Effects(IReadOnlyList<StatEffect> effects)
    {
        if (effects is null || effects.Count == 0) return "no effect";
        return string.Join(", ", effects.Select(effect =>
        {
            var value = effect.IsPercent ? effect.Value * 100 : effect.Value;
            var name = StatNames.TryGetValue(effect.Target, out var known) ? known : effect.Target.ToString();
            return $"{name} {(value < 0 ? "-" : "+")}{Math.Abs(value).ToString("0.##", CultureInfo.InvariantCulture)}"
                   + (effect.IsPercent ? "%" : "");
        }));
    }

    /// <summary>"kill monster 2101 1/3": what the condition asks and the counter against its count.</summary>
    public static string Condition(TitleCatalog catalog, TitleCondition condition, IReadOnlyDictionary<int, long> counters)
    {
        var have = Math.Min(counters?.GetValueOrDefault(condition.TypeId) ?? 0, condition.Count);
        var what = catalog is not null && catalog.Types.TryGetValue(condition.TypeId, out var type)
            ? Describe(catalog, type, condition.Count) : $"condition {condition.TypeId}";
        return $"{what} {have}/{condition.Count}";
    }

    /// <summary>
    /// The achievement conditions of a title, the group closest to done when it has several (any one group is enough,
    /// <see cref="TitleCatalog.Satisfied"/>). Empty when the title asks nothing.
    /// </summary>
    public static string Progress(TitleCatalog catalog, int titleId, IReadOnlyDictionary<int, long> counters) =>
        Progress(catalog, titleId, counters, achieve: true);

    /// <summary>The conditions that open a title (<paramref name="achieve"/> false) or achieve it (true).</summary>
    public static string Progress(TitleCatalog catalog, int titleId, IReadOnlyDictionary<int, long> counters, bool achieve)
    {
        if (catalog is null || !catalog.Conditions.TryGetValue(titleId, out var all)) return "";
        var best = all.Where(c => c.Achieve == achieve).GroupBy(c => c.Group)
            .OrderByDescending(group => group.Average(c => c.Count <= 0 ? 1.0
                : Math.Min(counters?.GetValueOrDefault(c.TypeId) ?? 0, c.Count) / (double)c.Count))
            .ThenBy(group => group.Key)
            .FirstOrDefault();
        return best is null ? "" : string.Join(", ", best.Select(c => Condition(catalog, c, counters)));
    }

    private static string Describe(TitleCatalog catalog, TitleConditionType type, long count)
    {
        var v = type.Values ?? Array.Empty<int>();
        int Value(int i) => i < v.Length ? v[i] : 0;
        // The script conditions (category 0) are told apart by their id, as the official Lua sets them.
        switch (type.Id)
        {
            case TitleEvents.MaxReachedLevel: return $"reach level {count}";
            case TitleEvents.VulcanusCleared: return "clear Vulcanus";
            case TitleEvents.VulcanusEntered: return "enter Vulcanus";
            case ChipExchange: return "exchange chips for lak (not tracked yet)";
            case StaffGranted: return "granted by the staff";
        }

        return type.Category switch
        {
            1001 => $"kill monster {Value(0)}",
            1002 => $"kill a monster of taming group {Value(0)}",
            2201 => $"use item {Value(0)}",
            2401 => $"craft item {Value(0)}",
            TitleEvents.SummonTameByCode => Value(1) != 0 ? $"tame creature {Value(0)}" : $"fail to tame creature {Value(0)}",
            TitleEvents.SummonTameByRate => Value(1) != 0 ? $"tame a creature of rate {Value(0)}" : $"fail to tame a creature of rate {Value(0)}",
            TitleEvents.SummonEquipByCode => $"form creature {Value(0)} at +{Value(1)}",
            TitleEvents.SummonEquipByRate => $"form a creature of rate {Value(0)} at +{Value(1)}",
            TitleEvents.SummonEnhanceByCode => $"enhance creature {Value(0)} to +{Value(1)}",
            TitleEvents.SummonEnhanceByRate => $"enhance a creature of rate {Value(0)} to +{Value(1)}",
            TitleEvents.SummonMountByCode => $"ride creature {Value(0)}",
            TitleEvents.SummonCardGetByCode => $"hold a card of creature {Value(0)}",
            TitleEvents.SummonCardGetByRate => $"hold a card of a creature of rate {Value(0)}",
            4001 => $"start quest {Value(0)}",
            4002 => $"complete quest {Value(0)}",
            TitleEvents.DungeonSiegeStart => "take part in a dungeon siege",
            TitleEvents.DungeonSiegeEnd => Value(2) != 0 ? "win a dungeon siege" : "lose a dungeon siege",
            6001 => "turn PK mode on",
            TitleEvents.PlayerKill => $"defeat a player of immorality {Value(0)} or more",
            6101 => $"have an immorality of {Value(0)} to {Value(1)}",
            7001 => $"learn skill {Value(0)} to level {Value(1)}",
            8001 => $"own {Label(catalog, Value(0))}",
            9001 => $"carry {(Value(0) * 10000L).ToString("N0", CultureInfo.InvariantCulture)} gold",
            TitleEvents.PcBangMode => $"play in a PC bang (mode {Value(0)})",
            TitleEvents.ItemGetByCode => $"hold item {Value(0)}",
            TitleEvents.SummonPutOnBelt => $"put {Value(0)} cards of one creature on the belt",
            _ => $"condition {type.Id} (not tracked yet)"
        };
    }

    /// <summary><c>NPC_ChipExchange.lua</c>, an NPC the 7.3 catalogue does not have.</summary>
    private const int ChipExchange = 9002003;

    /// <summary>The GM titles, set by nothing but the staff (<c>/granttitle</c>).</summary>
    private const int StaffGranted = 9002004;
}
