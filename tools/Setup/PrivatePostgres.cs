using System.Security.Cryptography;

namespace Navislamia.Setup;

/// <summary>
/// A PostgreSQL of the emulator's own, in <c>.runtime</c>: it answers this machine only, and the start scripts start and
/// stop it with the servers.
/// </summary>
public sealed class PrivatePostgres(Repository repository)
{
    private const string User = "postgres";

    private string Data => Path.Combine(repository.Runtime, "pgdata");

    private string Log => Path.Combine(repository.Logs, "postgres.log");

    public bool Exists => File.Exists(Path.Combine(Data, "PG_VERSION"));

    /// <summary>Creates the instance, stopped; its password is generated and only written in the server settings.</summary>
    public async Task<PostgresServer> CreateAsync(int? wantedPort, CancellationToken cancellation)
    {
        if (!OperatingSystem.IsWindows() && Environment.UserName == "root")
            throw new SetupException("PostgreSQL refuses to run as root. Run the setup as a normal user, or use --pg-host.");
        if (Exists)
            throw new SetupException($"{Data} already holds databases, but the settings do not lead to them. Restore " +
                                     "DevConsole/appsettings.json, or move that folder away to start from nothing.");

        var tools = await PostgresTools.InstallAsync(repository, cancellation);
        var port = wantedPort ?? Enumerable.Range(5432, 100).First(PostgresServer.IsFree);
        if (!PostgresServer.IsFree(port)) throw new SetupException($"Port {port} is already taken.");

        Ui.Step($"Creating the database server on port {port}");
        var password = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(24));
        var partial = Data + ".partial";
        if (Directory.Exists(partial)) Directory.Delete(partial, recursive: true);
        var passwordFile = Path.Combine(repository.Runtime, Path.GetRandomFileName());
        try
        {
            Private.WriteAllText(passwordFile, password);
            await Shell.RunAsync(tools.Program("initdb"),
                ["-D", partial, "-U", User, "-A", "scram-sha-256", "--pwfile", passwordFile, "-E", "UTF8", "--locale=C"], cancellation);
        }
        finally
        {
            File.Delete(passwordFile);
        }

        await File.AppendAllTextAsync(Path.Combine(partial, "postgresql.conf"),
            $"""

             # Navislamia setup
             listen_addresses = '127.0.0.1'
             port = {port}
             unix_socket_directories = ''

             """, cancellation);
        Directory.Move(partial, Data);
        return new PostgresServer("127.0.0.1", port, User, password);
    }

    /// <summary>Starts it when the settings lead to it and nobody answers there; whether it did.</summary>
    public async Task<bool> StartIfNeededAsync(PostgresServer server, CancellationToken cancellation)
    {
        if (!Exists || server.Host is not ("127.0.0.1" or "localhost") || PostgresServer.Listens(server.Port)) return false;
        await StartAsync(cancellation);
        return true;
    }

    public async Task StartAsync(CancellationToken cancellation)
    {
        var tools = await PostgresTools.InstallAsync(repository, cancellation);
        Directory.CreateDirectory(repository.Logs);
        var code = await Shell.LaunchAsync(tools.Program("pg_ctl"),
            ["start", "-D", Data, "-l", Log, "-w", "-t", "60", "-s"], cancellation);
        if (code != 0) throw new SetupException($"The database server did not start, see {Log}.");
    }

    public Task StopAsync() => Shell.LaunchAsync(
        Path.Combine(PostgresTools.PrivateBin(repository), OperatingSystem.IsWindows() ? "pg_ctl.exe" : "pg_ctl"),
        ["stop", "-D", Data, "-m", "fast", "-w", "-t", "60", "-s"], CancellationToken.None);
}
