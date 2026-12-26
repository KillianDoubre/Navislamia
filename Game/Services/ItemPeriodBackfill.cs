using System;
using System.Linq;
using System.Threading.Tasks;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.Services.Maintenance;

namespace Navislamia.Game.Services;

/// <summary>
/// The one-off start that comes with <c>Version0033_ItemPeriods</c>: items of limited duration never ran out before, so
/// the ones already held get a full period from now rather than vanishing at the first start.
/// </summary>
public static class ItemPeriodBackfill
{
    public const string Migration = "20261224100000_Version0033_ItemPeriods";

    public static Task<int> RunAsync(TelecasterContext telecaster, IItemMatchCatalog catalog) =>
        DataBackfills.CorrectAsync(telecaster, telecaster.Items.Where(item => item.ExpiresAt == null), item =>
        {
            var known = catalog.TryGetFields(item.ItemResourceId, out var row);
            if (known && row.Birth.Period > 0)
            {
                ItemPeriod.Begin(item, catalog);
                ItemPeriod.Pause(item, DateTime.UtcNow);
                return true;
            }

            // Starter items were given a validity of their own, which decreases always.
            if (item.RemainingTime <= 0 || known && row.Birth.Decrease == ItemDecreaseTimeType.DecreaseInGame) return false;
            ItemPeriod.Begin(item, item.RemainingTime, inGame: false);
            return true;
        });
}
