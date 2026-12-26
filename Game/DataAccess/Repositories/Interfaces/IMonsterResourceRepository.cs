using System.Collections.Generic;
using Navislamia.Game.DataAccess.Entities.Arcadia;

namespace Navislamia.Game.DataAccess.Repositories.Interfaces;

public interface IMonsterResourceRepository
{
    /// <summary>The whole table, read once: the world keeps it in memory.</summary>
    IReadOnlyList<MonsterResourceEntity> GetAll();
}
