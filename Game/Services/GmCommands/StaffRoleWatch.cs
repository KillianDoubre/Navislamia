using System;
using Navislamia.Game.Network;

namespace Navislamia.Game.Services.GmCommands;

/// <summary>
/// Reads the stored role of the staff online again: <c>DevConsole --set-role</c> runs in a process of its own and only
/// writes the database. Without this loop an ADMIN, whom no command can touch, kept every power until they chose to leave,
/// a stolen account included. It holds <see cref="NetworkService"/> for the client list only, as <c>RateEventTicker</c>.
/// </summary>
public sealed class StaffRoleWatch
{
    /// <summary>How long a role taken from the console may last. One short read for all the staff online.</summary>
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

    public StaffRoleWatch(IGmCommandService commands, NetworkService network) =>
        PeriodicLoop.Start("staff-roles", Interval, () => commands.RefreshRolesAsync(network.AuthorizedGameClients.Values));
}
