using System.Collections.Generic;
using System.Threading.Tasks;
using Navislamia.Game.Network.Clients;

namespace Navislamia.Game.Services;

/// <summary>
/// Runs the GM commands typed in chat. <paramref name="everyone"/> is the list of connected clients,
/// passed in rather than taken from <c>NetworkService</c>: injecting it here would be the DI cycle that
/// only throws at runtime.
/// </summary>
public interface IGmCommandService
{
    Task HandleAsync(GameClient client, string message, IEnumerable<GameClient> everyone);

    /// <summary>
    /// Gives the staff among <paramref name="everyone"/> the role the database holds, changed outside the game: the powers
    /// of a lost one end at once. A role given to a player waits for their next entry.
    /// </summary>
    Task RefreshRolesAsync(IEnumerable<GameClient> everyone);
}
