using System.Collections.Generic;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Entities.Arcadia;
using Navislamia.Game.DataAccess.Repositories.Interfaces;

namespace Navislamia.Game.DataAccess.Repositories;

/// <summary>
/// The reading surface of the quest catalogue: the two Arcadia tables the reference splits it into
/// (<c>ObjectMgr::LoadQuestResource</c>, <c>LoadQuestLinkResource</c>), carried across and never
/// interpreted — which is what the columns of the definition judge is not established. Both tables
/// belong to one catalogue and are read together by the same caller, so they share a repository.
/// </summary>
public class QuestCatalogueRepository(DbContextOptions<ArcadiaContext> options) : ArcadiaReader(options), IQuestCatalogueRepository
{
    public IReadOnlyList<QuestResourceEntity> GetResources()
    {
        using var context = Open();
        return context.QuestResources
            .AsNoTracking()
            .OrderBy(resource => resource.Id)
            .ToList();
    }

    public IReadOnlyList<JobResourceEntity> GetJobs()
    {
        using var context = Open();
        return context.JobResources.AsNoTracking().ToArray();
    }

    public IReadOnlyList<RandomPoolResourceEntity> GetRandomPools()
    {
        using var context = Open();
        return context.RandomPoolResources.AsNoTracking().ToArray();
    }

    public IReadOnlyList<QuestLinkResourceEntity> GetLinks()
    {
        using var context = Open();
        return context.QuestLinkResources
            .AsNoTracking()
            .OrderBy(link => link.NpcId)
            .ThenBy(link => link.QuestId)
            .ToList();
    }
}
