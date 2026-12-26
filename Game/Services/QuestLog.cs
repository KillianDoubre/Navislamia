using System;
using System.Collections.Generic;

namespace Navislamia.Game.Services;

/// <summary>
/// A character's quests as they stood when a script started: the script asks for them one by one, without a wait for the
/// database at each question.
/// </summary>
public sealed class QuestLog(IReadOnlyDictionary<int, (byte Progress, int[] Status)> active, IReadOnlySet<int> completed,
    Func<int, bool> startable)
{
    public static QuestLog None { get; } = new(new Dictionary<int, (byte, int[])>(), new HashSet<int>(), _ => false);

    /// <summary>See <see cref="IQuestService.GetQuestProgressAsync"/>.</summary>
    public int Progress(int code) =>
        active.TryGetValue(code, out var quest) ? quest.Progress == QuestRules.Finishable ? 2 : 1
        : startable(code) ? 0
        : completed.Contains(code) ? 255 : -1;

    /// <summary>The official <c>get_quest_status</c>: a 1-based objective's value, 0 when the quest is not held.</summary>
    public int Status(int code, int index) =>
        index is >= 1 and <= 6 && active.TryGetValue(code, out var quest) ? QuestRules.Slots(quest.Status)[index - 1] : 0;
}
