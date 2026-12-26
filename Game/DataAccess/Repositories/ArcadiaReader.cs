using Microsoft.EntityFrameworkCore;
using Navislamia.Game.DataAccess.Contexts;

namespace Navislamia.Game.DataAccess.Repositories;

/// <summary>
/// A reader of the resource database. Each read opens its own context: the readers live as long as the server, and a
/// context held that long keeps a connection's state and does not bear two threads.
/// </summary>
public abstract class ArcadiaReader(DbContextOptions<ArcadiaContext> options)
{
    protected ArcadiaContext Open() => new(options);
}
