using System.Collections.Generic;
using System.Linq;
using Microsoft.EntityFrameworkCore;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Repositories.Interfaces;

namespace Navislamia.Game.DataAccess.Repositories;

public class JobLevelBonusRepository(DbContextOptions<ArcadiaContext> options) : ArcadiaReader(options), IJobLevelBonusRepository
{
    public IReadOnlyList<JobLevelBonusFields> GetAll()
    {
        using var context = Open();
        return context.JobLevelBonuses
            .AsNoTracking()
            .Select(bonus => new JobLevelBonusFields((int)bonus.Id,
                bonus.Strength, bonus.Vitality, bonus.Dexterity, bonus.Agility,
                bonus.Intelligence, bonus.Wisdom, bonus.Luck,
                bonus.DefaultStrength, bonus.DefaultVitality, bonus.DefaultDexterity, bonus.DefaultAgility,
                bonus.DefaultIntelligence, bonus.DefaultWisdom, bonus.DefaultLuck))
            .ToList();
    }
}
