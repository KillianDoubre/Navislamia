using System;
using Microsoft.Extensions.Options;
using Navislamia.Configuration.Options;
using Navislamia.Game.Network.Clients;

namespace Navislamia.Game.Services;

/// <summary>
/// Who may leave the world at once (official <c>onRequestLogoutTimer</c> and <c>StructPlayer::CanLogoutNow</c>): a
/// player in PK mode, or a murderer outside a town, first waits <c>GameRules:LogoutDelaySeconds</c>. One whose
/// connection closes before stays in the world that long, so pulling the plug saves nobody from a fight.
/// </summary>
public interface ILogoutService
{
    /// <summary>25 and 26: the player asks to leave. 0 when it may, else the seconds to wait.</summary>
    int Request(ConnectionInfo info);

    /// <summary>Whether the player may leave now.</summary>
    bool CanLeave(ConnectionInfo info);

    /// <summary>How long a character whose connection just closed still stands in the world.</summary>
    TimeSpan Linger(ConnectionInfo info);
}

public static class LogoutRules
{
    /// <summary><c>GameRule::LOGOUT_AVAILABLE_DURATION</c>: how long the permission lasts once the wait is over.</summary>
    public const uint AllowedTicks = 1000;

    /// <summary><c>IsInTown</c>: a town (1) or the flea market (10).</summary>
    public static bool IsTown(short locationType) => locationType is 1 or 10;

    public static bool CanLeave(uint delayTicks, bool pkMode, bool inTown, decimal immoral, bool limitField,
        uint? requestedAt, uint now)
    {
        if (delayTicks == 0) return true;
        if (!pkMode && (inTown || (immoral < MoralityRules.BloodyLimit && !limitField))) return true;
        return requestedAt is { } asked && unchecked(now - asked) is var waited && waited >= delayTicks &&
               waited <= delayTicks + AllowedTicks;
    }
}

public sealed class LogoutService : ILogoutService
{
    private readonly IPkFieldService _fields;
    private readonly IOptionsMonitor<GameRuleOptions> _rules;

    public LogoutService(IPkFieldService fields, IOptionsMonitor<GameRuleOptions> rules)
    {
        _fields = fields;
        _rules = rules;
    }

    private int Delay => Math.Max(0, _rules.CurrentValue.LogoutDelaySeconds);

    public int Request(ConnectionInfo info)
    {
        // Before the question, as in the official: asking again starts the wait again.
        info.LogoutRequestedAt = ServerClock.Now;
        return CanLeave(info) ? 0 : Delay;
    }

    public bool CanLeave(ConnectionInfo info) =>
        // Nobody of this account is in the world yet.
        info.CharacterHandle == 0 ||
        LogoutRules.CanLeave((uint)Delay * ServerClock.TicksPerSecond, info.PkMode,
            LogoutRules.IsTown(_fields.LocationType(info)), info.ImmoralPoint, _rules.CurrentValue.LimitFieldLogout,
            info.LogoutRequestedAt, ServerClock.Now);

    public TimeSpan Linger(ConnectionInfo info) => CanLeave(info) ? TimeSpan.Zero : TimeSpan.FromSeconds(Delay);
}
