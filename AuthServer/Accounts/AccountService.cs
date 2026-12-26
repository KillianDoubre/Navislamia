using System.Threading.Tasks;
using Navislamia.Game.DataAccess.Entities.Auth;
using Navislamia.Game.DataAccess.Repositories.Interfaces;

namespace Navislamia.AuthServer.Accounts;

public class AccountService : IAccountService
{
    /// <summary>A password costs one core about a tenth of a second: logins take half of them at most.</summary>
    private static readonly SemaphoreSlim Hashing = new(Math.Max(1, Environment.ProcessorCount / 2));

    /// <summary>Verified in place of an unknown account's, so that the answer does not come sooner for it.</summary>
    private static readonly Lazy<string> NobodyHash = new(() => PasswordHasher.Hash("nobody"));

    private readonly IAccountRepository _accounts;

    public AccountService(IAccountRepository accounts)
    {
        _accounts = accounts;
    }

    public async Task<AccountEntity?> ValidateCredentialsAsync(string username, string password)
    {
        var account = await _accounts.GetByUsernameAsync(username);
        await Hashing.WaitAsync();
        try
        {
            var valid = PasswordHasher.Verify(password, account?.PasswordHash ?? NobodyHash.Value);
            if (!valid || account is null)
            {
                // An old hash is verified sooner: the difference is spent too, or it would tell that the account exists.
                if (account is not null) PasswordHasher.SpendRest(password, account.PasswordHash);
                return null;
            }

            if (PasswordHasher.IsWeak(account.PasswordHash))
            {
                // Now or at another login: the player enters whatever becomes of it.
                try { await _accounts.SetPasswordHashAsync(account.Id, account.PasswordHash, PasswordHasher.Hash(password)); }
                catch (Exception exception) { Serilog.Log.Warning(exception, "The password hash of an account could not be renewed"); }
            }

            return account;
        }
        finally
        {
            Hashing.Release();
        }
    }

    public async Task<AccountEntity> CreateAccountAsync(string username, string password)
    {
        var account = new AccountEntity
        {
            Username = username,
            PasswordHash = PasswordHasher.Hash(password)
        };

        return await _accounts.AddAsync(account);
    }
}
