using System.Net;
using System.Net.Sockets;
using Npgsql;

namespace Navislamia.Setup;

/// <summary>How to reach a PostgreSQL server.</summary>
public sealed record PostgresServer(string Host, int Port, string User, string Password)
{
    public string ConnectionString(string database) => new NpgsqlConnectionStringBuilder
    {
        Host = Host, Port = Port, Username = User, Password = Password, Database = database, Pooling = false, Timeout = 10,
        CommandTimeout = 600,
    }.ConnectionString;

    /// <summary>The arguments and the environment of PostgreSQL's own programs.</summary>
    public IEnumerable<string> Arguments => ["--host", Host, "--port", Port.ToString(), "--username", User, "--no-password"];

    public IReadOnlyDictionary<string, string> Environment => new Dictionary<string, string> { ["PGPASSWORD"] = Password };

    /// <summary>The major version of the server; why it cannot be used otherwise.</summary>
    public async Task<(int Major, string? Problem)> ProbeAsync(CancellationToken cancellation)
    {
        try
        {
            await using var connection = new NpgsqlConnection(ConnectionString("postgres"));
            await connection.OpenAsync(cancellation);
            var major = connection.PostgreSqlVersion.Major;
            if (major < PostgresTools.RequiredMajor)
                return (major, $"it is PostgreSQL {major}, the server needs {PostgresTools.RequiredMajor} or later");
            await using var command = new NpgsqlCommand(
                "SELECT rolcreatedb OR rolsuper FROM pg_roles WHERE rolname = current_user", connection);
            return (major, await command.ExecuteScalarAsync(cancellation) is true
                ? null
                : $"the user {User} is not allowed to create databases");
        }
        catch (Exception exception) when (exception is NpgsqlException or SocketException or TimeoutException)
        {
            return (0, exception.InnerException?.Message ?? exception.Message);
        }
    }

    public async Task<T> QueryAsync<T>(string database, string sql, CancellationToken cancellation, params object[] values)
    {
        await using var connection = new NpgsqlConnection(ConnectionString(database));
        await connection.OpenAsync(cancellation);
        await using var command = new NpgsqlCommand(sql, connection);
        foreach (var value in values) command.Parameters.Add(new NpgsqlParameter { Value = value });
        return (T)(await command.ExecuteScalarAsync(cancellation))!;
    }

    public async Task ExecuteAsync(string sql, CancellationToken cancellation)
    {
        await using var connection = new NpgsqlConnection(ConnectionString("postgres"));
        await connection.OpenAsync(cancellation);
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellation);
    }

    public Task<bool> HasDatabaseAsync(string name, CancellationToken cancellation) =>
        QueryAsync<bool>("postgres", "SELECT EXISTS (SELECT FROM pg_database WHERE datname = $1)", cancellation, name);

    public static bool Listens(int port, string host = "127.0.0.1")
    {
        using var client = new TcpClient();
        try
        {
            return client.ConnectAsync(IPAddress.Parse(host), port).Wait(TimeSpan.FromSeconds(2)) && client.Connected;
        }
        catch (AggregateException)
        {
            return false;
        }
    }

    /// <summary>
    /// Nobody holds the port, on this address or on all of them: Windows lets a second program listen on 127.0.0.1 when
    /// the first one took 0.0.0.0.
    /// </summary>
    public static bool IsFree(int port)
    {
        if (Listens(port)) return false;
        try
        {
            using var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }
}
