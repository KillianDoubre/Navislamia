using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace Navislamia.AuthServer.Sessions;

/// <param name="time">The clock of the tests.</param>
public sealed class OneTimeKeyStore(TimeProvider? time = null) : IOneTimeKeyStore
{
    /// <summary>The client gives its key to the game server as soon as it has it.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(2);

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    private readonly record struct Entry(long Key, int AccountId, int ServerIdx, DateTimeOffset Issued);

    private readonly ConcurrentDictionary<string, Entry> _keys = new();

    public long Issue(string username, int accountId, int serverIdx)
    {
        var key = BitConverter.ToInt64(RandomNumberGenerator.GetBytes(8));
        _keys[username] = new Entry(key, accountId, serverIdx, _time.GetUtcNow());
        return key;
    }

    public int? Verify(string username, long key, int serverIdx)
    {
        if (_keys.TryGetValue(username, out var entry) && entry.Key == key && entry.ServerIdx == serverIdx)
        {
            // Taken as it was read: two servers asking at once cannot both have it.
            return _keys.TryRemove(new KeyValuePair<string, Entry>(username, entry)) && _time.GetUtcNow() - entry.Issued <= Lifetime
                ? entry.AccountId : null;
        }

        return null;
    }
}
