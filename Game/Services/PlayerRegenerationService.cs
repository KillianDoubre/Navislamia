using System;
using System.Threading;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Navislamia.Configuration.Options;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Interfaces;

namespace Navislamia.Game.Services;

/// <summary>
/// What a regeneration tick left of a sitting player, compared with what the next one finds: lower HP or MP (a hit, a
/// poison, a spell) or another place means the player was not resting. <paramref name="CalmTicks"/> counts the ticks since.
/// </summary>
public sealed record RestProgress(int Hp, int Mp, float X, float Y, int CalmTicks);

/// <summary>
/// The players' regeneration, <c>StructCreature::regenHPMP</c>: every 3 s, <c>(max × % / 100 + points) × 3 / 60</c>,
/// at least 1, twice as much when sitting. The 2012-11 server (the 7.3 era) sets both rest ratios to 2
/// (<c>CalculateStat</c> <c>0x140073de7</c>); the ×10 on HP of the 2015 source came later.
/// <para>
/// On top of it, <b>not official</b>: the rest of <see cref="GameRuleOptions.RestFullRecoverySeconds"/>.
/// </para>
/// </summary>
public sealed class PlayerRegenerationService
{
    private const int TickSeconds = 3;

    private readonly CancellationTokenSource _stopping = new();
    private readonly IPlayerVisibilityService _players;
    private readonly IStatService _stats;
    private readonly Party.IPartyService _parties;
    private readonly ILogger<PlayerRegenerationService> _logger;
    private readonly IOptionsMonitor<GameRuleOptions> _rules;
    private readonly Compete.ICompeteService _compete;
    private readonly Deathmatch.IDeathmatchService _deathmatch;

    public PlayerRegenerationService(IPlayerVisibilityService players, IStatService stats,
        ILogger<PlayerRegenerationService> logger, Party.IPartyService parties = null,
        IOptionsMonitor<GameRuleOptions> rules = null, Compete.ICompeteService compete = null,
        Deathmatch.IDeathmatchService deathmatch = null)
    {
        _rules = rules;
        _compete = compete;
        _deathmatch = deathmatch;
        _parties = parties;
        _players = players;
        _stats = stats;
        _logger = logger;
    }

    public void Start() => PeriodicLoop.Start("regeneration", TimeSpan.FromSeconds(TickSeconds), Tick);

    public void Tick()
    {
        var rules = _rules?.CurrentValue ?? new GameRuleOptions();
        foreach (var client in _players.Registry.Clients)
        {
            try
            {
                var info = client.ConnectionInfo;
                if (info.CharacterHandle == 0 || info.CharacterHp <= 0)
                {
                    info.Rest = null;
                    continue;
                }

                var total = _stats.Compute(info).Total;
                var maxHp = Math.Max(1, (int)total.MaxHp);
                var maxMp = Math.Max(0, (int)total.MaxMp);
                var sitFactor = info.IsSitting ? 2 : 1;
                var hpGain = Gain(maxHp, total.HpRegenPoint, total.HpRegenPercentage, sitFactor);
                var mpGain = Gain(maxMp, total.MpRegenPoint, total.MpRegenPercentage, sitFactor);

                var rest = NextRest(info);
                if (IsResting(client, rest, rules))
                {
                    hpGain = Math.Max(hpGain, RestGain(maxHp, rules.RestFullRecoverySeconds));
                    mpGain = Math.Max(mpGain, RestGain(maxMp, rules.RestFullRecoverySeconds));
                }

                // isHPRegenStopped / isMPRegenStopped: such a state stops everything, the rest included.
                if (total.HpRegenStop > 0) hpGain = 0;
                if (total.MpRegenStop > 0) mpGain = 0;

                // Killed since the look above: a regeneration raises nobody.
                var change = info.Vitals.Change((oldHp, oldMp) => oldHp <= 0 ? (oldHp, oldMp)
                    : (Math.Min(maxHp, oldHp + hpGain), Math.Min(maxMp, oldMp + mpGain)));
                var (hp, mp) = (change.Hp, change.Mp);
                if (change.Any)
                {
                    _players.SendToObservers(client,
                        GameStatPackets.BuildRegenHpMp(info.CharacterHandle, change.HpGain, change.MpGain, hp, mp),
                        includeSelf: true);
                    _parties?.OnVitalsChanged(client);
                }

                info.Rest = rest is null ? null : rest with { Hp = hp, Mp = mp };
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Player regeneration tick failed");
            }
        }
    }

    /// <summary>The rest at this tick: null standing, one more calm tick, or none when something disturbed it.</summary>
    private static RestProgress NextRest(ConnectionInfo info)
    {
        if (!info.IsSitting) return null;

        var (x, y) = info.PositionAt(ServerClock.Now);
        var calm = info.Rest is { } last && info.CharacterHp >= last.Hp && info.CharacterMp >= last.Mp
                   && x == last.X && y == last.Y;
        return new RestProgress(info.CharacterHp, info.CharacterMp, x, y, calm ? info.Rest.CalmTicks + 1 : 0);
    }

    /// <summary>Whether the comfort rate applies: long enough at rest, and neither in a duel nor in the deathmatch.</summary>
    private bool IsResting(GameClient client, RestProgress rest, GameRuleOptions rules) =>
        rest is not null && rules.RestFullRecoverySeconds > 0
        && rest.CalmTicks * TickSeconds >= rules.RestDelaySeconds
        && _compete?.IsCompeting(client) != true && _deathmatch?.IsInDeathmatch(client) != true;

    private static int RestGain(int maximum, int fullRecoverySeconds) =>
        (int)Math.Min(maximum, Math.Ceiling((double)maximum * TickSeconds / fullRecoverySeconds));

    public static int Gain(int maximum, float points, float percent, int sitFactor) =>
        Math.Max(1, (int)((maximum * percent / 100f + points) * 3f / 60f * sitFactor));
}
