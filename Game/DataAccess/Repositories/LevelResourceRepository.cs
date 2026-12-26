using System.Collections.Generic;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Entities.Arcadia;
using Navislamia.Game.DataAccess.Repositories.Interfaces;

namespace Navislamia.Game.DataAccess.Repositories;

public class LevelResourceRepository(DbContextOptions<ArcadiaContext> options) : ArcadiaReader(options), ILevelResourceRepository
{
    public IReadOnlyList<LevelResourceEntity> GetAll()
    {
        using var context = Open();
        return context.LevelResources
            .AsNoTracking()
            .Select(level => new LevelResourceEntity
            {
                Level = level.Level,
                NormalExp = level.NormalExp,
                JLvs = level.JLvs
            })
            .ToList();
    }
}
