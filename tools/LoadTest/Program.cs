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
    case "run":
        return await RunAsync(options);
    default:
        Console.WriteLine("""
            Navislamia load test: headless clients that log in, walk, talk and fight.

              dotnet run --project tools/LoadTest -c Release -- seed [--count 100] [--prefix load] [--password load]
                  creates the accounts load001…load100 in the auth database (once).

              dotnet run --project tools/LoadTest -c Release -- run [--stages 50,100] [--hold 120] [--ramp 5]
                  ramps to 50 clients, holds 120 s, ramps to 100, holds 120 s, then writes the report.

              dotnet run --project tools/LoadTest -c Release -- seed --prefix heavy --count 500
              dotnet run --project tools/LoadTest -c Release -- heavy
                  heavy test: accounts heavy001…, 100 then 250 then 500 clients packed on one point, parties of 8,
                  fast walk and chat, and the server's CPU profile (hot lines and paths) at each stage.

            Run options: --auth ip:port, --game ip:port, --auth-key, --game-key, --server-index n,
              --prefix, --password, --no-combat, --move-interval s, --chat-interval s, --walk-radius u,
              --hunt-range u, --attack-seconds s, --crowd | --no-crowd, --parties n, --party-chat-interval s,
              --profile | --no-profile, --profile-seconds s, --etw (full CPU profile, as administrator),
              --hunt n, --hunt-level l, --hunt-monster-levels a-b, --server-process DevConsole | --server-pid n,
              --report file.md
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
        Console.WriteLine($"— Stage: {target} clients (ramp at {options.RampPerSecond} client/s, then {options.HoldSeconds} s)");

        while (bots.Count < target && !stop.IsCancellationRequested)
        {
            var bot = new Bot(bots.Count + 1, options, templates, metrics, grounds);
            bots.Add(Task.Run(() => bot.RunAsync(stop.Token)));
            await Task.Delay(TimeSpan.FromSeconds(1 / options.RampPerSecond));
        }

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
            probe?.Take()));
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
    Console.WriteLine($"Report: {Path.GetFullPath(reportPath)}");
    return 0;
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
    Summary PartyChatEcho, CounterDelta Counters, Dictionary<string, long> Problems, StageServerStats? Server);

public sealed record CounterDelta(long FramesSent, long FramesReceived, long BytesReceived, long MovesSent,
    long MovesLost, long ChatsSent, long AttacksSent, long SwingsLanded, long Kills, long Deaths,
    long PartyJoins = 0, long PartyChatsSent = 0);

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
            _metrics.PartyChatsSent.Value);
        var delta = new CounterDelta(now.FramesSent - _last.FramesSent, now.FramesReceived - _last.FramesReceived,
            now.BytesReceived - _last.BytesReceived, now.MovesSent - _last.MovesSent, now.MovesLost - _last.MovesLost,
            now.ChatsSent - _last.ChatsSent, now.AttacksSent - _last.AttacksSent, now.SwingsLanded - _last.SwingsLanded,
            now.Kills - _last.Kills,
            now.Deaths - _last.Deaths, now.PartyJoins - _last.PartyJoins, now.PartyChatsSent - _last.PartyChatsSent);
        _last = now;
        return delta;
    }
}
