using Navislamia.Game.Network.Clients;

namespace Navislamia.Game.Services;

public interface INpcDialogService
{
    void Contact(GameClient client, byte[] packet);
    void Select(GameClient client, byte[] packet);

    /// <summary><c>TM_CS_QUEST_INFO</c> (604): shows a quest of the journal, with its hand-in when it needs no NPC.</summary>
    void ShowQuestInfo(GameClient client, int code) { }
}
