using System;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;

namespace Navislamia.Game.Network;

/// <summary>
/// The connections that have not logged in yet: so many per address at once, each for a limited time. Such a connection costs
/// its buffers and its loops, and nothing else used to close one that said nothing.
/// </summary>
/// <param name="maxPerAddress">0 for no limit. This machine is never limited: the tests and the load test play from it.</param>
/// <param name="loginDelay">How long a connection may stay without logging in; zero for no limit.</param>
public sealed class ConnectionGuard(int maxPerAddress, TimeSpan loginDelay)
{
    private readonly Lock _lock = new();
    private readonly Dictionary<IPAddress, int> _waiting = new();

    /// <summary>
    /// The ticket of a new connection, to dispose when it logs in or leaves; null when its address holds too many already.
    /// <paramref name="expired"/> runs once if neither happened in time.
    /// </summary>
    public Ticket Enter(IPAddress address, Action expired)
    {
        address = Normalize(address);
        if (maxPerAddress > 0 && !IPAddress.IsLoopback(address))
        {
            lock (_lock)
            {
                var waiting = _waiting.GetValueOrDefault(address);
                if (waiting >= maxPerAddress) return null;
                _waiting[address] = waiting + 1;
            }
        }
        else address = null;

        return new Ticket(this, address, loginDelay, expired);
    }

    /// <summary>An IPv4 peer of a listener bound to IPv6 is the same peer.</summary>
    public static IPAddress Normalize(IPAddress address) =>
        address is null ? IPAddress.None : address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    private void Leave(IPAddress address)
    {
        if (address is null) return;
        lock (_lock)
        {
            if (_waiting.GetValueOrDefault(address) is var waiting and > 1) _waiting[address] = waiting - 1;
            else _waiting.Remove(address);
        }
    }

    public sealed class Ticket : IDisposable
    {
        private readonly ConnectionGuard _guard;
        private readonly IPAddress _address;
        private readonly CancellationTokenSource _login = new();
        private int _left;

        internal Ticket(ConnectionGuard guard, IPAddress address, TimeSpan delay, Action expired)
        {
            _guard = guard;
            _address = address;
            if (delay > TimeSpan.Zero) _ = ExpireAsync(delay, expired);
        }

        private async Task ExpireAsync(TimeSpan delay, Action expired)
        {
            await Task.Delay(delay, _login.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (Volatile.Read(ref _left) == 0) expired();
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _left, 1) != 0) return;
            _login.Cancel();
            _guard.Leave(_address);
        }
    }
}
