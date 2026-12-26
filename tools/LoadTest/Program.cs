using System.Diagnostics;
using Navislamia.LoadTest;

LoadOptions options;
try
{
    options = LoadOptions.Parse(args);
}
catch (Exception exception) when (exception is ArgumentException or FormatException)
{
    Console.WriteLine(exception.Message);
    return 2;
}

switch (options.Command)
{
    case "seed":
        return await Seeder.RunAsync(options);
    case "analyze-etw" when args.Length >= 3:
    {
        // Re-reads an ETW capture after the run: analyze-etw <file.etl> <server pid> [symbol folder] [report.md].
        var profile = CpuProfiler.AnalyzeEtw(Path.GetFileNameWithoutExtension(args[1]), Path.GetFullPath(args[1]), 20,
            int.Parse(args[2]), args.Length > 3 ? args[3] : null);
        var text = Report.WriteProfileOnly(profile);
        if (args.Length > 4) await File.WriteAllTextAsync(args[4], text);
        Console.WriteLine(text);
        return 0;
    }
    case "analyze" when args.Length >= 2:
    {
        // Re-reads an EventPipe capture: analyze <file.nettrace> [seconds sampled] [symbol folder] [report.md].
        var profile = CpuProfiler.Analyze(Path.GetFileNameWithoutExtension(args[1]), Path.GetFullPath(args[1]),
            args.Length > 2 ? int.Parse(args[2]) : 20, args.Length > 3 ? args[3] : null);
        var text = Report.WriteProfileOnly(profile);
        if (args.Length > 4) await File.WriteAllTextAsync(args[4], text);
        Console.WriteLine(text);
        return 0;
    }
    case "run":
        return await RunAsync(options);
    default:
        Console.WriteLine("""
            Navislamia load test: headless clients that log in, walk, talk, fight, cast, trade and handle their items.

              dotnet run --project tools/LoadTest -c Release -- seed [--count 100] [--prefix load] [--password load]
                  creates the accounts load001…load100 in the auth database (once).

              dotnet run --project tools/LoadTest -c Release -- run [--stages 50,100] [--hold 120] [--ramp 5]
                  ramps to 50 clients, holds 120 s, ramps to 100, holds 120 s, then writes the report.

              dotnet run --project tools/LoadTest -c Release -- seed --prefix heavy --count 500
              dotnet run --project tools/LoadTest -c Release -- heavy
                  heavy test: accounts heavy001…, 100 then 250 then 500 clients packed on one point, parties of 8,
                  fast walk and chat, and the server's CPU profile (hot lines and paths) at each stage.

              dotnet run --project tools/LoadTest -c Release -- combat
                  250 then 500 of the same characters on 25 hunting grounds.

              dotnet run --project tools/LoadTest -c Release -- seed --prefix entry --password entry --count 32
              dotnet run --project tools/LoadTest -c Release -- entry-bare | entry-worn | entry-heavy
                  loading test: 32 characters going back and forth between the lobby and the world, with consumables alone,
                  a full equipment, or that and a bag of some 500 items (--bag n). Clears the items of the entry… characters.

              dotnet run --project tools/LoadTest -c Release -- analyze <file.nettrace> [seconds] [symbols] [report.md]
              dotnet run --project tools/LoadTest -c Release -- analyze-etw <file.etl> <pid> [symbols] [report.md]
                  read a capture again.

            Run options: --auth ip:port, --game ip:port, --auth-key, --game-key, --server-index n,
              --prefix, --password, --warm s (before the hold), --no-combat, --no-actions, --bag n (n different items per bag on average), --cast-interval s, --action-interval s, --move-interval s, --chat-interval s, --walk-radius u,
              --hunt-range u, --attack-seconds s, --crowd | --no-crowd, --parties n, --party-chat-interval s,
              --profile | --no-profile, --profile-seconds s, --etw (full CPU profile, as administrator),
              --hunt n, --hunt-level l, --hunt-monster-levels a-b, --server-process DevConsole | --server-pid n,
              --report file.md, --json file.json
            AuthServer and DevConsole must be running; the addresses and the XRC4 keys are read from their appsettings.
            """);
        return options.Command == "help" ? 0 : 2;
}

static async Task<int> RunAsync(LoadOptions options)
{
    var templates = await CharacterTemplates.LoadAsync(options.TelecasterDatabase, options.Prefix);
    Console.WriteLine(templates.FromDatabase
        ? $"Appearance copied from {templates.Count} Telecaster character(s)."
        : "Default appearance (no character in Telecaster).");

    // One character per bot, ready to cast: before the placement, which writes the position its exit just saved.
    if (options.Reload) options.Characters = await LoadedCharacters.PrepareAsync(options, templates, CancellationToken.None);
    else if (options.Actions) options.Actions = await Outfitter.RunAsync(options, templates, CancellationToken.None);

    if (options.Place is { } place)
        Console.WriteLine($"Placement: {await HuntingGrounds.PlaceAsync(options, place.X, place.Y)} {options.Prefix}… character(s) moved to ({place.X:0}, {place.Y:0}).");

    HuntingGrounds? grounds = null;
    if (options.Hunt > 0)
    {
        grounds = await HuntingGrounds.LoadAsync(options);
        if (grounds is not null)
            Console.WriteLine($"Hunt: GM permission given to {await HuntingGrounds.GrantAsync(options)} {options.Prefix}… character(s), removed at the end.");
    }

    try
    {
        return await RunStagesAsync(options, templates, grounds);
    }
    finally
    {
        if (grounds is not null)
            Console.WriteLine($"Hunt: GM permission removed from {await HuntingGrounds.RevokeAsync(options)} character(s).");
    }
}

static async Task<int> RunStagesAsync(LoadOptions options, CharacterTemplates templates, HuntingGrounds? grounds)
{
    using var probe = ServerProbe.Attach(options);
    if (probe is not null) Console.WriteLine($"Probe attached to {probe.ProcessDescription}.");

    var metrics = new RunMetrics();
    var stop = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        stop.Cancel();
    };

    var bots = new List<Task>();
    var results = new List<StageResult>();
    var started = DateTime.Now;
    var totals = new CounterSnapshot(metrics);
    var reportPath = options.ReportPath ?? $"loadtest-{started:yyyyMMdd-HHmm}.md";
    var traceDirectory = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(reportPath))!,
        Path.GetFileNameWithoutExtension(reportPath) + "-traces");
    var captures = new List<(string Label, string Path, double Seconds)>();
    if (options.Profile && probe is null)
        Console.WriteLine("Profile: no server observed on this machine, no CPU sampling.");
    if (options.Etw && !CpuProfiler.IsElevated)
        Console.WriteLine("ETW profile: this process is not elevated, the capture will fail (run the test as administrator).");

    foreach (var target in options.Stages)
    {
        if (stop.IsCancellationRequested) break;
        var stageStart = Stopwatch.GetTimestamp();
        var cpuAtStart = probe?.CpuTime() ?? TimeSpan.Zero;
        Console.WriteLine($"— Stage: {target} clients (ramp at {options.RampPerSecond} client/s, then {options.HoldSeconds} s)");

        while (bots.Count < target && !stop.IsCancellationRequested)
        {
            var bot = new Bot(bots.Count + 1, options, templates, metrics, grounds);
            bots.Add(Task.Run(() => bot.RunAsync(stop.Token)));
            await Task.Delay(TimeSpan.FromSeconds(1 / options.RampPerSecond));
        }

        if (options.WarmSeconds > 0) await Task.WhenAny(Task.Delay(TimeSpan.FromSeconds(options.WarmSeconds), stop.Token));
        metrics.MarkHold();
        probe?.MarkHold();
        var holdStart = Stopwatch.GetTimestamp();
        var cpuAtHold = probe?.CpuTime() ?? TimeSpan.Zero;
        var othersAtHold = OtherCpu(probe);
        var databaseAtHold = DatabaseCpu();
        var (loadsAtHold, itemsAtHold) = (metrics.Loads.Value, metrics.ItemsLoaded.Value);
        var framesAtHold = (Sent: metrics.FramesSent.Value, Received: metrics.FramesReceived.Value, Bytes: metrics.BytesReceived.Value);
        var holdEnd = Stopwatch.GetTimestamp() + (long)(options.HoldSeconds * Stopwatch.Frequency);
        var lastLine = 0L;

        // The CPU sampling window sits in the middle of the hold, once the ramp's logins are over.
        Task? capture = null;
        if (options.Profile && probe is not null)
        {
            Directory.CreateDirectory(traceDirectory);
            var window = Math.Min(options.ProfileSeconds, options.HoldSeconds);
            var delay = Math.Max(0, (options.HoldSeconds - window) / 2.0);
            var label = $"{target}-clients";
            var path = Path.Combine(traceDirectory, label + ".nettrace");
            if (options.Etw) path = Path.ChangeExtension(path, ".etl");
            capture = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(delay), stop.Token);
                Console.WriteLine($"  CPU profile ({(options.Etw ? "ETW, full" : "EventPipe")}): {window} s of samples → {path}");
                var captured = options.Etw
                    ? await CpuProfiler.CaptureEtwAsync(probe.Pid, TimeSpan.FromSeconds(window), path, stop.Token)
                    : await CpuProfiler.CaptureAsync(probe.Pid, TimeSpan.FromSeconds(window), path, stop.Token);
                if (captured)
                    lock (captures) captures.Add((label, path, window));
            });
        }
        while (Stopwatch.GetTimestamp() < holdEnd && !stop.IsCancellationRequested)
        {
            await Task.Delay(500);
            if (Stopwatch.GetElapsedTime(lastLine).TotalSeconds < 5) continue;
            lastLine = Stopwatch.GetTimestamp();
            PrintLive(target, metrics, probe, Stopwatch.GetElapsedTime(stageStart).TotalSeconds);
        }

        // Before the wait for the profile, whose rundown burns the server's CPU.
        var hold = new HoldStats(Stopwatch.GetElapsedTime(holdStart).TotalSeconds,
            ((probe?.CpuTime() ?? TimeSpan.Zero) - cpuAtHold).TotalMilliseconds, metrics.FramesSent.Value - framesAtHold.Sent,
            metrics.FramesReceived.Value - framesAtHold.Received, metrics.MoveEcho.Hold(), metrics.ChatEcho.Hold(),
            metrics.AttackFirstSwing.Hold(), metrics.PartyChatEcho.Hold(), (OtherCpu(probe) - othersAtHold).TotalMilliseconds,
            (cpuAtHold - cpuAtStart).TotalMilliseconds, metrics.BytesReceived.Value - framesAtHold.Bytes,
            DatabaseCpu().Where(p => databaseAtHold.ContainsKey(p.Key)).Sum(p => (p.Value - databaseAtHold[p.Key]).TotalMilliseconds))
        {
            Loads = options.Reload ? new LoadStats(metrics.Loads.Value - loadsAtHold, metrics.ItemsLoaded.Value - itemsAtHold,
                metrics.Lobby.Hold(), metrics.WorldEntry.Hold(), metrics.FullEntry.Hold(), metrics.BackToLobby.Hold()) : null
        };

        if (capture is not null)
        {
            try
            {
                await capture;
            }
            catch (OperationCanceledException)
            {
            }
        }

        var seconds = Stopwatch.GetElapsedTime(stageStart).TotalSeconds;
        results.Add(new StageResult(target, seconds, metrics.InWorld, metrics.Connecting,
            metrics.AuthLogin.Drain(), metrics.WorldEntry.Drain(), metrics.MoveEcho.Drain(), metrics.ChatEcho.Drain(),
            metrics.AttackFirstSwing.Drain(), metrics.PartyChatEcho.Drain(), totals.Delta(), TakeProblems(metrics),
            probe?.Take(), hold, metrics.Actions.Select(a => a.Take()).ToList()));
        Console.WriteLine($"  end of stage: {metrics.InWorld}/{target} in the world.");
    }

    stop.Cancel();
    await Task.WhenAny(Task.WhenAll(bots), Task.Delay(TimeSpan.FromSeconds(15)));

    // The analysis is CPU heavy: it runs once the bots are gone, never during a measured stage.
    var profiles = new List<ProfileResult>();
    foreach (var (label, tracePath, window) in captures)
    {
        Console.WriteLine($"Analysing the {label} profile…");
        try
        {
            profiles.Add(options.Etw
                ? CpuProfiler.AnalyzeEtw(label, tracePath, window, probe!.Pid, probe.SymbolDirectory)
                : CpuProfiler.Analyze(label, tracePath, window, probe?.SymbolDirectory));
        }
        catch (Exception exception)
        {
            Console.WriteLine($"Profile {label} unreadable: {exception}");
        }
    }

    await File.WriteAllTextAsync(reportPath, Report.Write(options, started, probe, results, profiles, grounds));
    if (options.JsonPath is not null) await File.WriteAllTextAsync(options.JsonPath, Report.WriteJson(started, results, profiles));
    Console.WriteLine($"Report: {Path.GetFullPath(reportPath)}");
    return 0;
}

// Everything the machine does beside the server and the bots: the database, and whatever would spoil the measure.
static TimeSpan OtherCpu(ServerProbe? probe) =>
    ServerProbe.MachineCpuTime() - Process.GetCurrentProcess().TotalProcessorTime - (probe?.CpuTime() ?? TimeSpan.Zero);

/// <summary>The CPU time of each PostgreSQL process of the machine: one per connection, and the server keeps its own open.</summary>
static Dictionary<int, TimeSpan> DatabaseCpu()
{
    var times = new Dictionary<int, TimeSpan>();
    foreach (var process in Process.GetProcessesByName("postgres"))
    {
        using (process)
        {
            try
            {
                times[process.Id] = process.TotalProcessorTime;
            }
            catch (Exception exception) when (exception is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // Gone meanwhile, or a service this account may not look at.
            }
        }
    }

    return times;
}

static Dictionary<string, long> TakeProblems(RunMetrics metrics)
{
    var taken = new Dictionary<string, long>();
    foreach (var key in metrics.Problems.Keys.ToList())
    {
        if (metrics.Problems.TryRemove(key, out var count)) taken[key] = count;
    }

    return taken;
}

static void PrintLive(int target, RunMetrics metrics, ServerProbe? probe, double elapsed)
{
    var move = metrics.MoveEcho.Peek();
    var chat = metrics.ChatEcho.Peek();
    var server = probe?.Live();
    var line = $"  [{elapsed,4:0} s] in world {metrics.InWorld}/{target} (+{metrics.Connecting} connecting)" +
               $" | walk p95 {(move.Count > 0 ? $"{move.P95:0} ms" : "—")} | chat p95 {(chat.Count > 0 ? $"{chat.P95:0} ms" : "—")}" +
               $" | problems {metrics.Problems.Values.Sum()}";
    if (server is { } s)
    {
        line += $" | server CPU {s.Cpu:0} % · {s.WorkingSetMb:0} MB · lock wait {s.ContentionMsPerSecond:0} ms/s";
    }

    Console.WriteLine(line);
}

public sealed record StageResult(int Target, double Seconds, int InWorld, int Connecting,
    Summary AuthLogin, Summary WorldEntry, Summary MoveEcho, Summary ChatEcho, Summary AttackFirstSwing,
    Summary PartyChatEcho, CounterDelta Counters, Dictionary<string, long> Problems, StageServerStats? Server,
    HoldStats Hold, List<ActionSummary> Actions);

/// <summary>
/// The hold alone, every bot in the world: what two runs are compared on. The logins of the ramp cost a CPU of their own,
/// and the profile's window is a part of it. <c>RampCpuMs</c> is that cost, before the hold.
/// </summary>
public sealed record HoldStats(double Seconds, double CpuMs, long FramesSent, long FramesReceived,
    Summary MoveEcho, Summary ChatEcho, Summary AttackFirstSwing, Summary PartyChatEcho, double OthersCpuMs, double RampCpuMs,
    long BytesReceived = 0, double DatabaseCpuMs = 0)
{
    /// <summary>Of the loading test alone.</summary>
    public LoadStats? Loads { get; init; }

    /// <summary>Share of the machine taken by the other programs, the database included: a pass above a few percent is disturbed.</summary>
    public double OthersPercent => Seconds > 0 ? OthersCpuMs / Seconds / 10 / Environment.ProcessorCount : 0;

    /// <summary>Milliseconds of CPU, user and kernel, that the server burns per second.</summary>
    public double CpuMsPerSecond => Seconds > 0 ? CpuMs / Seconds : 0;
}

public sealed record CounterDelta(long FramesSent, long FramesReceived, long BytesReceived, long MovesSent,
    long MovesLost, long ChatsSent, long AttacksSent, long SwingsLanded, long Kills, long Deaths,
    long PartyJoins = 0, long PartyChatsSent = 0, long SpellKills = 0);

/// <summary>The hold of the loading test: how many characters were loaded, and what each step took a player.</summary>
public sealed record LoadStats(long Count, long Items, Summary Lobby, Summary Entry, Summary FullEntry, Summary Back);

/// <summary>Turns the run's running counters into per-stage amounts.</summary>
public sealed class CounterSnapshot
{
    private readonly RunMetrics _metrics;
    private CounterDelta _last = new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);

    public CounterSnapshot(RunMetrics metrics) => _metrics = metrics;

    public CounterDelta Delta()
    {
        var now = new CounterDelta(_metrics.FramesSent.Value, _metrics.FramesReceived.Value, _metrics.BytesReceived.Value,
            _metrics.MovesSent.Value, _metrics.MovesLost.Value, _metrics.ChatsSent.Value, _metrics.AttacksSent.Value,
            _metrics.SwingsLanded.Value, _metrics.Kills.Value, _metrics.Deaths.Value, _metrics.PartyJoins.Value,
            _metrics.PartyChatsSent.Value, _metrics.SpellKills.Value);
        var delta = new CounterDelta(now.FramesSent - _last.FramesSent, now.FramesReceived - _last.FramesReceived,
            now.BytesReceived - _last.BytesReceived, now.MovesSent - _last.MovesSent, now.MovesLost - _last.MovesLost,
            now.ChatsSent - _last.ChatsSent, now.AttacksSent - _last.AttacksSent, now.SwingsLanded - _last.SwingsLanded,
            now.Kills - _last.Kills,
            now.Deaths - _last.Deaths, now.PartyJoins - _last.PartyJoins, now.PartyChatsSent - _last.PartyChatsSent,
            now.SpellKills - _last.SpellKills);
        _last = now;
        return delta;
    }
}
