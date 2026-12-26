using System.Linq;
using System.Threading.Tasks;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.Services.Maintenance;

namespace Navislamia.Game.Services;

/// <summary>
/// The one-off fill that comes with <c>Version0030_CreatureCardDurabilityBackfill</c>: enhancing a creature card used to
/// leave its ethereal durability at 0, so the cards enhanced before are full, not worn out.
/// </summary>
public static class CreatureCardDurabilityBackfill
{
    public const string Migration = "20261222120000_Version0030_CreatureCardDurabilityBackfill";

    public static Task<int> RunAsync(TelecasterContext telecaster, IItemMatchCatalog catalog) =>
        DataBackfills.CorrectAsync(telecaster, telecaster.Items.Where(item => item.Enhance > 0 && item.EtherealDurability == 0), item =>
        {
            if (!catalog.TryGetFields(item.ItemResourceId, out var fields) || fields.Group != ItemGroup.Summoncard) return false;
            item.EtherealDurability = EtherealWearRules.MaxDurability(item, catalog);
            return item.EtherealDurability > 0;
        });
}
