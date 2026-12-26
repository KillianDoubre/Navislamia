using System.Linq;
using System.Threading.Tasks;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.Services.Maintenance;

namespace Navislamia.Game.Services;

/// <summary>
/// The one-off fill that comes with <c>Version0029_SoulstoneEnduranceBackfill</c>: socketing used to leave the endurance of
/// the item as it was, so the items socketed before are full, not worn out. Afterwards a 0 is a real exhaustion.
/// </summary>
public static class SoulstoneEnduranceBackfill
{
    public const string Migration = "20261222090000_Version0029_SoulstoneEnduranceBackfill";

    // The database cannot look inside the array: every item is read.
    public static Task<int> RunAsync(TelecasterContext telecaster, IItemMatchCatalog catalog) =>
        DataBackfills.CorrectAsync(telecaster, telecaster.Items, item =>
        {
            if (item.SocketItemIds?.Any(code => code != 0) != true) return false;
            var full = SoulstoneEndurance.Max(item, catalog);
            if (item.Endurance >= full) return false;
            item.Endurance = full;
            return true;
        });
}
