using System.Linq;
using Microsoft.EntityFrameworkCore;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Repositories.Interfaces;

namespace Navislamia.Game.DataAccess.Repositories;

public class BannedWordsRepository(DbContextOptions<ArcadiaContext> options) : ArcadiaReader(options), IBannedWordsRepository
{
    public bool IsBannedWord(string value)
    {
        using var context = Open();
        var lowered = value.ToLowerInvariant();
        return context.BannedWordsResources.Any(b => b.Word.ToLower() == lowered);
    }
    
    public bool ContainsBannedWord(string value)
    {
        using var context = Open();
        var lowered = value.ToLowerInvariant();
        return context.BannedWordsResources.Any(b => lowered.Contains(b.Word.ToLower()));
    }
}