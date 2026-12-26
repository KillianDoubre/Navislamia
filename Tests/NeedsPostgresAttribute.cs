using System;
using System.Threading.Tasks;
using NUnit.Framework.Interfaces;
using NUnit.Framework.Internal;
using Npgsql;

namespace Tests;

/// <summary>
/// A test that runs on a real PostgreSQL: what a provider refuses, a migration and a transaction are seen nowhere else. It
/// needs <see cref="TestPostgres.Variable"/>, the connection string of a disposable server, as in the CI; without it, it
/// is skipped.
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class)]
public sealed class NeedsPostgresAttribute : NUnitAttribute, IApplyToTest
{
    public void ApplyToTest(Test test)
    {
        if (!string.IsNullOrEmpty(TestPostgres.Configured) || test.RunState == RunState.NotRunnable) return;
        test.RunState = RunState.Ignored;
        test.Properties.Set(PropertyNames.SkipReason, $"{TestPostgres.Variable} names no disposable PostgreSQL server");
    }
}

/// <summary>A database of the test's own on that server, dropped with it.</summary>
public sealed class TestPostgres : IAsyncDisposable
{
    public const string Variable = "NAVIS_POSTGRES_TEST_CONNECTION";

    private readonly string _name;

    private TestPostgres(string name) => _name = name;

    public static string Configured => Environment.GetEnvironmentVariable(Variable);

    public string ConnectionString => On(_name);

    private static string On(string database) =>
        new NpgsqlConnectionStringBuilder(Configured) { Database = database, Pooling = false }.ConnectionString;

    /// <param name="create">False when the test makes the database itself.</param>
    public static async Task<TestPostgres> CreateAsync(bool create = true)
    {
        var database = new TestPostgres("navis_test_" + Guid.NewGuid().ToString("N"));
        if (create) await AdministerAsync($"CREATE DATABASE {database._name}");
        return database;
    }

    public async ValueTask DisposeAsync() => await AdministerAsync($"DROP DATABASE IF EXISTS {_name} WITH (FORCE)");

    private static async Task AdministerAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(On("postgres"));
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
