using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Entities.Arcadia;
using Navislamia.Game.DataAccess.Repositories.Interfaces;

namespace Navislamia.Game.DataAccess.Repositories;

public class StatResourceRepository(DbContextOptions<ArcadiaContext> options) : ArcadiaReader(options), IStatResourceRepository
{
    public StatResourceEntity GetById(int id)
    {
        using var context = Open();
        return context.StatResources.FirstOrDefault(s => s.Id == id);
    }

    public IReadOnlyList<StatResourceEntity> GetByIds(IReadOnlyCollection<int> ids)
    {
        if (ids.Count == 0)
        {
            return Array.Empty<StatResourceEntity>();
        }

        var wanted = ids.Select(id => (long)id).ToArray();
        using var context = Open();
        return context.StatResources.AsNoTracking().Where(s => wanted.Contains(s.Id)).ToList();
    }
}
