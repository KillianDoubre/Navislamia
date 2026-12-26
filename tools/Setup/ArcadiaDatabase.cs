namespace Navislamia.Setup;

/// <summary>The resource database, restored from the data pack. The other two are created by the servers' own migrations.</summary>
public sealed class ArcadiaDatabase(PostgresServer server, string name)
{
    private string Temporary => name + "_setup";

    /// <summary>
    /// Whether the resources are there. A database without a single item, which a server started too early leaves behind,
    /// does not count; one that is not an Arcadia at all is never touched.
    /// </summary>
    public async Task<bool> IsFilledAsync(CancellationToken cancellation)
    {
        if (!await server.HasDatabaseAsync(name, cancellation)) return false;
        if (await server.QueryAsync<bool>(name, """SELECT to_regclass('"ItemResources"') IS NOT NULL""", cancellation))
            return await server.QueryAsync<bool>(name, """SELECT EXISTS (SELECT FROM "ItemResources")""", cancellation);
        return await server.QueryAsync<bool>(name,
            "SELECT EXISTS (SELECT FROM information_schema.tables WHERE table_schema = 'public')", cancellation)
            ? throw new SetupException($"The database {name} of {server.Host}:{server.Port} is not the emulator's: rename it first.")
            : false;
    }

    /// <summary>Restores under another name, then renames: a cut restoration never looks like a finished one.</summary>
    public async Task RestoreAsync(PostgresTools tools, string dump, CancellationToken cancellation)
    {
        await server.ExecuteAsync($"DROP DATABASE IF EXISTS {Quoted(Temporary)}", cancellation);
        await server.ExecuteAsync($"CREATE DATABASE {Quoted(Temporary)} ENCODING 'UTF8' TEMPLATE template0", cancellation);
        await Shell.RunAsync(tools.Program("pg_restore"),
            [.. server.Arguments, "--no-owner", "--no-privileges", "--exit-on-error", "--jobs", "4", "--dbname", Temporary, dump],
            cancellation, server.Environment);
        if (!await server.QueryAsync<bool>(Temporary, """SELECT EXISTS (SELECT FROM "ItemResources")""", cancellation))
            throw new SetupException($"{dump} holds no item: it is not a dump of Arcadia.");

        await server.QueryAsync<int>(Temporary, "ANALYZE; SELECT 1", cancellation);
        // Only an Arcadia without items is still there (IsFilledAsync).
        await server.ExecuteAsync($"DROP DATABASE IF EXISTS {Quoted(name)}", cancellation);
        await server.ExecuteAsync($"ALTER DATABASE {Quoted(Temporary)} RENAME TO {Quoted(name)}", cancellation);
    }

    private static string Quoted(string identifier) => '"' + identifier.Replace("\"", "\"\"") + '"';
}
