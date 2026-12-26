using System.Threading.Tasks;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Configuration.Options;
using System.Collections.Generic;

namespace Navislamia.Game.Services;

/// <summary>
/// The Epic 7.3 quest cycle: NPC dialogs, acceptance, objective updates, removal and rewards.
/// </summary>
public interface IQuestService
{
    /// <summary>
    /// Sends the complete <c>TM_SC_QUEST_LIST</c> (600) of the client's character. The client clears its
    /// own container on receive, so this frame is a full resynchronisation, never a delta.
    /// </summary>
    Task SendQuestListAsync(GameClient client);

    /// <summary>
    /// Handles <c>TM_CS_DROP_QUEST</c> (603): judge the code, erase the quest from the character's state,
    /// answer and resynchronise the list.
    /// </summary>
    Task DropQuestAsync(GameClient client, GameActionPackets.DropQuestRequest request);

    /// <summary>
    /// Handles <c>TM_CS_END_QUEST</c> (605): judge the frame, then the character's state, and answer a
    /// <c>TS_SC_RESULT</c> tagged 605. Consumption, rewards and completion commit atomically.
    /// </summary>
    Task EndQuestAsync(GameClient client, GameActionPackets.EndQuestRequest request);

    bool HasNpcQuests(int npcId);
    Task<IReadOnlyList<NpcDialogMenuEntry>> GetNpcOffersAsync(GameClient client, int npcId);
    Task<NpcDialogDefinition> GetQuestDialogAsync(GameClient client, int npcId, int code, string title);
    Task StartQuestAsync(GameClient client, int npcId, int code, int textId);

    /// <summary>
    /// The page <c>TM_CS_QUEST_INFO</c> (604) asks from the quest journal: the text the quest was taken with, or the hand-in
    /// page of a finished quest that needs no NPC. Null for a quest the player does not have.
    /// </summary>
    Task<NpcDialogDefinition> GetQuestInfoAsync(GameClient client, int code) => Task.FromResult<NpcDialogDefinition>(null);

    /// <summary><c>force_start_quest</c>: a quest that follows another by itself, whatever its own conditions.</summary>
    Task ForceStartQuestAsync(GameClient client, int npcId, int code, int textId) => Task.CompletedTask;

    /// <summary><c>reset_finished_quest</c>: forgets that a quest was done, so that it can be taken again.</summary>
    Task ResetFinishedQuestAsync(GameClient client, int code) => Task.CompletedTask;

    /// <summary>What runs a quest's script and shows its page: (client, NPC, quest, script). Set by the dialogues, which know both.</summary>
    void AttachScripts(System.Func<GameClient, int, int, string, Task> run) { }

    /// <summary>What runs a monster's death script: (killer, monster, x, y, z). Set by the NPC scripts.</summary>
    void AttachDeathScripts(System.Func<GameClient, int, float, float, float, Task> run) { }

    /// <summary>
    /// The script of a monster's death (<c>script_on_dead</c>), run for whoever struck the last blow and nobody else
    /// (<c>StructMonster::onDead</c>).
    /// </summary>
    Task RunDeathScriptAsync(GameClient killer, int monsterId, float x, float y, float z) => Task.CompletedTask;

    /// <summary>Whether one of these quests is in progress, answered from the session.</summary>
    Task<bool> HasInProgressAsync(GameClient client, IReadOnlyCollection<int> codes) => Task.FromResult(false);
    Task OnMonsterKilledAsync(GameClient client, int monsterId, float x, float y, float z);
    Task LeaveWorldAsync(GameClient client);
    Task RefreshAsync(GameClient client);
    Task<bool> SetQuestStatusAsync(GameClient client, int code, int index, int value) => Task.FromResult(false);

    /// <summary>All the character's quests in one read, for a script that asks for several.</summary>
    Task<QuestLog> GetQuestLogAsync(GameClient client) => Task.FromResult(QuestLog.None);
    Task<Navislamia.Game.DataAccess.Entities.Telecaster.CharacterQuestEntity> StageScriptStatusAsync(
        GameClient client, Navislamia.Game.DataAccess.Repositories.Interfaces.ICharacterRepository repository,
        int code, int index, int value) => Task.FromResult<Navislamia.Game.DataAccess.Entities.Telecaster.CharacterQuestEntity>(null);
    void PublishScriptStatus(GameClient client, Navislamia.Game.DataAccess.Entities.Telecaster.CharacterQuestEntity quest) { }
    Task<int> RunScriptAsync(GameClient client, string script) => Task.FromResult(0);
    Navislamia.Game.Scripting.QuestScriptContext CreateScriptContext(GameClient client) => null;

    /// <summary>
    /// The official <c>get_quest_progress(code)</c>: <c>255</c> completed, <c>2</c> finishable, <c>1</c> in progress,
    /// <c>0</c> next to be taken (the quests before it are done, see <see cref="QuestRules.IsNext"/>), <c>-1</c> anything else.
    /// </summary>
    Task<int> GetQuestProgressAsync(GameClient client, int code) => Task.FromResult(-1);

    /// <summary>
    /// All server-side favor counters persisted for <paramref name="characterName"/> (<c>CharacterFavors</c>).
    /// The official Rappelz client has no packet or UI displaying favor (<c>StructPlayer::m_vFavorInfo</c> is server-only).
    /// </summary>
    Task<IReadOnlyList<CharacterFavorEntry>> GetFavorsAsync(string characterName) =>
        Task.FromResult<IReadOnlyList<CharacterFavorEntry>>(System.Array.Empty<CharacterFavorEntry>());
}

/// <summary>One persisted favor counter (<c>favor_id</c> = NPC id for group 999, or favor group id).</summary>
public readonly record struct CharacterFavorEntry(int FavorId, int Value);
