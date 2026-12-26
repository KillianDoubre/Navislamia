using System.Linq;
using System.Threading.Tasks;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.Services.Maintenance;

namespace Navislamia.Game.Services;

/// <summary>
/// The one-off fill that comes with <c>Version0021_EtherealDurabilityBackfill</c>: before the wear existed nothing set an
/// item's ethereal durability (<c>StructItem::AllocItem</c> starts it at the maximum), so every stored 0 on an item whose
/// resource has a maximum is an item never initialised, not an exhausted one. It must run only when that migration is
/// applied: afterwards a 0 is a real exhaustion.
/// </summary>
public static class EtherealDurabilityBackfill
{
    public const string Migration = "20261004132139_Version0021_EtherealDurabilityBackfill";

    public static Task<int> RunAsync(TelecasterContext telecaster, IItemMatchCatalog catalog) =>
        DataBackfills.CorrectAsync(telecaster, telecaster.Items.Where(item => item.EtherealDurability == 0), item =>
        {
            if (!catalog.TryGetFields(item.ItemResourceId, out var fields) || fields.Mix is not { MaxEtherealDurability: > 0 } mix)
                return false;
            item.EtherealDurability = mix.MaxEtherealDurability;
            return true;
        });
}
