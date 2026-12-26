using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Dungeons;
using Navislamia.Game.Services.Guilds;

namespace DevConsole;

/// <summary>Turns the raids and the sieges over and empties the dungeons of those who may no longer stand there.</summary>
public sealed class DungeonMaintenanceService : IHostedService
{
    private const string Loop = "dungeons";

    private readonly IDungeonService _dungeons;
    private readonly IGuildService _guilds;

    public DungeonMaintenanceService(IDungeonService dungeons, IGuildService guilds)
    {
        _dungeons = dungeons;
        _guilds = guilds;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await PeriodicLoop.StepAsync(Loop, _guilds.TickAsync);
        PeriodicLoop.Start(Loop, TimeSpan.FromSeconds(5), async () =>
        {
            await PeriodicLoop.StepAsync(Loop, _guilds.TickAsync);
            await PeriodicLoop.StepAsync(Loop, _dungeons.SweepAsync);
        });
    }

    /// <summary>The loop ends with all the others, once the players are out (<see cref="Application.StopAsync"/>).</summary>
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
