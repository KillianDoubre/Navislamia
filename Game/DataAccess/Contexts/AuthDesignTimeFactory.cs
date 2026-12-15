using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Navislamia.Game.DataAccess.Contexts;

public sealed class AuthDesignTimeFactory : IDesignTimeDbContextFactory<AuthContext>
{
    public AuthContext CreateDbContext(string[] args) => new(new DbContextOptionsBuilder<AuthContext>()
        .UseNpgsql("Host=localhost;Database=auth;Username=postgres").Options);
}
