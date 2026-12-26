using System.Net;
using Navislamia.Game.Network;

namespace Navislamia.AuthServer.Accounts;

/// <summary>
/// How many wrong passwords one address may give: past <paramref name="maxFailures"/> within <paramref name="window"/>, its
/// logins are refused without looking, until the window has passed. By address and not by account, or anybody could lock a
/// player out by failing in their name.
/// </summary>
/// <param name="maxFailures">0 for no limit.</param>
public sealed class LoginThrottle(int maxFailures, TimeSpan window, TimeProvider? time = null)
{
    private const int MaxAddresses = 10_000;
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Lock _lock = new();
    private readonly Dictionary<IPAddress, (int Failures, DateTimeOffset Since)> _failures = new();

    public bool Allows(IPAddress? address)
    {
        if (maxFailures <= 0 || address is null) return true;
        lock (_lock)
            return !_failures.TryGetValue(ConnectionGuard.Normalize(address), out var entry)
                || entry.Failures < maxFailures || _time.GetUtcNow() - entry.Since >= window;
    }

    public void Failed(IPAddress? address)
    {
        if (maxFailures <= 0 || address is null) return;
        address = ConnectionGuard.Normalize(address);
        var now = _time.GetUtcNow();
        lock (_lock)
        {
            if (_failures.Count >= MaxAddresses)
                foreach (var old in _failures.Where(f => now - f.Value.Since >= window).Select(f => f.Key).ToArray())
                    _failures.Remove(old);
            _failures[address] = _failures.TryGetValue(address, out var entry) && now - entry.Since < window
                ? (entry.Failures + 1, entry.Since) : (1, now);
        }
    }
}
