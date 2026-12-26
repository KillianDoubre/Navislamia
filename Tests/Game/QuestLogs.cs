using Navislamia.Game.Services;

namespace Tests.Game;

/// <summary>A quest log from what get_quest_progress answers: 255 completed, 2 finishable, 1 in progress, 0 not taken.</summary>
internal static class QuestLogs
{
    public static QuestLog Of(params (int Code, int Progress)[] quests) => new(
        quests.Where(q => q.Progress is 1 or 2).ToDictionary(q => q.Code,
            q => (q.Progress == 2 ? QuestRules.Finishable : QuestRules.InProgress, new int[6])),
        quests.Where(q => q.Progress == 255).Select(q => q.Code).ToHashSet(),
        code => quests.Any(q => q.Code == code && q.Progress == 0));
}
