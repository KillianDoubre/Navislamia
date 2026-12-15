using System;

namespace Navislamia.Game.DataAccess.Entities.Auth;

public class AccountEntity
{
    public int Id { get; set; }

    public string Username { get; set; }

    public string PasswordHash { get; set; }

    // Dedicated column: never replace the login password. Official AuroraServer.cpp:1268-1297
    // hashes salt + security code; DB_Commands.cpp:140-164 delegates verification to auth.
    public byte[] SecurityNoHash { get; set; }

    public DateTime CreatedOn { get; set; } = DateTime.UtcNow;

    public int LastServerIdx { get; set; }
}
