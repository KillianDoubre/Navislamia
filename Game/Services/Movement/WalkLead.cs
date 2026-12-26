using System;

namespace Navislamia.Game.Services.Movement;

/// <summary>
/// How far ahead of the server's estimate a walker has claimed to be, forgotten over time. The official rule judges
/// each claim alone (<see cref="PlayerMoveRules.VisibleRange"/>) and then starts the walk from the claimed position:
/// one claim of 500 units after another ran at any speed. An honest client starts each walk within a few units of the
/// estimate, so its lead never builds up.
/// </summary>
public sealed class WalkLead
{
    /// <summary>The share of the walker's own speed at which the lead is forgotten: the most a cheater gains.</summary>
    public const float ForgottenShare = 1f / 3f;

    private float _lead;
    private uint _since;

    /// <summary>
    /// Adds the distance between the claimed position and the estimate; false when the claims made lately add up to
    /// more than one claim may (<see cref="PlayerMoveRules.VisibleRange"/>), and then nothing is added.
    /// </summary>
    public bool Take(float distance, byte speed, uint now)
    {
        var elapsed = Math.Max(0, unchecked((int)(now - _since)));
        _lead = Math.Max(0f, _lead - elapsed * (speed / 30f) * ForgottenShare);
        _since = now;
        if (!(_lead + distance <= PlayerMoveRules.VisibleRange)) return false;
        _lead += distance;
        return true;
    }
}
