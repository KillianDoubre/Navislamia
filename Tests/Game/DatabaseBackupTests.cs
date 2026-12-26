using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Navislamia.Configuration.Options;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Maintenance;

namespace Tests.Game;

/// <summary>The backups of the databases: what is run, what is left on the disk, and when.</summary>
[TestFixture]
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public sealed class DatabaseBackupTests : IDisposable
{
    private const string Secret = "not-in-the-arguments";
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "navislamia-backup-" + Guid.NewGuid().ToString("N"));
    private readonly BackupOptions _options;
    private readonly Tools _tools = new();
    private readonly DatabaseBackupService _service;

    public DatabaseBackupTests()
    {
        _options = new BackupOptions { Directory = _folder };
        var monitor = A.Fake<IOptionsMonitor<BackupOptions>>();
        A.CallTo(() => monitor.CurrentValue).Returns(_options);
        _service = new DatabaseBackupService(new PlayerVisibilityService(NullLogger<PlayerVisibilityService>.Instance),
            Options.Create(new DatabaseOptions { DataSource = "db", Port = 5433, User = "game", Password = Secret }), monitor, _tools,
            NullLogger<DatabaseBackupService>.Instance);
    }

    public void Dispose()
    {
        if (Directory.Exists(_folder)) Directory.Delete(_folder, true);
    }

    /// <summary><c>pg_dump</c> writes a file; <c>pg_restore</c> reads it.</summary>
    private sealed class Tools : IPostgresTools
    {
        public readonly List<(string Path, string[] Arguments, string Password)> Runs = new();
        public Func<string, string[], int> Exit = (_, _) => 0;
        public string Missing = "";
        public Task Gate = Task.CompletedTask;

        public string Find(string configuredBin, string name) => name == Missing ? null! : name;

        public async Task<ToolResult> RunAsync(string path, IReadOnlyList<string> arguments, string password, CancellationToken cancellation)
        {
            Runs.Add((path, arguments.ToArray(), password));
            if (path == "pg_dump") await File.WriteAllTextAsync(arguments[Array.IndexOf(arguments.ToArray(), "--file") + 1], "archive", cancellation);
            await Gate.WaitAsync(cancellation);
            return new ToolResult(Exit(path, arguments.ToArray()), "why");
        }
    }

    private string[] Files() => Directory.GetFiles(_folder).Select(f => Path.GetFileName(f)).Where(f => f != DatabaseBackupService.LockFile).ToArray();

    private string Archive(string database, DateTime made)
    {
        Directory.CreateDirectory(_folder);
        var path = Path.Combine(_folder, $"{database}-{made:yyyyMMdd'T'HHmmssfff'Z'}.dump");
        File.WriteAllText(path, "old");
        File.WriteAllText(path + ".sha256", "old");
        return Path.GetFileName(path);
    }

    [Test]
    public async Task Each_database_gets_a_checked_archive_and_its_checksum()
    {
        var result = await _service.RunAsync();

        result.Succeeded.Should().BeTrue(result.Message);
        result.Message.Should().StartWith("Backup done: Arcadia, Telecaster, auth, ");
        Files().Should().HaveCount(6).And.NotContain(f => f.EndsWith(".partial"));
        _tools.Runs.Select(r => r.Path).Should().Equal("pg_dump", "pg_restore", "pg_dump", "pg_restore", "pg_dump", "pg_restore");
        _tools.Runs.Should().OnlyContain(r => r.Password == Secret && !r.Arguments.Any(a => a.Contains(Secret)));
        _tools.Runs[0].Arguments.Should().ContainInOrder("--host", "db", "--port", "5433", "--username", "game", "--format=custom");
        var archive = Directory.GetFiles(_folder, "Telecaster-*.dump").Single();
        // The format of sha256sum.
        (await File.ReadAllTextAsync(archive + ".sha256")).Should()
            .Be($"{Convert.ToHexString(SHA256.HashData("archive"u8))}  {Path.GetFileName(archive)}\r\n");
    }

    [Test]
    public async Task Old_archives_go_after_a_success_and_nothing_else_does()
    {
        var old = Archive("Telecaster", DateTime.UtcNow.AddDays(-15));
        var recent = Archive("Telecaster", DateTime.UtcNow.AddDays(-13));
        var foreign = Archive("Other", DateTime.UtcNow.AddDays(-400));
        File.WriteAllText(Path.Combine(_folder, "Telecaster-before-the-move.dump"), "kept by hand");

        (await _service.RunAsync()).Succeeded.Should().BeTrue();

        Files().Should().NotContain(new[] { old, old + ".sha256" });
        Files().Should().Contain(new[] { recent, foreign, "Telecaster-before-the-move.dump" });
    }

    [TestCase("pg_dump")]
    [TestCase("pg_restore")]
    public async Task A_failure_keeps_the_old_archives_and_leaves_no_half_written_one(string failing)
    {
        var old = Archive("Telecaster", DateTime.UtcNow.AddDays(-15));
        _tools.Exit = (path, arguments) => path == failing && arguments.Any(a => a.Contains("auth")) ? 1 : 0;

        var result = await _service.RunAsync();

        result.Succeeded.Should().BeFalse();
        result.Message.Should().StartWith("Backup failed: ").And.Contain("auth").And.Contain("why").And.NotContain(Secret);
        Files().Should().Contain(old).And.NotContain(f => f.StartsWith("auth"));
    }

    [Test]
    public async Task Without_the_postgresql_programs_it_says_what_to_set()
    {
        _tools.Missing = "pg_dump";
        (await _service.RunAsync()).Message.Should().Be("Backup failed: pg_dump was not found, set Backup:PostgresBin.");
        _tools.Runs.Should().BeEmpty();
    }

    [Test]
    public async Task Two_backups_never_run_together()
    {
        var gate = new TaskCompletionSource();
        _tools.Gate = gate.Task;
        var first = _service.RunAsync();
        (await _service.RunAsync()).Message.Should().Be("A backup is already running.");
        gate.SetResult();
        (await first).Succeeded.Should().BeTrue();

        // The script of the scheduled task holds the same file.
        await using (new FileStream(Path.Combine(_folder, DatabaseBackupService.LockFile), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            (await _service.RunAsync()).Message.Should().Contain("another backup");
        (await _service.RunAsync()).Succeeded.Should().BeTrue();
    }

    [Test]
    public async Task Stopping_the_server_ends_the_backup_and_removes_what_it_was_writing()
    {
        _tools.Gate = new TaskCompletionSource().Task;
        var running = _service.RunAsync();

        await _service.StopAsync();

        await FluentActions.Awaiting(() => running).Should().ThrowAsync<OperationCanceledException>();
        Files().Should().BeEmpty();
    }

    [Test]
    public async Task The_automatic_backup_counts_from_the_last_archive_whoever_made_it()
    {
        var now = DateTime.UtcNow;
        foreach (var database in new[] { "Arcadia", "Telecaster", "auth" }) Archive(database, now.AddHours(-5));

        await _service.Tick(now);
        _tools.Runs.Should().BeEmpty("the interval is six hours");

        await _service.Tick(now.AddHours(2));
        _tools.Runs.Should().HaveCount(6);
    }

    [Test]
    public async Task The_automatic_backup_can_be_off_and_waits_an_hour_after_a_failure()
    {
        var now = DateTime.UtcNow;
        _options.IntervalHours = 0;
        await _service.Tick(now);
        _tools.Runs.Should().BeEmpty();

        _options.IntervalHours = 6;
        _tools.Exit = (_, _) => 1;
        await _service.Tick(now);
        await _service.Tick(now.AddMinutes(59));
        _tools.Runs.Should().HaveCount(1);
        await _service.Tick(now.AddMinutes(61));
        _tools.Runs.Should().HaveCount(2);
    }

    [Test]
    public void A_database_never_saved_makes_the_backup_due()
    {
        var now = DateTime.UtcNow;
        Archive("Arcadia", now);
        DatabaseBackupService.LastBackup(_folder, new[] { "Arcadia" }).Should().BeCloseTo(now, TimeSpan.FromMilliseconds(2));
        DatabaseBackupService.LastBackup(_folder, new[] { "Arcadia", "auth" }).Should().BeNull();
        DatabaseBackupService.IsDue(null, now, 6).Should().BeTrue();
        DatabaseBackupService.StampOf("Arcadia-.dump", new[] { "Arcadia" }).Should().BeNull();
        DatabaseBackupService.StampOf("Arcadia-20261224T003001683Z.dump", new[] { "Arcadia" })
            .Should().Be(new DateTime(2026, 12, 24, 0, 30, 1, 683, DateTimeKind.Utc));
    }

    [Test]
    public async Task The_real_runner_reports_the_exit_code_and_what_the_program_said()
    {
        var tools = new PostgresTools();
        tools.Find(_folder, "pg_dump").Should().BeNull();
        var (shell, flag) = OperatingSystem.IsWindows() ? ("cmd.exe", "/c") : ("/bin/sh", "-c");
        var variable = OperatingSystem.IsWindows() ? "%PGPASSWORD%" : "$PGPASSWORD";

        var result = await tools.RunAsync(shell, new[] { flag, $"echo {variable} 1>&2 && exit 3" }, "given", CancellationToken.None);

        result.ExitCode.Should().Be(3);
        result.Error.Should().Contain("given", "the password travels in the environment of the program alone");
        Environment.GetEnvironmentVariable("PGPASSWORD").Should().NotBe("given");
    }
}
