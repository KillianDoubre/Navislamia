using System;
using System.Collections.Generic;
using System.Linq;

namespace Navislamia.Game.Services;

/// <summary>
/// The 24 "dungeon exploration" quests (10186-10189, 10194-10197… 10226-10229): go down to the altar of a dungeon's lord, the
/// last three times against the clock. The official tables give them to NPC 0 and no script starts them, so they were never
/// played: no version of these tables from Epic 7 to Epic 9 links them to anyone. The 7.3 client has their English dialogues
/// but only question marks for their titles, so the menu of the keeper carries them in full (<see cref="TitleOf"/>).
/// <para>This server's own reading, under <c>GameRules:ExplorationQuests</c>: they are given and ended by the keeper of the
/// dungeon, who gives the quests that follow them (kill its lord: 10190 for 10186), and reached where that lord stands.</para>
/// </summary>
public static class ExplorationQuests
{
    private const int QuestsPerDungeon = 4;

    /// <summary>How far from the lord's place the altar counts as reached: a few steps.</summary>
    private const float Margin = 120;

    private readonly record struct Place(float Left, float Top, float Right, float Bottom)
    {
        public bool Holds(float x, float y) =>
            x >= Left - Margin && x <= Right + Margin && y >= Top - Margin && y <= Bottom + Margin;
    }

    private sealed record Dungeon(string Name, int FirstQuest, int Keeper, params Place[] Lairs);

    /// <summary>The spawn areas of the lords (<c>monster-spawns.73.json</c>), in the dungeon and in its twin map.</summary>
    private static readonly Dungeon[] Dungeons =
    [
        // The lord Abhuva (9050013).
        new("Relics of Arid Moonlight", 10186, 4088, new Place(220248, 74760, 221298, 75558), new Place(220248, 123144, 221298, 123942)),
        // Taranida (9070012).
        new("Lost Mines", 10194, 4085, new Place(223608, 9156, 224658, 10248), new Place(223608, 105924, 224658, 107016)),
        // Likirus (9090019).
        new("Crystal Valley", 10202, 4089, new Place(223986, 56574, 225078, 57834), new Place(223986, 88830, 225078, 90090)),
        // 9110015.
        new("Shrine of Palmir Plateau", 10210, 4095, new Place(216888, 135786, 219030, 138012), new Place(216888, 151914, 219030, 154140)),
        // 145010.
        new("The Sanctuary", 10218, 11128, new Place(205968, 119784, 206136, 120036)),
        // 9158002.
        new("Temple of the Ancients", 10226, 4097, new Place(200046, 168378, 200256, 168756))
    ];

    private static Dungeon Of(int quest) =>
        Array.Find(Dungeons, dungeon => quest >= dungeon.FirstQuest && quest < dungeon.FirstQuest + QuestsPerDungeon);

    public static bool Contains(int quest) => Of(quest) is not null;

    /// <summary>The NPC that gives the quest and takes it back, 0 when it is none of these.</summary>
    public static int KeeperOf(int quest) => Of(quest)?.Keeper ?? 0;

    /// <summary>
    /// The title the menu shows, null when the quest is none of these. The words are those of the client for the quests that
    /// follow ("Dungeon Clear: Lost Mines"), its own string for this one being unreadable; the quest log still shows that one.
    /// </summary>
    public static string TitleOf(int quest)
    {
        if (Of(quest) is not { } dungeon) return null;
        var round = quest - dungeon.FirstQuest;
        return round == 0 ? $"Dungeon Exploration: {dungeon.Name}" : $"Dungeon Exploration, Time Attack {round}: {dungeon.Name}";
    }

    /// <summary>Whether the position is the place the quest asks to reach.</summary>
    public static bool IsReached(int quest, float x, float y) => Of(quest)?.Lairs.Any(lair => lair.Holds(x, y)) == true;

    /// <summary>Whether one of the running quests is reached here.</summary>
    public static bool AnyReached(IReadOnlySet<int> running, float x, float y)
    {
        foreach (var dungeon in Dungeons)
        {
            for (var quest = dungeon.FirstQuest; quest < dungeon.FirstQuest + QuestsPerDungeon; quest++)
            {
                if (running.Contains(quest) && IsReached(quest, x, y)) return true;
            }
        }

        return false;
    }
}
