using System;
using System.Threading;
using Navislamia.Game;
using System.Threading.Tasks;
using DevConsole.Exceptions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;
using Navislamia.Configuration.Options;
using Navislamia.Game.Services;
using Navislamia.Game.Services.AntiBot;
using Navislamia.Game.Services.Maintenance;
using Navislamia.Game.Services.WorldEvents;

namespace DevConsole;

public class Application : IHostedService
{
    private readonly IGameModule _gameModule;
    private readonly NetworkOptions _networkOptions;
    private readonly PlayerRegenerationService _regeneration;
    private readonly PeriodicSaveService _periodicSave;
    private readonly ItemExpiryService _itemExpiry;
    private readonly DatabaseBackupService _backup;
    private readonly WorldEventService _worldEvents;
    private readonly BotJailService _jail;

    private readonly ILogger<Application> _logger;

    public Application(IGameModule gameModule,
        IOptions<NetworkOptions> networkOptions, ILogger<Application> logger,
        PlayerRegenerationService regeneration, PeriodicSaveService periodicSave, ItemExpiryService itemExpiry,
        DatabaseBackupService backup, WorldEventService worldEvents, BotJailService jail)
    {
        _gameModule = gameModule;
        _networkOptions = networkOptions.Value;
        _regeneration = regeneration;
        _periodicSave = periodicSave;
        _itemExpiry = itemExpiry;
        _backup = backup;
        _worldEvents = worldEvents;
        _jail = jail;

        _logger = logger;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var ip = _networkOptions.Game.Ip;
        var port = _networkOptions.Game.Port;
        var backlog = _networkOptions.Backlog;

        try
        {
            if (string.IsNullOrWhiteSpace(ip))
            {
                throw new InvalidConfigurationException("IP and/or Port is either invalid or missing");
            }

            await _gameModule.StartAsync(cancellationToken);
            _regeneration.Start();
            _periodicSave.Start();
            _itemExpiry.Start();
            _backup.Start();
            _worldEvents.Start();
            _jail.Start();
            _logger.LogInformation("Press {combination} to stop", "CTRL + C");
        }
        catch (Exception e)
        {
            // The process ends with an error: a server nobody can enter must be seen, and started again.
            _logger.LogCritical(e, "Failed to start the game service!");
            await StopAsync(cancellationToken);
            throw;
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogWarning("Stopping Navislamia");

        // The players first, while everything they are saved with still runs.
        await _gameModule.StopAsync(ExitPatience);
        await PeriodicLoop.StopAllAsync(LoopPatience);
        _worldEvents.Stop();
        await _backup.StopAsync();
    }

    /// <summary>How long the players have to be saved, and the loops to end their pass, out of <see cref="ShutdownTimeout"/>.</summary>
    private static readonly TimeSpan ExitPatience = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan LoopPatience = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(60);
}
