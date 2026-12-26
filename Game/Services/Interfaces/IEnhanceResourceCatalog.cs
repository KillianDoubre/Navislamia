using Navislamia.Game.DataAccess.Entities.Arcadia;

namespace Navislamia.Game.Services;

/// <summary>
/// The enhancement chances, loaded once at startup and indexed by the composite key of the table
/// <c>(enhance_id, local_flag)</c> — 36 ids have six rows, one per region.
/// </summary>
public interface IEnhanceResourceCatalog
{
    /// <summary>
    /// The row of <paramref name="enhanceId"/> that applies to a server whose country bits are
    /// <paramref name="serverLocalFlag"/>: the first whose <c>local_flag</c> shares a bit with it, NGemity's
    /// filter (<c>ObjectMgr.cpp:1099</c>) applied at lookup rather than at load.
    /// </summary>
    bool TryGetForServer(long enhanceId, int serverLocalFlag, out EnhanceResourceEntity row);
}
