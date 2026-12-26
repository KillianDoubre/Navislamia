namespace Navislamia.AuthServer.Sessions;

public interface IOneTimeKeyStore
{
    long Issue(string username, int accountId, int serverIdx);

    /// <summary>The account the key was issued to, once, and only for the game server it chose; null otherwise.</summary>
    int? Verify(string username, long key, int serverIdx);
}
