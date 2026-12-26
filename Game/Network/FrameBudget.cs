using System;

namespace Navislamia.Game.Network;

/// <summary>
/// How many frames one connection may send: <paramref name="perSecond"/> on average, with bursts of
/// <see cref="BurstSeconds"/> seconds' worth. A 7.3 client stays far below it (a few frames a second, some hundred at world
/// entry), while most requests cost a database round trip: without a limit one connection could queue them by the thousand.
/// The official server has no such limit. Used by the receiving thread of one connection alone.
/// </summary>
/// <param name="perSecond">0 for no limit.</param>
public sealed class FrameBudget(int perSecond)
{
    public const int BurstSeconds = 5;

    private double _tokens = (double)perSecond * BurstSeconds;
    private long _last = Environment.TickCount64;

    public bool TryTake() => TryTake(Environment.TickCount64);

    public bool TryTake(long now)
    {
        if (perSecond <= 0) return true;
        _tokens = Math.Min((double)perSecond * BurstSeconds, _tokens + Math.Max(0, now - _last) * perSecond / 1000d);
        _last = now;
        if (_tokens < 1) return false;
        _tokens--;
        return true;
    }
}
