using Navislamia.E2ETests.Infrastructure;
using System.Diagnostics;
using System.Net.Sockets;
using Microsoft.EntityFrameworkCore;
using Navislamia.Game.DataAccess.Contexts;

namespace Navislamia.E2ETests;

/// <summary>
/// The whole game, once per run: the private PostgreSQL, the real AuthServer and the real DevConsole as processes of
/// their own, on ports of their own, so the suite runs beside a developer's server. The scenarios reach it only through
/// the client's protocol (<see cref="Player"/>) and prepare characters in the database before they enter the world.
/// </summary>
[SetUpFixture]
public sealed class GameWorld
{
    /// <summary><c>E2E_PORT_OFFSET</c> moves every port, for two working trees that run the suite at the same time.</summary>
    internal static readonly int PortOffset = int.TryParse(Environment.GetEnvironmentVariable("E2E_PORT_OFFSET"), out var offset) ? offset : 0;

    public static readonly int AuthPort = 46010 + PortOffset;
    private static readonly int AuthGamePort = 46020 + PortOffset;
    internal static readonly int GamePort = 46150 + PortOffset;
    private static readonly int UploadPort = 46160 + PortOffset;
    // The game server reaches both partners through a line the tests hold.
    private static readonly int AuthLinePort = 46021 + PortOffset;
    private static readonly int UploadLinePort = 46161 + PortOffset;
    public static readonly int ShopPort = 46800 + PortOffset;

    private PrivatePostgres? _postgres;
    private static Process? _auth;
    private static Process? _game;

    public static ServerRelay AuthLine { get; private set; } = null!;
    public static ServerRelay UploadLine { get; private set; } = null!;

    public static string CipherKey { get; private set; } = "";

    /// <summary>Where the run leaves its logs: <c>data/e2e</c>.</summary>
    public static string Folder { get; private set; } = "";

    public static string ServerLog => Path.Combine(Folder, "game-server.log");

    /// <summary>The process ids of the two servers.</summary>
    public static int[] ServerIds => new[] { _game!.Id, _auth!.Id };

    public static bool ServerIsUp => _game is { HasExited: false };

    public static TelecasterContext Telecaster() => new(new DbContextOptionsBuilder<TelecasterContext>()
        .UseNpgsql(PrivatePostgres.ConnectionString("Telecaster")).Options);

    public static ArcadiaContext Arcadia() => new(new DbContextOptionsBuilder<ArcadiaContext>()
        .UseNpgsql(PrivatePostgres.ConnectionString("Arcadia")).Options);

    public static AuthContext Auth() => new(new DbContextOptionsBuilder<AuthContext>()
        .UseNpgsql(PrivatePostgres.ConnectionString("auth")).Options);

    [OneTimeSetUp]
    public async Task StartAsync()
    {
        var repository = Repository();
        var bin = PrivatePostgres.FindBinaries();
        var dump = PrivatePostgres.FindArcadiaDump(repository);
        if (bin is null || dump is null)
        {
            Assert.Ignore("The end-to-end suite needs the PostgreSQL binaries (E2E_PG_BIN) and an Arcadia backup " +
                          "(E2E_ARCADIA_DUMP or ..\\backups\\Arcadia-*Z.dump, made by DevConsole -- --backup).");
            return;
        }

        Folder = Path.Combine(repository, "data", "e2e");
        Directory.CreateDirectory(Folder);
        foreach (var file in new[] { "game-server.log", "auth-server.log", "game-server.out.log", "rate-events.json", "world-events.json" })
            File.Delete(Path.Combine(Folder, file));
        if (Directory.Exists(Path.Combine(Folder, "backups"))) Directory.Delete(Path.Combine(Folder, "backups"), true);

        _postgres = await PrivatePostgres.StartAsync(bin, dump, Folder);

        _auth = Launch("AuthServer", Path.Combine(OutputOf(repository, "AuthServer")), new()
        {
            ["Client__Port"] = AuthPort.ToString(),
            ["Auth__Port"] = AuthGamePort.ToString(),
            ["Upload__Port"] = UploadPort.ToString(),
            ["Database__Host"] = "127.0.0.1",
            ["Database__Port"] = PrivatePostgres.Port.ToString(),
            ["Database__User"] = "postgres",
            ["Database__Password"] = "",
            ["Database__Name"] = "auth",
        }, Path.Combine(Folder, "auth-server.log"));
        await WaitForPortAsync(_auth, AuthPort, TimeSpan.FromSeconds(60));
        await WaitForPortAsync(_auth, AuthGamePort, TimeSpan.FromSeconds(10));

        AuthLine = new ServerRelay(AuthLinePort, AuthGamePort);
        UploadLine = new ServerRelay(UploadLinePort, UploadPort);

        // The console sink is silenced: the file sink below is the run's log.
        _launchGame = arguments => Launch("DevConsole", Path.Combine(repository, "DevConsole"), new()
        {
            ["Database__DataSource"] = "127.0.0.1",
            ["Database__Port"] = PrivatePostgres.Port.ToString(),
            ["Database__User"] = "postgres",
            ["Database__Password"] = "",
            ["Database__ArcadiaCatalog"] = "Arcadia",
            ["Database__TelecasterCatalog"] = "Telecaster",
            ["Network__Auth__Ip"] = "127.0.0.1",
            ["Network__Auth__Port"] = AuthLinePort.ToString(),
            ["Network__Game__Ip"] = "127.0.0.1",
            ["Network__Game__Port"] = GamePort.ToString(),
            ["Network__Upload__Ip"] = "127.0.0.1",
            ["Network__Upload__Port"] = UploadLinePort.ToString(),
            ["Server__GuildIconUrl"] = "http://127.0.0.1/icons",
            // The raids and the sieges have their days: these three dungeons are always open to one or the other.
            [$"Dungeons__Schedules__{Places.RaidDungeon}__RaidOpen"] = "0",
            [$"Dungeons__Schedules__{Places.RaidDungeon}__RaidClose"] = "604800",
            [$"Dungeons__Schedules__{Places.RaidDungeon}__SiegeOpen"] = "604800",
            [$"Dungeons__Schedules__{Places.RaidDungeon}__SiegeClose"] = "604800",
            [$"Dungeons__Schedules__{Places.SiegeDungeon}__RaidOpen"] = "604800",
            [$"Dungeons__Schedules__{Places.SiegeDungeon}__RaidClose"] = "604800",
            [$"Dungeons__Schedules__{Places.SiegeDungeon}__SiegeOpen"] = "0",
            [$"Dungeons__Schedules__{Places.SiegeDungeon}__SiegeClose"] = "604800",
            [$"Dungeons__Schedules__{Places.EmptyDungeon}__RaidOpen"] = "604800",
            [$"Dungeons__Schedules__{Places.EmptyDungeon}__RaidClose"] = "604800",
            [$"Dungeons__Schedules__{Places.EmptyDungeon}__SiegeOpen"] = "0",
            [$"Dungeons__Schedules__{Places.EmptyDungeon}__SiegeClose"] = "604800",
            // The periodic save, every five minutes on a real server.
            ["GameRules__AutoSaveSeconds"] = "15",
            // Halloween all year, and the quests no table gives to anybody.
            ["GameRules__Events__0__Name"] = "Halloween",
            ["GameRules__Events__0__From"] = "01-01",
            ["GameRules__Events__0__To"] = "12-31",
            ["GameRules__ExplorationQuests"] = "true",
            // Ten seconds on a real server.
            ["GameRules__LogoutDelaySeconds"] = "3",
            // The backups only when a scenario asks for one, in the run's own folder.
            ["Backup__IntervalHours"] = "0",
            ["Backup__Directory"] = Path.Combine(Folder, "backups"),
            ["Backup__PostgresBin"] = bin,
            ["ItemShop__Url"] = $"http://127.0.0.1:{ShopPort}",
            ["Rates__EventStatePath"] = Path.Combine(Folder, "rate-events.json"),
            ["GameRules__WorldEventsPath"] = Path.Combine(Folder, "world-events.json"),
            ["Serilog__WriteTo__0__Args__configure__0__Args__restrictedToMinimumLevel"] = "Fatal",
            ["Serilog__WriteTo__0__Args__configure__1__Args__path"] =
                arguments.Length == 0 ? ServerLog : Path.Combine(Folder, "console.log"),
            ["Serilog__WriteTo__0__Args__configure__1__Args__rollingInterval"] = "Infinite",
        }, Path.Combine(Folder, arguments.Length == 0 ? "game-server.out.log" : "console.out.log"), OutputOf(repository, "DevConsole"), arguments);
        CipherKey = ReadCipherKey(repository);
        await StartGameAsync();
    }

    private static Func<string[], Process> _launchGame = null!;

    public static async Task StartGameAsync()
    {
        _game = _launchGame([]);
        await WaitForPortAsync(_game, GamePort, TimeSpan.FromSeconds(120));
        await Player.WaitForServerListAsync(TimeSpan.FromSeconds(30));
    }

    /// <summary>A command of the server console, in its own process beside the running server; answers its exit code.</summary>
    public static async Task<int> RunConsoleAsync(params string[] arguments)
    {
        using var console = _launchGame(arguments);
        await console.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromSeconds(60)).Token);
        return console.ExitCode;
    }

    /// <summary>Stops the game server as its owner does, and answers its exit code.</summary>
    public static async Task<int> StopGameAsync()
    {
        await ConsoleSignal.InterruptAsync(_game!);
        await _game!.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromSeconds(60)).Token);
        return _game.ExitCode;
    }

    [OneTimeTearDown]
    public async Task StopAsync()
    {
        await SnapshotCoverageAsync();
        // Only the processes this run started.
        foreach (var process in new[] { _game, _auth })
        {
            if (process is { HasExited: false })
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }

        if (AuthLine is not null) await AuthLine.DisposeAsync();
        if (UploadLine is not null) await UploadLine.DisposeAsync();
        if (_postgres is not null) await _postgres.DisposeAsync();
    }

    /// <summary>
    /// Under <c>run-e2e.ps1 -Coverage</c>, writes what the servers executed before they are killed: a killed process
    /// reports nothing by itself.
    /// </summary>
    private static async Task SnapshotCoverageAsync()
    {
        if (Environment.GetEnvironmentVariable("E2E_COVERAGE_TOOL") is not { Length: > 0 } tool) return;
        var info = new ProcessStartInfo(tool) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var argument in new[] { "snapshot", "navislamia-e2e", "-o", Path.Combine(Folder, "coverage", "e2e.xml") })
            info.ArgumentList.Add(argument);
        using var process = Process.Start(info)!;
        await process.WaitForExitAsync();
    }

    private static Process Launch(string project, string workingDirectory, Dictionary<string, string> settings, string log,
        string? output = null, params string[] arguments)
    {
        var info = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = workingDirectory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        info.ArgumentList.Add(Path.Combine(output ?? workingDirectory, project + ".dll"));
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        foreach (var (key, value) in settings) info.Environment[key] = value;

        ConsoleSignal.LetChildrenHearIt();
        var process = ChildProcesses.Start(info);
        var writer = new StreamWriter(new FileStream(log, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
            { AutoFlush = true };
        void Write(object _, DataReceivedEventArgs line)
        {
            if (line.Data is not null) lock (writer) writer.WriteLine(line.Data);
        }

        process.OutputDataReceived += Write;
        process.ErrorDataReceived += Write;
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    private static async Task WaitForPortAsync(Process process, int port, TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            if (process.HasExited)
                throw new InvalidOperationException($"a server stopped during its startup, see the logs in {Folder}");
            try
            {
                using var probe = new TcpClient();
                await probe.ConnectAsync("127.0.0.1", port);
                return;
            }
            catch (SocketException) when (watch.Elapsed < timeout)
            {
                await Task.Delay(100);
            }
        }
    }

    private static string ReadCipherKey(string repository)
    {
        using var settings = System.Text.Json.JsonDocument.Parse(
            File.ReadAllText(Path.Combine(repository, "DevConsole", "appsettings.json")));
        return settings.RootElement.GetProperty("Network").GetProperty("CipherKey").GetString()!;
    }

    internal static string Repository()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Navislamia.sln")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("run the suite from the repository");
    }

    /// <summary>The output folder of a project built with the suite, with or without <c>--artifacts-path</c>.</summary>
    private static string OutputOf(string repository, string project)
    {
        var own = AppContext.BaseDirectory.TrimEnd('\\', '/');
        var candidates = new[]
        {
            Path.Combine(own, "..", "..", project, Path.GetFileName(own)),
            own.Replace($"{Path.DirectorySeparatorChar}E2ETests{Path.DirectorySeparatorChar}",
                $"{Path.DirectorySeparatorChar}{project}{Path.DirectorySeparatorChar}"),
            Path.Combine(repository, project, "bin", "Release", "net11.0"),
        };
        return candidates.Select(Path.GetFullPath).FirstOrDefault(c => File.Exists(Path.Combine(c, project + ".dll")))
               ?? throw new InvalidOperationException($"{project} is not built");
    }
}
