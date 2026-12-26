using System;
using System.Collections.Generic;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.Services.Stats;

namespace Navislamia.Game.Services.Creatures;

/// <summary>
/// The pure rules of taming and summoning, from the official server source: <c>GameProc.cpp</c>
/// (<c>SetTamer</c>, <c>ClearTamer</c>, <c>ProcTame</c>, <c>AllocNewSummon</c>),
/// <c>StructPlayer::EquipSummon</c>, <c>StructSkill</c>'s taming checks, <c>GameRule.h</c>.
/// </summary>
public static class CreatureRules
{
    /// <summary><c>Skill 1801</c>, Creature Control: its level is the number of formation slots, at most 6.</summary>
    public const int CreatureControlSkill = 1801;

    public const int MaxSlots = 6;

    /// <summary><c>GameRule::SUMMON_FOLLOWING_LIMIT_RANGE</c>: beyond it, a creature no longer follows (<c>TOO_FAR</c>).</summary>
    public const float FollowLimitRange = 150 * 12f;

    /// <summary>
    /// The speed of a creature following its master: the master's, × 1.2 from 3 metres behind and × 1.5 from 40
    /// (<c>SUMMON_FOLLOWING_FIRST/SECOND_SPEED_UP_*</c>).
    /// </summary>
    public static byte FollowSpeed(byte masterSpeed, float behind) =>
        (byte)Math.Min(byte.MaxValue, behind >= 40 * 12f ? (int)(masterSpeed * 1.5f)
            : behind >= 3 * 12f ? (int)(masterSpeed * 1.2f) : masterSpeed);

    /// <summary>
    /// <c>GameRule::TAMING_INTERVAL = 30000</c> ar_time ticks — 5 minutes, refreshed by every hit of the tamer
    /// (<c>StructMonster::onDamage</c>); past it the tamer is cleared (<c>MonsterAI.cpp:968</c>).
    /// </summary>
    public const uint TamingIntervalTicks = 30000;

    /// <summary><c>RANGE_LIMIT = 500</c> (<c>Extern.h</c>): a tamer farther than this from the corpse fails.</summary>
    public const float TamingRange = 500;

    /// <summary>The summon name field: 18 usable characters (<c>GameSummonPackets.NameSize - 1</c>).</summary>
    public const int MaxNameLength = 18;

    /// <summary>
    /// <c>ITEM_CODE_MIRROR_OF_TAMING_CARD_ON_TEST</c>, <c>…_CARD</c> and <c>…_TRADABLE</c>, in the order
    /// <c>ProcTame</c> looks for them: the first one found is broken by the draw and protects the card from a failure.
    /// </summary>
    public static readonly int[] MirrorOfTamingCards = { 9000111, 960019, 960021 };

    public static ItemFlag WithSummonFlag(ItemFlag flag) =>
        (ItemFlag)unchecked((int)(Raw(flag) | TamingRules.SummonCardMask));

    public static bool IsBound(ItemFlag flag) => TamingRules.IsBoundSummonCard(flag);

    /// <summary>
    /// <c>fillItemBaseInfo</c> (SendMessage.cpp:252-266) and <c>SCreatureInfo::SetEvolutionLevel</c>
    /// (SSummonSlotMgr.cpp:52-65): a bound creature card carries its summon UID in <c>socket[0]</c> and its
    /// evolution stage levels in <c>socket[1..3]</c> (basic, growth, evolved). The 7.3 client reads
    /// <c>socket[1..3]</c> from <c>TS_SC_INVENTORY</c> to compute evolution depth and unlock creature skill tree
    /// nodes; leaving them zero hides the entire creature skill tree.
    /// </summary>
    public static long[] CardSockets(long summonId, int level, int[] previousLevels)
    {
        var sockets = new long[4];
        sockets[0] = summonId;
        var slot = 1;
        if (previousLevels is not null)
        {
            for (var i = 0; i < Math.Min(2, previousLevels.Length); i++)
            {
                if (previousLevels[i] > 0)
                {
                    sockets[slot++] = previousLevels[i];
                }
            }
        }

        if (slot < sockets.Length)
        {
            sockets[slot] = Math.Max(1, level);
        }

        return sockets;
    }

    /// <summary>
    /// Ensures <paramref name="item"/>'s four socket slots hold <see cref="CardSockets"/>; returns whether any slot
    /// changed.
    /// </summary>
    public static bool SyncCardSockets(ItemEntity item, long summonId, int level, int[] previousLevels)
    {
        if (item is null || summonId == 0)
        {
            return false;
        }

        var expected = CardSockets(summonId, level, previousLevels);
        var current = item.SocketItemIds;
        if (current is { Length: 4 }
            && current[0] == expected[0] && current[1] == expected[1]
            && current[2] == expected[2] && current[3] == expected[3])
        {
            return false;
        }

        item.SocketItemIds = expected;
        return true;
    }

    /// <summary>
    /// <c>DB_Login</c> (DB_Login.cpp:1240-1242): a bound card carries its creature's summon code, set again from the
    /// summon row when they differ. The 7.3 client reads it at offset 71 of the item record (the field the repository
    /// names <c>appearance_code</c>, kept in <see cref="ItemEntity.AppearanceCode"/>) for every creature portrait
    /// (SFrame.exe <c>0x4a69a0</c>, <c>creature_faceicon</c>); a card the code was never written on shows no creature.
    /// Also syncs <see cref="ItemEntity.SocketItemIds"/> with the creature's UID and evolution levels so the client
    /// builds the creature's skill tree. Returns whether a card changed.
    /// </summary>
    public static bool SyncCardSummonCodes(IEnumerable<ItemEntity> items, IEnumerable<SummonEntity> summons)
    {
        if (items is null || summons is null)
        {
            return false;
        }

        var byCard = new Dictionary<long, SummonEntity>();
        foreach (var summon in summons)
        {
            byCard[summon.CardItemId] = summon;
        }

        var changed = false;
        foreach (var item in items)
        {
            if (!IsBound(item.Flag) || !byCard.TryGetValue(item.Id, out var summon))
            {
                continue;
            }

            if (item.AppearanceCode != summon.SummonResourceId)
            {
                item.AppearanceCode = summon.SummonResourceId;
                changed = true;
            }

            if (SyncCardSockets(item, summon.Id, summon.Lv, summon.PreviousLevel))
            {
                changed = true;
            }
        }

        return changed;
    }

    private static uint Raw(ItemFlag flag) => flag == ItemFlag.None ? 0u : unchecked((uint)flag);

    /// <summary>The slots a Creature Control level opens.</summary>
    public static int SlotCount(int creatureControlLevel) => Math.Clamp(creatureControlLevel, 0, MaxSlots);

    /// <summary>
    /// <c>ProcTame</c>: <c>c_fixed10 p = taming_percentage × (var0 × level + var1 × enhance + 1) × 100</c>, a
    /// fixed-point value of factor 10 000, against <c>XRandom(1, 1 000 000)</c> — it fails when
    /// <c>p.get() &lt; roll</c>. So the chance is <c>taming_percentage × (var0 × level + var1 × enhance + 1)</c>.
    /// </summary>
    public static bool TamingSucceeds(decimal tamingPercentage, decimal var0, decimal var1, int skillLevel,
        int enhance, int roll)
    {
        var fixedValue = (long)decimal.Floor(tamingPercentage * (var0 * skillLevel + var1 * enhance + 1) * 100 * 10000);
        return fixedValue >= roll;
    }

    /// <summary>
    /// A summon's stats at a level (<see cref="SummonProgression.Stats"/>); without its master's context, the
    /// summon is taken as its master's level, with no Creature Mastery and no card enhance.
    /// </summary>
    public static StatBlock SummonStats(SummonResourceInfo summon, int level) =>
        SummonProgression.Stats(summon, level, new SummonStatContext(Math.Max(1, level)));

    public static StatBlock SummonStats(SummonResourceInfo summon, int level, SummonStatContext context) =>
        SummonProgression.Stats(summon, level, context);

    /// <summary>The official default reach of a unit whose <c>attack_range</c> is empty (<c>GameRule::DEFAULT_ATTACK_RANGE</c>).</summary>
    public const float DefaultAttackRange = 0.5f;

    /// <summary>
    /// Whether a summon reaches a monster, the rule of <c>StructCreature::processAttack</c> (StructCreature.cpp:4265-4292)
    /// the player's swing already follows: the distance between the two bodies (half a unit size off each centre)
    /// against <c>12 × attack_range</c> (<c>GetRealAttackRange</c>, the column ×100 at load, MonsterLoader.cpp:766),
    /// times 1.2, or 1.5 on a walking target. An empty column is the default 0.5 m (CalculateStat.cpp:447). The
    /// slack was missing: a client that stopped its creature right at the edge of its own reach got TOO_FAR forever.
    /// </summary>
    public static bool SummonInReach(SummonResourceInfo summon, float summonX, float summonY, float monsterX,
        float monsterY, float monsterSize, float monsterScale, bool monsterMoving) =>
        Casting.CastRules.InRange(Casting.CastRules.WeaponRange,
            (summon.AttackRange > 0 ? summon.AttackRange : DefaultAttackRange) * 100f, summonX, summonY,
            CombatRange.UnitSize(summon.Size, summon.Scale), monsterX, monsterY,
            CombatRange.UnitSize(monsterSize, monsterScale), monsterMoving);

    public static string TrimName(string name) =>
        string.IsNullOrEmpty(name) ? "Creature" : name.Length <= MaxNameLength ? name : name[..MaxNameLength];

    /// <summary>
    /// Why the cards asked for and left out of <paramref name="resolved"/> were left out, in the order of
    /// <c>StructPlayer::EquipSummon</c>'s checks: a slot beyond the Creature Control level, a card that is not tamed
    /// (no <c>ITEM_FLAG_SUMMON</c>: an empty card), or a summon that could not be allocated.
    /// </summary>
    public static IReadOnlyList<(uint Card, string Reason)> FormationRefusals(IReadOnlyList<uint> requested,
        IReadOnlyList<long> resolved, int slotCount, Func<long, bool> isBound)
    {
        var refusals = new List<(uint, string)>();
        for (var i = 0; i < requested.Count; i++)
        {
            var card = requested[i];
            if (card == 0 || System.Linq.Enumerable.Contains(resolved, (long)card)) continue;
            refusals.Add((card, i >= slotCount
                ? $"slot {i + 1} is beyond the {slotCount} slot(s) of Creature Control"
                : isBound(card) ? "its summon could not be allocated" : "the card is not tamed (no ITEM_FLAG_SUMMON)"));
        }

        return refusals;
    }

    /// <summary>
    /// <c>StructPlayer::EquipSummon</c>. A bound card the request no longer lists is unbound, unless its summon is
    /// in the world, which fails the whole formation (null: the client gets its formation back unchanged). A
    /// newly listed card is bound only when <paramref name="canBind"/> accepts it (owned, in the bag, a summon
    /// card carrying the summon flag); a card already bound keeps its place wherever it moves. A card listed
    /// twice is bound once, and slots past the Creature Control level stay empty.
    /// </summary>
    public static long[] ResolveFormation(IReadOnlyList<long> current, IReadOnlyList<uint> requested, int slotCount,
        Func<long, bool> canBind, Func<long, bool> isInWorld)
    {
        var bound = new HashSet<long>();
        for (var i = 0; i < MaxSlots; i++)
        {
            var card = i < current.Count ? current[i] : 0;
            if (card != 0)
            {
                bound.Add(card);
            }
        }

        var wanted = new HashSet<long>();
        for (var i = 0; i < Math.Min(slotCount, requested.Count); i++)
        {
            if (requested[i] != 0)
            {
                wanted.Add(requested[i]);
            }
        }

        foreach (var card in bound)
        {
            if (!wanted.Contains(card) && isInWorld(card))
            {
                return null;
            }
        }

        var result = new long[MaxSlots];
        var placed = new HashSet<long>();
        for (var i = 0; i < slotCount && i < requested.Count; i++)
        {
            long card = requested[i];
            if (card == 0 || !placed.Add(card))
            {
                continue;
            }

            if (bound.Contains(card) || canBind(card))
            {
                result[i] = card;
            }
            else
            {
                placed.Remove(card);
            }
        }

        return result;
    }
}
