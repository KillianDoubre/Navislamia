using Navislamia.Game.Network.Clients;

namespace Navislamia.Game.Services.Party;

/// <summary>
/// Official Deathmatch party restrictions: creating, joining or inviting while in Deathmatch answers
/// <c>ERROR_IN_DEATHMATCH</c>, and inviting a player inside Deathmatch answers <c>ERROR_TARGET_IN_DEATHMATCH</c>.
/// </summary>
public sealed partial class PartyService
{
    private readonly Deathmatch.IDeathmatchCatalog _deathmatch;

    private bool IsRefusedByDeathmatch(GameClient client, string[] tokens)
    {
        if (_deathmatch is null)
        {
            return false;
        }

        var command = tokens[0].ToLowerInvariant();
        var info = client.ConnectionInfo;
        if (command is "/pcreate" or "/pjoin" or "/pinvite" && _deathmatch.IsInDeathmatch(info.X, info.Y))
        {
            Reply(client, "ERROR_IN_DEATHMATCH");
            return true;
        }

        if (command == "/pinvite" && tokens.Length >= 2 && FindOnline(tokens[1]) is { } target
            && _deathmatch.IsInDeathmatch(target.ConnectionInfo.X, target.ConnectionInfo.Y))
        {
            Reply(client, "ERROR_TARGET_IN_DEATHMATCH");
            return true;
        }

        return false;
    }
}
