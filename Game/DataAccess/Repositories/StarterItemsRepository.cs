using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories.Interfaces;

namespace Navislamia.Game.DataAccess.Repositories;

public class StarterItemsRepository : IStarterItemsRepository
{
    private readonly ILogger<StarterItemsRepository> _logger;
    private readonly DbContextOptions<TelecasterContext> _options;

    public StarterItemsRepository(ILogger<StarterItemsRepository> logger, DbContextOptions<TelecasterContext> options)
    {
        _logger = logger;
        _options = options;
    }
    
    public async Task<IEnumerable<StarterItemsEntity>> GetStarterItemsByJobAsync(Race race)
    {
        await using var context = new TelecasterContext(_options);
        return await context.StarterItems.AsNoTracking().Where(s => s.Race == race).ToListAsync();
    }
}