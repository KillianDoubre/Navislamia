using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.Security;

namespace Navislamia.AuthServer.Accounts;

public interface ISecurityNoStore
{
    Task<bool> VerifyAsync(string account, ReadOnlyMemory<byte> code);
}

public sealed class SecurityNoStore : ISecurityNoStore
{
    private readonly DbContextOptions<AuthContext> _options;
    private readonly byte[] _salt;
    public SecurityNoStore(DbContextOptions<AuthContext> options, string salt = "2011")
    {
        _options = options;
        _salt = Encoding.UTF8.GetBytes(salt);
    }

    public async Task<bool> VerifyAsync(string account, ReadOnlyMemory<byte> code)
    {
        await using var db = new AuthContext(_options);
        var digest = await db.Accounts.AsNoTracking().Where(a => a.Username == account)
            .Select(a => a.SecurityNoHash).SingleOrDefaultAsync();
        return SecurityNoHasher.Verify(code.Span, _salt, digest);
    }

    // Provisioning is an explicit operator action, not a client-packet extension.
    public async Task<bool> SetAsync(string account, ReadOnlyMemory<byte> code)
    {
        if (!SecurityNoHasher.IsSixDigits(code.Span)) throw new ArgumentException("Expected six digits.");
        await using var db = new AuthContext(_options);
        var row = await db.Accounts.SingleOrDefaultAsync(a => a.Username == account);
        if (row is null) return false;
        row.SecurityNoHash = SecurityNoHasher.Hash(code.Span, _salt);
        await db.SaveChangesAsync();
        return true;
    }

    public async Task<bool> ClearAsync(string account)
    {
        await using var db = new AuthContext(_options);
        var row = await db.Accounts.SingleOrDefaultAsync(a => a.Username == account);
        if (row is null) return false;
        row.SecurityNoHash = null;
        await db.SaveChangesAsync();
        return true;
    }
}
