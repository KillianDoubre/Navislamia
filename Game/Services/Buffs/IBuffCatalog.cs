using Navislamia.Game.DataAccess.Repositories.Interfaces;

namespace Navislamia.Game.Services.Buffs;

public interface IBuffCatalog
{
    int Count { get; }

    bool TryGet(int skillId, out CastableBuffFields fields);
}
