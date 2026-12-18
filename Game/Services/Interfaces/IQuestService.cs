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
    /// Recomputes the quest mark of every quest NPC for this player and sends a <c>TS_SC_STATUS_CHANGE</c> (500) for
    /// each NPC in view whose mark changed (official <c>SendNPCStatusInVisibleRange</c>).
    /// </summary>
    Task RefreshNpcMarksAsync(GameClient client) => Task.CompletedTask;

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
    Task OnMonsterKilledAsync(GameClient client, int monsterId, float x, float y, float z);
    Task LeaveWorldAsync(GameClient client);
    Task RefreshAsync(GameClient client);
    Task<bool> SetQuestStatusAsync(GameClient client, int code, int index, int value) => Task.FromResult(false);

    /// <summary>Official get_quest_status: a 1-based objective's value, 0 when the quest is not held.</summary>
    Task<int> GetQuestStatusAsync(GameClient client, int code, int index) => Task.FromResult(0);
    Task<Navislamia.Game.DataAccess.Entities.Telecaster.CharacterQuestEntity> StageScriptStatusAsync(
        GameClient client, Navislamia.Game.DataAccess.Repositories.Interfaces.ICharacterRepository repository,
        int code, int index, int value) => Task.FromResult<Navislamia.Game.DataAccess.Entities.Telecaster.CharacterQuestEntity>(null);
    void PublishScriptStatus(GameClient client, Navislamia.Game.DataAccess.Entities.Telecaster.CharacterQuestEntity quest) { }
    Task<int> RunScriptAsync(GameClient client, string script) => Task.FromResult(0);
    Navislamia.Game.Scripting.QuestScriptContext CreateScriptContext(GameClient client) => null;

    /// <summary>
    /// The official <c>get_quest_progress(code)</c>: <c>255</c> completed, <c>2</c> finishable, <c>1</c> in progress,
    /// <c>0</c> not taken, <c>-1</c> unknown code. "Not taken" does not judge whether the quest could be accepted.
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
