using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Navislamia.Configuration.Options;
using Navislamia.Game.Services.Interfaces;

namespace Navislamia.Game.Services;

/// <summary>
/// Saves every character in the world once <c>GameRules:AutoSaveSeconds</c> have passed since its last save, the
/// official <c>StructPlayer::onProcess</c> rule (<c>m_nLastSaveTime + 30000 &lt; t</c> → <c>Save()</c>). Without it a
/// crash loses everything since the world entry. The clock of a character starts when the loop first sees it, so the
/// saves spread over the interval like the official ones, which start at each login (docs/database-maintenance.md).
/// </summary>
public sealed class PeriodicSaveService
{
    private readonly CancellationTokenSource _stopping = new();
    private readonly IPlayerVisibilityService _players;
    private readonly IOptionsMonitor<GameRuleOptions> _rules;
    private readonly ILogger<PeriodicSaveService> _logger;

    public PeriodicSaveService(IPlayerVisibilityService players, IOptionsMonitor<GameRuleOptions> rules,
        ILogger<PeriodicSaveService> logger)
    {
        _players = players;
        _rules = rules;
        _logger = logger;
    }

    public void Start() => _ = ExecuteAsync(_stopping.Token);

    public void Stop() => _stopping.Cancel();

    private async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                Tick(ServerClock.Now);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    public void Tick(uint now)
    {
        var interval = IntervalTicks(_rules.CurrentValue.AutoSaveSeconds);
        if (interval == 0) return;
        using var tick = Navislamia.Game.Network.ServerMetrics.Tick("autosave");
        foreach (var client in _players.Registry.Clients)
        {
            var info = client.ConnectionInfo;
            if (info.CharacterHandle == 0) continue;
            if (info.LastSaveTick == 0)
            {
                info.LastSaveTick = Math.Max(1u, now);
                continue;
            }

            if (!IsDue(info.LastSaveTick, now, interval)) continue;
            info.LastSaveTick = Math.Max(1u, now);
            _ = SaveAsync(client);
        }
    }

    private async Task SaveAsync(Network.Clients.GameClient client)
    {
        try
        {
            await client.SavePeriodicallyAsync();
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Periodic save of {Character} failed", client.ConnectionInfo.CharacterName);
        }
    }

    /// <summary>The interval in ar_time ticks; 0 when the periodic save is off.</summary>
    public static uint IntervalTicks(int seconds) => seconds <= 0 ? 0u : (uint)Math.Min(int.MaxValue, (long)seconds * ServerClock.TicksPerSecond);

    /// <summary><c>m_nLastSaveTime + interval &lt; t</c>, through the 32-bit tick wrap.</summary>
    public static bool IsDue(uint lastSave, uint now, uint interval) => unchecked((int)(now - lastSave)) > (int)interval;
}
