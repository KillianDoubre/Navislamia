using System;
using System.Threading.Tasks;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.Services.Maintenance;

namespace Navislamia.Game.Services;

/// <summary>
/// The one-off fix that comes with <c>Version0032_ItemBirthBackfill</c>: items used to be made at level 1 and +0 whatever
/// their resource says, quest rewards without durability. An item never goes below the level it is made at, so a lower
/// one proves a wrong birth.
/// </summary>
public static class ItemBirthBackfill
{
    public const string Migration = "20261222230000_Version0032_ItemBirthBackfill";

    public static Task<int> RunAsync(TelecasterContext telecaster, IItemMatchCatalog catalog) =>
        DataBackfills.CorrectAsync(telecaster, telecaster.Items, item =>
        {
            if (!catalog.TryGetFields(item.ItemResourceId, out var row)) return false;
            var card = row.Group == ItemGroup.Skillcard;
            var birth = row.Birth;
            var before = (item.Level, item.Enhance, item.Flag);
            if (birth.Level > 1 && item.Level < birth.Level)
            {
                item.Level = (uint)birth.Level;
                item.Enhance = Math.Max(item.Enhance, (uint)Math.Max(0, birth.Enhance));
            }

            if (card && item.Enhance == 0) item.Enhance = (uint)Math.Max(1, birth.Enhance);
            if (birth.Flags != 0 && item.Flag is ItemFlag.None or (ItemFlag)0) item.Flag = (ItemFlag)birth.Flags;
            return before != (item.Level, item.Enhance, item.Flag);
        });
}
