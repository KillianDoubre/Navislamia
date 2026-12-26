using System.Diagnostics;
using Npgsql;

namespace Navislamia.E2ETests.Infrastructure;

/// <summary>
/// A PostgreSQL instance of the suite's own, in <c>data/e2e/pg</c> on its own port: the developer's databases are never
/// opened. Arcadia (read-only resources) is restored once from the newest backup and kept between runs; Telecaster and
/// auth are dropped at each run and recreated by the servers' own migrations.
/// </summary>
internal sealed class PrivatePostgres : IAsyncDisposable
{
    public static readonly int Port = 55432 + GameWorld.PortOffset;

    private readonly string _bin;
    private readonly string _data;
    private Process? _process;

    private PrivatePostgres(string bin, string data)
    {
        _bin = bin;
        _data = data;
    }

    public static string ConnectionString(string database) => new NpgsqlConnectionStringBuilder
    {
        Host = "127.0.0.1", Port = Port, Username = "postgres", Database = database, MaxPoolSize = 20,
    }.ConnectionString;

    /// <summary>The PostgreSQL binaries: <c>E2E_PG_BIN</c>, else the newest installed version. Null without any.</summary>
    public static string? FindBinaries()
    {
        if (Environment.GetEnvironmentVariable("E2E_PG_BIN") is { Length: > 0 } configured) return configured;
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PostgreSQL");
        if (!Directory.Exists(root)) return null;
        return Directory.GetDirectories(root)
            .OrderByDescending(d => int.TryParse(Path.GetFileName(d), out var version) ? version : 0)
            .Select(d => Path.Combine(d, "bin"))
            .FirstOrDefault(d => File.Exists(Path.Combine(d, "initdb.exe")));
    }

    /// <summary>The Arcadia backup to restore: <c>E2E_ARCADIA_DUMP</c>, else the newest one of <c>..\backups</c>.</summary>
    public static string? FindArcadiaDump(string repository)
    {
        if (Environment.GetEnvironmentVariable("E2E_ARCADIA_DUMP") is { Length: > 0 } configured) return configured;
        var backups = Path.Combine(repository, "..", "backups");
        if (!Directory.Exists(backups)) return null;
        // DatabaseBackupService names them Arcadia-<UTC timestamp>Z.dump.
        return Directory.GetFiles(backups, "Arcadia-*Z.dump").OrderByDescending(Path.GetFileName).FirstOrDefault();
    }

    public static async Task<PrivatePostgres> StartAsync(string bin, string dump, string directory)
    {
        var postgres = new PrivatePostgres(bin, Path.Combine(directory, "pg"));
        if (!File.Exists(Path.Combine(postgres._data, "PG_VERSION")))
        {
            Run(Path.Combine(bin, "initdb.exe"), "-D", postgres._data, "-U", "postgres", "-A", "trust", "-E", "UTF8",
                "--locale=C", "--no-sync");
        }

        await postgres.LaunchAsync(directory);
        await postgres.RestoreArcadiaAsync(dump, Path.Combine(directory, "arcadia.txt"));
        await ExecuteAsync("postgres", """DROP DATABASE IF EXISTS "Telecaster" WITH (FORCE)""");
        await ExecuteAsync("postgres", "DROP DATABASE IF EXISTS auth WITH (FORCE)");
        return postgres;
    }

    public static async Task ExecuteAsync(string database, string sql)
    {
        await using var connection = new NpgsqlConnection(ConnectionString(database));
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private async Task LaunchAsync(string directory)
    {
        // An instance already running on this very folder (left up by hand to look into the databases) is reused.
        if (await DataDirectoryAsync() is { } running)
        {
            if (!SamePath(running, _data))
                throw new InvalidOperationException($"port {Port} is held by another PostgreSQL ({running})");
            return;
        }

        var info = new ProcessStartInfo(Path.Combine(_bin, "postgres.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
        };
        foreach (var argument in new[]
                 {
                     "-D", _data, "-p", Port.ToString(), "-c", "listen_addresses=127.0.0.1", "-c", "max_connections=200",
                     // Throwaway data: durability is traded for speed.
                     "-c", "fsync=off", "-c", "synchronous_commit=off", "-c", "full_page_writes=off",
                 })
        {
            info.ArgumentList.Add(argument);
        }

        _process = ChildProcesses.Start(info);
        var log = new StreamWriter(Path.Combine(directory, "postgres.log")) { AutoFlush = true };
        _process.ErrorDataReceived += (_, line) => { if (line.Data is not null) lock (log) log.WriteLine(line.Data); };
        _process.BeginErrorReadLine();

        var deadline = Stopwatch.StartNew();
        while (await DataDirectoryAsync() is null)
        {
            if (_process.HasExited || deadline.Elapsed > TimeSpan.FromSeconds(30))
                throw new InvalidOperationException($"PostgreSQL did not start, see {directory}\\postgres.log");
            await Task.Delay(100);
        }
    }

    private static async Task<string?> DataDirectoryAsync()
    {
        try
        {
            await using var connection = new NpgsqlConnection(ConnectionString("postgres") + ";Pooling=false;Timeout=2");
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("SHOW data_directory", connection);
            return (string?)await command.ExecuteScalarAsync();
        }
        catch (NpgsqlException)
        {
            return null;
        }
    }

    /// <summary>Restores Arcadia when the marker does not name <paramref name="dump"/>: once per backup.</summary>
    private async Task RestoreArcadiaAsync(string dump, string marker)
    {
        if (File.Exists(marker) && await File.ReadAllTextAsync(marker) == Path.GetFileName(dump)) return;
        File.Delete(marker);
        await ExecuteAsync("postgres", """DROP DATABASE IF EXISTS "Arcadia" WITH (FORCE)""");
        await ExecuteAsync("postgres", """CREATE DATABASE "Arcadia" """);
        Run(Path.Combine(_bin, "pg_restore.exe"), "-h", "127.0.0.1", "-p", Port.ToString(), "-U", "postgres",
            "--no-owner", "--no-privileges", "-j", "4", "-d", "Arcadia", dump);
        await File.WriteAllTextAsync(marker, Path.GetFileName(dump));
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    private static void Run(string file, params string[] arguments)
    {
        var info = new ProcessStartInfo(file) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = ChildProcesses.Start(info);
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEnd();
        process.WaitForExit();
        if (process.ExitCode != 0)
            throw new InvalidOperationException($"{Path.GetFileName(file)} failed ({process.ExitCode}): {error}{output.Result}");
    }

    public ValueTask DisposeAsync()
    {
        if (_process is null) return ValueTask.CompletedTask;
        NpgsqlConnection.ClearAllPools();
        try
        {
            Run(Path.Combine(_bin, "pg_ctl.exe"), "-D", _data, "-m", "fast", "-w", "-t", "20", "stop");
        }
        catch (InvalidOperationException)
        {
            _process.Kill(entireProcessTree: true);
        }

        _process.Dispose();
        return ValueTask.CompletedTask;
    }
}
