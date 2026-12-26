using System;
using System.Collections.Generic;
using System.Linq;

namespace Navislamia.Game.Services.Progression;

/// <summary>
/// The title condition updates of the official <c>StructTitleManager</c> that come from an event, as a function
/// from a condition type to its increment (null: the event does not touch it). <c>UpdateRelatedTitleCondition</c>
/// matches the three values exactly; a set type takes the increment as its value.
/// </summary>
public static class TitleEvents
{
    public const int DungeonSiegeStart = 5201;
    public const int DungeonSiegeEnd = 5202;
    public const int PlayerKill = 6002;
    public const int PcBangMode = 9000;

    /// <summary>
    /// The script condition of the highest level reached: <c>on_login.lua</c> sets it to <c>max_reached_level</c> and
    /// <c>on_player_level_up.lua</c> raises it with a new highest level. A death that costs a level does not lower it.
    /// </summary>
    public const int MaxReachedLevel = 9002001;

    /// <summary>
    /// The script condition of the Vulcanus clears: <c>ETC_dungeon_prop.lua</c> adds 1 for every player of the instance
    /// when its boss room (respawn group 20013) is cleared.
    /// </summary>
    public const int VulcanusCleared = 9002002;

    /// <summary>
    /// "Enter Vulcanus", the opening of Slayer of Vulcanus. Its type is commented out in the official
    /// (<c>TitleBase.h</c>: <c>TYPE_INSTANCE_DUNGEON_ENTER = 5101</c>, "set via script") and no Lua of ours sets it: the
    /// repository sets it at the entrance of the instance, as the comment describes.
    /// </summary>
    public const int VulcanusEntered = 5101001;

    /// <summary>
    /// The lak of one exchange against rupees (<c>NPC_ChipExchange.lua</c>, <c>ChipExchange_RP_num</c>): a set condition,
    /// so the last exchange counts, not their total. Lak Trader asks for 5,000.
    /// </summary>
    public const int LakExchanged = 9002003;

    public const int ItemGetByCode = 2001;
    public const int SummonPutOnBelt = 3801;

    /// <summary>
    /// <c>UpdateTitleConditionBySummonPutOnBelt</c>: the most cards of one creature on the belt, against each condition
    /// asking that many or fewer. Null for any other type.
    /// </summary>
    public static long? FromBelt(TitleConditionType type, IReadOnlyCollection<int> beltCodes)
    {
        if (type.Category != SummonPutOnBelt || type.Values is not { Length: > 0 }) return null;
        var most = beltCodes.Count == 0 ? 0 : beltCodes.GroupBy(code => code).Max(group => group.Count());
        return type.Values[0] <= most ? 1 : 0;
    }

    /// <summary>StructPlayer::onDead passes the victim's immorality, before its death penalty.</summary>
    public static Func<TitleConditionType, long?> PlayerKilled(decimal victimImmorality) => type =>
        type.Category == PlayerKill && type.Values is { Length: > 0 } && type.Values[0] <= victimImmorality ? 1 : null;
    public static Func<TitleConditionType, long?> SiegeStart(int dungeon, bool attacker) => type =>
        type.Category == DungeonSiegeStart && type.Values is { Length: >= 2 }
        && (type.Values[0] == 0 || type.Values[0] == dungeon) && (type.Values[1] != 0) == attacker ? 1 : null;
    public static Func<TitleConditionType, long?> SiegeEnd(int dungeon, bool attacker, bool success) => type =>
        type.Category == DungeonSiegeEnd && type.Values is { Length: >= 3 }
        && (type.Values[0] == 0 || type.Values[0] == dungeon) && (type.Values[1] != 0) == attacker
        && (type.Values[2] != 0) == success ? 1 : null;
    public const int SummonTameByCode = 3001;
    public const int SummonTameByRate = 3002;
    public const int SummonEquipByCode = 3101;
    public const int SummonEquipByRate = 3102;
    public const int SummonMountByCode = 3301;
    public const int SummonCardGetByCode = 3901;
    public const int SummonCardGetByRate = 3902;
    public const int ItemUseByCode = 2201;
    public const int ItemMixByCode = 2401;

    private static bool Exactly(TitleConditionType type, int category, int value0, int value1 = 0, int value2 = 0) =>
        type.Category == category && type.Values.Length >= 3 && type.Values[0] == value0 && type.Values[1] == value1
        && type.Values[2] == value2;

    /// <summary><c>UpdateTitleConditionBySummonTame</c>: one taming attempt, its summon code, rate and outcome.</summary>
    public static Func<TitleConditionType, long?> SummonTame(int summonCode, int rate, bool success) => type =>
        Exactly(type, SummonTameByCode, summonCode, success ? 1 : 0) || Exactly(type, SummonTameByRate, rate, success ? 1 : 0)
            ? 1 : null;

    public const int SummonEnhanceByCode = 3201;
    public const int SummonEnhanceByRate = 3202;

    /// <summary>
    /// <c>UpdateTitleConditionBySummonEnhance</c>: a creature card enhanced, every condition of its code (or rate)
    /// asking that enhancement or less.
    /// </summary>
    public static Func<TitleConditionType, long?> SummonEnhance(int summonCode, int rate, int enhance) => type =>
        type.Values is { Length: >= 2 } values
        && (type.Category == SummonEnhanceByCode && values[0] == summonCode
            || type.Category == SummonEnhanceByRate && values[0] == rate)
        && values[1] <= enhance ? 1 : null;

    /// <summary><c>UpdateTitleConditionByItemUse</c>.</summary>
    public static Func<TitleConditionType, long?> ItemUsed(int itemCode) => type =>
        Exactly(type, ItemUseByCode, itemCode) ? 1 : null;

    /// <summary><c>UpdateTitleConditionByItemCreateByMixing</c>: each item a mix made, with its count.</summary>
    public static Func<TitleConditionType, long?> ItemsMixed(IReadOnlyList<(int Code, long Count)> made) => type =>
    {
        long? total = null;
        foreach (var (code, count) in made)
        {
            if (Exactly(type, ItemMixByCode, code))
            {
                total = (total ?? 0) + count;
            }
        }

        return total;
    };

    /// <summary>
    /// One creature card of the session, as the state-driven conditions read it. <paramref name="SummonCode"/> is its
    /// first form, <paramref name="Form"/> the one it has now: a mount is named by the latter, only a last form carries.
    /// </summary>
    public readonly record struct Card(int SummonCode, int Rate, int Enhance, bool Tamed, bool Formed, bool Ridden,
        int Form);

    /// <summary>
    /// The summon conditions the official keeps in step with the state (all <c>skip_db_update</c>): its formation
    /// counts (<c>UpdateTitleConditionBySummonEquip</c>, +1 per formed card at least at the enhancement asked), the
    /// ridden summon (<c>…BySummonMount</c>) and the cards held (<c>…BySummonCardGet</c>). Null for any other type.
    /// </summary>
    public static long? FromCards(TitleConditionType type, IReadOnlyCollection<Card> cards)
    {
        var values = type.Values;
        if (values is null || values.Length < 3)
        {
            return null;
        }

        return type.Category switch
        {
            SummonEquipByCode => cards.Count(card => card.Formed && card.SummonCode == values[0] && values[1] <= card.Enhance),
            SummonEquipByRate => cards.Count(card => card.Formed && card.Rate == values[0] && values[1] <= card.Enhance),
            SummonMountByCode => cards.Any(card => card.Ridden && card.Form == values[0]) == (values[1] != 0) && values[2] == 0
                ? 1 : 0,
            SummonCardGetByCode => cards.Any(card => card.SummonCode == values[0] && card.Tamed == (values[1] != 0)) ? 1 : 0,
            SummonCardGetByRate => cards.Any(card => card.SummonCode != 0 && card.Rate == values[0] && card.Tamed == (values[1] != 0))
                ? 1 : 0,
            _ => null
        };
    }
}
