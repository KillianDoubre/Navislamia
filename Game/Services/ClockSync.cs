using System;
using System.Threading;

namespace Navislamia.Game.Services;

public enum ClockStep
{
    /// <summary>Not the echo that was awaited.</summary>
    Ignore,

    /// <summary>Another round: send a TIMESYNC (2) with the value.</summary>
    Again,

    /// <summary>The handshake is over: send SET_TIME (10) with the value.</summary>
    Settled
}

/// <summary>
/// The clock handshake with one client. What the 7.3 client does (<c>SFrame.exe</c> 0x649cb0 and 0x67dfe4): it answers a
/// TIMESYNC (2) with the very time it received, <b>and sets its own clock to it</b>; SET_TIME (10) then adds its gap to that
/// clock. Its clock is thus late by what the last TIMESYNC took to reach it, half the round trip, and that is the gap to send.
/// <para>The official <c>TimeSyncer</c> averages every round trip but the ones over two seconds. The first ones are long,
/// the client being on its loading screen, so this one goes on until a round trip is as short as the best seen, and
/// takes that last one: the earlier ones were overwritten by it.</para>
/// </summary>
public sealed class ClockSync
{
    public const int MinRounds = 4;
    public const int MaxRounds = 10;

    /// <summary>How much longer than the best a round trip may be and still end the handshake: two frames of the client.</summary>
    private const int Slack = 3;

    /// <summary>A client whose clock is further than this from the server's is given the time again.</summary>
    public const int DriftTolerance = 50;

    /// <summary>Never more than once a minute, whatever time the client claims.</summary>
    public const uint DriftInterval = 60 * ServerClock.TicksPerSecond;

    private readonly Lock _lock = new();
    private uint _sentAt;
    private uint _settledAt;
    private int _best;
    private bool _running;
    private bool _settled;

    public int Rounds { get; private set; }

    /// <summary>Starts over and returns the time to send.</summary>
    public uint Begin(uint now)
    {
        lock (_lock)
        {
            _running = true;
            _best = int.MaxValue;
            Rounds = 0;
            return _sentAt = now;
        }
    }

    public ClockStep Echo(uint echoed, uint now, out uint value)
    {
        lock (_lock)
        {
            value = 0;
            if (!_running || echoed != _sentAt) return ClockStep.Ignore;

            var roundTrip = unchecked((int)(now - _sentAt));
            _best = Math.Min(_best, roundTrip);
            Rounds++;
            if (Rounds < MinRounds || (Rounds < MaxRounds && roundTrip > _best + Slack))
            {
                value = _sentAt = now;
                return ClockStep.Again;
            }

            _running = false;
            _settled = true;
            _settledAt = now;
            value = (uint)(roundTrip / 2);
            return ClockStep.Settled;
        }
    }

    /// <summary>
    /// Whether the time a client writes in a move says its clock has left the server's: two machines drift apart by a few
    /// seconds a day, which a session of that length would show.
    /// </summary>
    public bool HasDrifted(uint clientTime, uint now)
    {
        lock (_lock)
        {
            return _settled && !_running && unchecked(now - _settledAt) >= DriftInterval
                   && Math.Abs((long)unchecked((int)(clientTime - now))) > DriftTolerance;
        }
    }
}
