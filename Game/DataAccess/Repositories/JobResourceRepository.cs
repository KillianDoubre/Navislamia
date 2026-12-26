using System.Collections.Generic;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Repositories.Interfaces;

namespace Navislamia.Game.DataAccess.Repositories;

public class JobResourceRepository(DbContextOptions<ArcadiaContext> options) : ArcadiaReader(options), IJobResourceRepository
{
    public IReadOnlyList<JobStatFields> GetJobStatIds()
    {
        using var context = Open();
        return context.JobResources
            .AsNoTracking()
            .Select(job => new JobStatFields((int)job.Id, job.StatId))
            .ToList();
    }

    public IReadOnlyList<JobWearFields> GetWearFields()
    {
        using var context = Open();
        return context.JobResources.AsNoTracking()
        .Select(job => new JobWearFields((int)job.Id, job.JobClass, job.JobDepth)).ToList();
    }
}
