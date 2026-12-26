using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Navislamia.Configuration.Options;
using Navislamia.Game.Services.Interfaces;

namespace Navislamia.Game.Services.Maintenance;

/// <summary>How a backup ended, in words for whoever asked for it.</summary>
public sealed record BackupResult(bool Succeeded, string Message);

public interface IDatabaseBackupService
{
    /// <summary>Saves the characters in the world, then the databases. One at a time; never throws but when cancelled.</summary>
    Task<BackupResult> RunAsync(CancellationToken cancellation = default);
}

/// <summary>
/// Backs up the databases every <see cref="BackupOptions.IntervalHours"/>, and on demand (<c>/backup</c>,
/// <c>--backup</c>). A lock in the folder keeps two of them from writing at once. An archive takes its final name only once
/// <c>pg_restore</c> has read its catalogue, and the old ones go only after every database has been saved.
/// </summary>
public sealed class DatabaseBackupService : IDatabaseBackupService
{
    public const string LockFile = ".navislamia-backup.lock";
    private const string StampFormat = "yyyyMMdd'T'HHmmssfff'Z'";
    private static readonly TimeSpan CheckInterval = TimeSpan.FromMinutes(1);
    /// <summary>After a failure the next automatic attempt waits, rather than failing again every minute.</summary>
    private static readonly TimeSpan RetryDelay = TimeSpan.FromHours(1);

    private readonly CancellationTokenSource _stopping = new();
    private PeriodicLoop _loop;
    private readonly SemaphoreSlim _one = new(1, 1);
    private readonly IPlayerVisibilityService _players;
    private readonly DatabaseOptions _database;
    private readonly IOptionsMonitor<BackupOptions> _options;
    private readonly IPostgresTools _tools;
    private readonly ILogger<DatabaseBackupService> _logger;
    private DateTime _notBefore = DateTime.MinValue;
    private Task _automatic = Task.CompletedTask;

    public DatabaseBackupService(IPlayerVisibilityService players, IOptions<DatabaseOptions> database,
        IOptionsMonitor<BackupOptions> options, IPostgresTools tools,
        ILogger<DatabaseBackupService> logger)
    {
        _players = players;
        _database = database.Value;
        _options = options;
        _tools = tools;
        _logger = logger;
    }

    public void Start() => _loop = PeriodicLoop.Start("backup", CheckInterval, () => { _ = Tick(DateTime.UtcNow); });

    /// <summary>Stops the loop and the backup it was making: its unfinished archive is removed.</summary>
    public async Task StopAsync()
    {
        _loop?.Dispose();
        await _stopping.CancelAsync();
        if (await _one.WaitAsync(TimeSpan.FromSeconds(10))) _one.Release();
    }

    /// <summary>Starts a backup when one is due, and does not wait for it.</summary>
    public Task Tick(DateTime now)
    {
        try
        {
            if (!_automatic.IsCompleted || now < _notBefore) return _automatic;
            var options = _options.CurrentValue;
            if (options.IntervalHours <= 0) return Task.CompletedTask;
            if (!IsDue(LastBackup(Folder(options), Databases(options)), now, options.IntervalHours)) return Task.CompletedTask;
            return _automatic = AutomaticAsync(now);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(exception, "The backup folder cannot be read");
            _notBefore = now + RetryDelay;
            return Task.CompletedTask;
        }
    }

    private async Task AutomaticAsync(DateTime now)
    {
        var result = await RunAsync(_stopping.Token);
        if (!result.Succeeded) _notBefore = now + RetryDelay;
    }

    public async Task<BackupResult> RunAsync(CancellationToken cancellation = default)
    {
        if (!_one.Wait(0, CancellationToken.None)) return new BackupResult(false, "A backup is already running.");
        try
        {
            using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellation, _stopping.Token);
            var watch = Stopwatch.StartNew();
            await SaveCharactersAsync(either.Token);
            var options = _options.CurrentValue;
            var size = await DumpAsync(options, either.Token);
            var message = string.Create(CultureInfo.InvariantCulture,
                $"Backup done: {string.Join(", ", Databases(options))}, {size / 1048576.0:0.0} MB in {watch.Elapsed.TotalSeconds:0.0} s.");
            _logger.LogInformation("{Message}", message);
            return new BackupResult(true, message);
        }
        catch (BackupException exception)
        {
            _logger.LogError("Backup failed: {Reason}", exception.Message);
            return new BackupResult(false, "Backup failed: " + exception.Message);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            _logger.LogError(exception, "Backup failed");
            return new BackupResult(false, "Backup failed, see the server log.");
        }
        finally
        {
            _one.Release();
        }
    }

    /// <summary>What the players did since their last save goes in the archive too.</summary>
    private Task SaveCharactersAsync(CancellationToken cancellation) => Parallel.ForEachAsync(
        _players.Registry.Clients.ToArray(), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = cancellation },
        async (client, _) =>
        {
            try
            {
                await client.SavePeriodicallyAsync();
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Save of {Character} before the backup failed", client.ConnectionInfo.CharacterName);
            }
        });

    private async Task<long> DumpAsync(BackupOptions options, CancellationToken cancellation)
    {
        var dump = Tool(options, "pg_dump");
        var restore = Tool(options, "pg_restore");
        var folder = Folder(options);
        Directory.CreateDirectory(folder);
        using var only = Lock(folder);

        var databases = Databases(options);
        var stamp = DateTime.UtcNow.ToString(StampFormat, CultureInfo.InvariantCulture);
        long size = 0;
        foreach (var database in databases)
        {
            var archive = Path.Combine(folder, $"{database}-{stamp}.dump");
            var partial = archive + ".partial";
            try
            {
                await RunToolAsync(dump, $"pg_dump could not save {database}", cancellation, "--host", _database.DataSource,
                    "--port", _database.Port.ToString(CultureInfo.InvariantCulture), "--username", _database.User,
                    "--no-password", "--format=custom", "--file", partial, database);
                await RunToolAsync(restore, $"the archive of {database} cannot be read", cancellation, "--list", partial);
                size += new FileInfo(partial).Length;
                File.Move(partial, archive);
            }
            finally
            {
                File.Delete(partial);
            }

            await using var stream = File.OpenRead(archive);
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellation));
            await File.WriteAllTextAsync(archive + ".sha256", $"{hash}  {Path.GetFileName(archive)}\r\n", cancellation);
        }

        if (options.RetentionDays > 0) Rotate(folder, databases, DateTime.UtcNow.AddDays(-options.RetentionDays));
        return size;
    }

    private string Tool(BackupOptions options, string name) => _tools.Find(options.PostgresBin, name)
        ?? throw new BackupException($"{name} was not found, set Backup:PostgresBin.");

    private async Task RunToolAsync(string path, string failure, CancellationToken cancellation, params string[] arguments)
    {
        var result = await _tools.RunAsync(path, arguments, _database.Password, cancellation);
        if (result.ExitCode != 0) throw new BackupException($"{failure} (exit {result.ExitCode}). {result.Error}".TrimEnd());
    }

    private static FileStream Lock(string folder)
    {
        try
        {
            return new FileStream(Path.Combine(folder, LockFile), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            throw new BackupException("another backup is writing in this folder.");
        }
    }

    private void Rotate(string folder, IReadOnlyList<string> databases, DateTime before)
    {
        foreach (var file in Directory.GetFiles(folder, "*.dump"))
        {
            if (StampOf(Path.GetFileName(file), databases) is not { } made || made >= before) continue;
            File.Delete(file);
            File.Delete(file + ".sha256");
            _logger.LogInformation("Removed the old backup {Archive}", Path.GetFileName(file));
        }
    }

    private static string Folder(BackupOptions options) =>
        Path.GetFullPath(string.IsNullOrWhiteSpace(options.Directory) ? "backups" : options.Directory);

    private string[] Databases(BackupOptions options) => new[] { _database.ArcadiaCatalog, _database.TelecasterCatalog, options.AuthCatalog }
        .Where(name => !string.IsNullOrWhiteSpace(name)).Distinct().ToArray();

    /// <summary>When every database was last saved; null when one of them never was.</summary>
    public static DateTime? LastBackup(string folder, IReadOnlyList<string> databases)
    {
        if (!Directory.Exists(folder)) return null;
        var names = Directory.GetFiles(folder, "*.dump").Select(Path.GetFileName).ToArray();
        DateTime? last = null;
        foreach (var database in databases)
        {
            var newest = names.Max(name => StampOf(name, new[] { database }));
            if (newest is null) return null;
            if (last is null || newest < last) last = newest;
        }

        return last;
    }

    public static bool IsDue(DateTime? last, DateTime now, double intervalHours) =>
        last is null || (now - last.Value).TotalHours >= intervalHours;

    /// <summary>The date in the name of an archive of these databases; null for any other file.</summary>
    public static DateTime? StampOf(string fileName, IReadOnlyList<string> databases)
    {
        foreach (var database in databases)
        {
            if (!fileName.StartsWith(database + "-", StringComparison.Ordinal) || !fileName.EndsWith(".dump", StringComparison.Ordinal))
                continue;
            if (DateTime.TryParseExact(fileName.AsSpan()[(database.Length + 1)..^".dump".Length], StampFormat, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var made))
                return made;
        }

        return null;
    }

    private sealed class BackupException(string message) : Exception(message);
}
