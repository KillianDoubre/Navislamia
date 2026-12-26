using System.Collections.Generic;
using Navislamia.Game.DataAccess.Entities.Arcadia;

namespace Navislamia.Game.Services;

/// <summary>
/// The recipes of the crafting engine, loaded once at startup.
/// </summary>
public interface IMixResourceCatalog
{
    /// <summary>
    /// Every recipe in the order of the table (<c>Id</c> ascending). The order is meaningful: the
    /// resolution keeps the first rule that matches (NGemity <c>MixManager.cpp:244-246</c>).
    /// </summary>
    IReadOnlyList<MixResourceEntity> Rules { get; }
}
