using System.Collections.Generic;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Entities.Arcadia;
using Navislamia.Game.DataAccess.Repositories.Interfaces;

namespace Navislamia.Game.DataAccess.Repositories;

public class NpcResourceRepository(DbContextOptions<ArcadiaContext> options) : ArcadiaReader(options), INpcResourceRepository
{
    public IReadOnlyList<NpcResourceEntity> GetAll()
    {
        using var context = Open();
        return context.NpcResources
            .AsNoTracking()
            .Select(resource => new NpcResourceEntity
            {
                Id = resource.Id,
                X = resource.X,
                Y = resource.Y,
                Z = resource.Z,
                Hp = resource.Hp,
                Level = resource.Level,
                RaceId = resource.RaceId,
                LocalFlag = resource.LocalFlag,
                IsPeriodic = resource.IsPeriodic,
                BeginOfPeriod = resource.BeginOfPeriod,
                EndOfPeriod = resource.EndOfPeriod
            })
            .ToList();
    }
}
