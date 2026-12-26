using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Entities.Auth;
using Navislamia.Game.DataAccess.Repositories.Interfaces;

namespace Navislamia.Game.DataAccess.Repositories;

/// <summary>
/// The accounts of the auth server. Every operation opens its own context: logins arrive on independent connections,
/// a shared one threw as soon as two players logged in together (the second never got its answer) and kept serving the
/// row it had first read, a changed password included.
/// </summary>
public class AccountRepository : IAccountRepository
{
    private readonly DbContextOptions<AuthContext> _options;

    public AccountRepository(DbContextOptions<AuthContext> options)
    {
        _options = options;
    }

    public async Task<AccountEntity> GetByUsernameAsync(string username)
    {
        await using var context = new AuthContext(_options);
        return await context.Accounts.AsNoTracking().FirstOrDefaultAsync(a => a.Username == username);
    }

    public async Task<AccountEntity> AddAsync(AccountEntity account)
    {
        await using var context = new AuthContext(_options);
        context.Accounts.Add(account);
        await context.SaveChangesAsync();
        return account;
    }

    public async Task SetPasswordHashAsync(int accountId, string known, string hash)
    {
        await using var context = new AuthContext(_options);
        var account = await context.Accounts.FirstOrDefaultAsync(a => a.Id == accountId && a.PasswordHash == known);
        if (account is null) return;
        account.PasswordHash = hash;
        await context.SaveChangesAsync();
    }

    public void EnsureCreated()
    {
        using var context = new AuthContext(_options);
        if (context.Database.IsRelational()) context.Database.Migrate();
        else context.Database.EnsureCreated();
    }
}
