using System.Collections.Generic;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Entities.Arcadia;
using Navislamia.Game.DataAccess.Repositories.Interfaces;

namespace Navislamia.Game.DataAccess.Repositories;

public class EnhanceResourceRepository(DbContextOptions<ArcadiaContext> options) : ArcadiaReader(options), IEnhanceResourceRepository
{
    public IReadOnlyList<EnhanceResourceEntity> GetAll()
    {
        using var context = Open();
        return context.EnhanceResources
            .AsNoTracking()
            .OrderBy(enhance => enhance.Id)
            .ThenBy(enhance => enhance.LocalFlag)
            .ToList();
    }
}
