using System.Collections.Generic;

namespace Navislamia.Configuration.Options;

public sealed class DungeonOptions
{
    /// <summary>Bit identifying the regional DungeonResource rows. The default is the first exported region.</summary>
    public int LocalFlag { get; set; } = 1;
    public string TimeZone { get; set; } = "Europe/Paris";
    public List<int> ClosedDungeons { get; set; } = new();

    /// <summary>
    /// Keeps the instances the 7.3 client cannot draw (Cubric, 30000; <c>ClientLaterContent</c>). Off on a server; the
    /// room mechanics tests use Cubric, the only exported instance that takes a group.
    /// </summary>
    public bool KeepClientLaterInstances { get; set; }
}
