using System.Globalization;
using System.Text;

namespace Navislamia.LoadTest;

/// <summary>Writes the run as Markdown: one section per stage, then the bottlenecks the thresholds flag.</summary>
public static class Report
{
    /// <summary>Each loop's interval: a tick longer than it delays the next one.</summary>
    private static readonly Dictionary<string, double> LoopBudgetMs = new()
    {
        ["combat"] = 100, ["creatures"] = 100, ["monster-ai"] = 300, ["monster-movement"] = 500,
        ["ground-items"] = 1000, ["buffs"] = 500, ["casts"] = 50, ["skill-effects"] = 50, ["pets"] = 250,
        ["regeneration"] = 3000, ["autosave"] = 1000, ["item-expiry"] = 1000, ["backup"] = 60000,
        ["auctions"] = 10000, ["duels"] = 1000, ["field-props"] = 1000, ["huntaholic"] = 250, ["pk-mode"] = 250,
        ["locations"] = 1000, ["rate-events"] = 1000, ["event-areas"] = 1000, ["quests"] = 1000, ["bot-jail"] = 1000,
        ["world-events"] = 1000, ["dungeons"] = 5000, ["staff-roles"] = 2000,
    };

    public static string Write(LoadOptions o, DateTime started, ServerProbe? probe, List<StageResult> stages,
        List<ProfileResult>? profiles = null, HuntingGrounds? grounds = null)
    {
        var r = new StringBuilder();
        var c = CultureInfo.InvariantCulture;
        string N(double v, string format = "0") => v.ToString(format, c);

        r.AppendLine($"# Navislamia load test — {started:yyyy-MM-dd HH:mm}");
        r.AppendLine();
        r.AppendLine($"- Stages: {string.Join(", ", o.Stages)} clients, {o.HoldSeconds} s each after a ramp of {N(o.RampPerSecond, "0.#")} client/s");
        r.AppendLine($"- Behaviour: a walk every ~{N(o.MoveInterval, "0.#")} s within a radius of {N(o.WalkRadius)}, local chat every ~{N(o.ChatInterval, "0.#")} s, " +
                     (o.Combat ? $"combat against the monsters within {N(o.HuntRange)} units ({N(o.AttackSeconds)} s per target)" : "no combat") +
                     (o.Actions ? $"; a spell every ~{N(o.CastInterval, "0.#")} s in a fight, a gesture (equipment, potions, bag, loot, emotion, whisper, NPC, trade) every ~{N(o.ActionInterval, "0.#")} s"
                         : "; no spell nor gesture"));
        if (o.Crowd || o.PartySize > 1)
            r.AppendLine($"- Load: {(o.Crowd ? "crowd — every character created with the same race, on the same start point (each sees all the others)" : "bots spread over the three start points")}" +
                         (o.PartySize > 1 ? $", parties of {o.PartySize} (creation, invitations, party chat every ~{N(o.PartyChatInterval, "0.#")} s)" : ""));
        if (o.Characters is { } characters)
            r.AppendLine($"- Loading test: lobby, world, lobby without a pause, nothing of the above; characters: {characters.Description}");
        else if (o.Bags is { } bags)
            r.AppendLine($"- Bags: {bags.Description}");
        if (grounds is not null)
            r.AppendLine($"- Hunt: {grounds.Spots.Count} monster grounds ({grounds.Spots.Sum(s => s.Monsters)} monsters, average level {N(grounds.Spots.Average(s => s.Level))}), " +
                         $"one party per ground; each bot becomes immortal, level {o.HuntLevel}, and warps there (/immortal, /level, /warp)");
        if (o.Profile)
            r.AppendLine($"- CPU profile: {o.ProfileSeconds} s sampled in the middle of each stage (EventPipe, 1 sample per ms and per active thread)");
        r.AppendLine($"- Observed server: {(probe is null ? "none (client-side measures only)" : probe.ProcessDescription + (probe.EventPipeAvailable ? ", EventPipe on" : ", no EventPipe"))}");
        r.AppendLine($"- Machine: {Environment.ProcessorCount} logical cores; the bots run on the same machine as the server when it is observed");
        r.AppendLine();
        r.AppendLine("Latencies in milliseconds, measured by the bots between sending a request and the server's answer: p50 / p95 / p99 / max.");
        r.AppendLine();

        var findings = new List<string>();
        foreach (var s in stages)
        {
            r.AppendLine($"## {s.Target} clients ({N(s.Seconds)} s)");
            r.AppendLine();
            r.AppendLine($"In the world at the end of the stage: **{s.InWorld} / {s.Target}**{(s.Connecting > 0 ? $" ({s.Connecting} still connecting)" : "")}.");
            r.AppendLine();
            r.AppendLine("| Measure (client) | n | p50 / p95 / p99 / max |");
            r.AppendLine("|---|---:|---|");
            Row(r, "Auth login (version → one-time key)", s.AuthLogin);
            Row(r, "World entry (TM_CS_LOGIN → TS_SC_LOGIN_RESULT)", s.WorldEntry);
            Row(r, "Walk echo (TM_CS_MOVE_REQUEST → TS_SC_MOVE)", s.MoveEcho);
            Row(r, "Chat echo (TM_CS_CHAT_REQUEST → TS_SC_CHAT_LOCAL)", s.ChatEcho);
            Row(r, "First swing (TM_CS_ATTACK_REQUEST → TS_SC_ATTACK_EVENT)", s.AttackFirstSwing);
            if (o.PartySize > 1) Row(r, "Party chat echo (TM_CS_CHAT_REQUEST type 10 → TS_SC_CHAT)", s.PartyChatEcho);
            r.AppendLine();

            if (s.Hold.Loads is { Count: > 0 } loads)
            {
                r.AppendLine($"Loading, over the hold: **{N(loads.Count / s.Hold.Seconds, "0.0")} characters/s**, {N(loads.Items / (double)loads.Count)} items each; " +
                             $"per character {N(s.Hold.CpuMs / loads.Count, "0.00")} ms of server CPU and {N(s.Hold.DatabaseCpuMs / loads.Count, "0.00")} ms of PostgreSQL CPU.");
                r.AppendLine();
                r.AppendLine("| Step | n | p50 / p95 / p99 / max |");
                r.AppendLine("|---|---:|---|");
                Row(r, "Lobby (TM_CS_CHARACTER_LIST → TS_SC_CHARACTER_LIST)", loads.Lobby);
                Row(r, "First answer (TM_CS_LOGIN → TS_SC_LOGIN_RESULT)", loads.Entry);
                Row(r, "Whole entry (TM_CS_LOGIN → TM_SC_ITEM_COOL_TIME)", loads.FullEntry);
                Row(r, "Back to the lobby, exit save included (23 → its result)", loads.Back);
                r.AppendLine();
            }

            var t = s.Counters;
            r.AppendLine($"Traffic: {N(t.FramesReceived / s.Seconds)} frames/s and {N(t.BytesReceived / s.Seconds / 1024, "0.0")} KiB/s received by all the bots, " +
                         $"{N(t.FramesSent / s.Seconds)} frames/s sent. Walks {t.MovesSent} (no echo within 5 s: {t.MovesLost}), " +
                         $"chats {t.ChatsSent}, attacks {t.AttacksSent}, swings landed {t.SwingsLanded}, monsters killed {t.Kills} ({t.SpellKills} by a spell), deaths {t.Deaths}" +
                         (o.PartySize > 1 ? $", party joins {t.PartyJoins}, party chats {t.PartyChatsSent}." : "."));
            r.AppendLine();

            if (s.Actions.Any(a => a.Sent > 0)) WriteActions(r, s, N);

            if (s.Server is { } srv) WriteServer(r, srv, s, N);

            if (s.Problems.Count > 0)
            {
                r.AppendLine("Problems reported by the bots:");
                r.AppendLine();
                foreach (var (kind, count) in s.Problems.OrderByDescending(p => p.Value))
                    r.AppendLine($"- {kind}: {count}");
                r.AppendLine();
            }

            var profile = profiles?.FirstOrDefault(p => p.Label == $"{s.Target}-clients");
            if (profile is not null) WriteProfile(r, profile, N);

            findings.AddRange(Findings(s).Select(f => $"**{s.Target} clients** — {f}"));
        }

        r.AppendLine("## Bottlenecks");
        r.AppendLine();
        if (findings.Count == 0)
        {
            r.AppendLine("No threshold crossed (loop longer than its interval, walk echo p95 > 100 ms, send delay p99 > 50 ms, " +
                         "lock wait > 50 ms/s, thread pool queue > 100, CPU > 80 %, bots out of the world, lost walks > 1 %).");
        }
        else
        {
            foreach (var finding in findings) r.AppendLine($"- {finding}");
        }

        return r.ToString();
    }

    /// <summary>The spells and gestures of the stage, each with what the server refused.</summary>
    private static void WriteActions(StringBuilder r, StageResult s, Func<double, string, string> n)
    {
        r.AppendLine("| Request (client) | sent | per second | p50 / p95 / p99 / max | unanswered | refused |");
        r.AppendLine("|---|---:|---:|---|---:|---|");
        foreach (var a in s.Actions.Where(a => a.Sent > 0))
        {
            var refused = string.Join(", ", a.Refused.OrderByDescending(p => p.Value).Select(p => $"{RefusalName(p.Key)} {p.Value}"));
            r.AppendLine($"| {a.Action} | {a.Sent} | {n(a.Sent / s.Seconds, "0.0")} | {a.Latency.Format()} | {a.Lost} | {(refused.Length == 0 ? "—" : refused)} |");
        }

        r.AppendLine();
    }

    public static string RefusalName(int code) => code == Bot.Declined ? "Declined" : ((Navislamia.Game.Network.Packets.ResultCode)code).ToString();

    /// <summary>The figures two runs are compared on, one entry per stage; the comparison itself is <c>tools/LoadTest/bench.py</c>'s.</summary>
    public static string WriteJson(DateTime started, List<StageResult> stages, List<ProfileResult> profiles)
    {
        static object Latency(Summary s) => new { n = s.Count, p50 = s.P50, p95 = s.P95, p99 = s.P99, max = s.Max };
        double Runtime(StageServerStats? srv, string name, Func<List<double>, double> of) =>
            srv?.Runtime.GetValueOrDefault(name) is { Count: > 0 } list ? of(list) : 0;

        return System.Text.Json.JsonSerializer.Serialize(new
        {
            started,
            stages = stages.Select(s => new
            {
                clients = s.Target,
                inWorld = s.InWorld,
                holdSeconds = s.Hold.Seconds,
                cpuMsPerSecond = s.Hold.CpuMsPerSecond,
                othersPercent = s.Hold.OthersPercent,
                framesInPerSecond = s.Hold.FramesSent / s.Hold.Seconds,
                framesOutPerSecond = s.Hold.FramesReceived / s.Hold.Seconds,
                kibOutPerSecond = s.Hold.BytesReceived / s.Hold.Seconds / 1024,
                databaseMsPerSecond = s.Hold.DatabaseCpuMs / s.Hold.Seconds,
                walk = Latency(s.Hold.MoveEcho),
                chat = Latency(s.Hold.ChatEcho),
                partyChat = Latency(s.Hold.PartyChatEcho),
                firstSwing = Latency(s.Hold.AttackFirstSwing),
                // The ramp included: what the first players of a server just started feel.
                stage = new
                {
                    walk = Latency(s.MoveEcho), chat = Latency(s.ChatEcho), login = Latency(s.AuthLogin), rampCpuMs = s.Hold.RampCpuMs,
                    // The runtime's running totals, as they stand at the end of the stage.
                    methodsJitted = Runtime(s.Server, "methods-jitted-count", l => l.Max()),
                    sendWorst = s.Server?.Histograms.GetValueOrDefault("navislamia.send.delay")?.WorstP99
                },
                worldEntry = Latency(s.WorldEntry),
                loading = s.Hold.Loads is { Count: > 0 } loads ? new
                {
                    perSecond = loads.Count / s.Hold.Seconds, items = loads.Items / (double)loads.Count,
                    cpuMs = s.Hold.CpuMs / loads.Count, databaseMs = s.Hold.DatabaseCpuMs / loads.Count,
                    lobby = Latency(loads.Lobby), entry = Latency(loads.Entry), full = Latency(loads.FullEntry), back = Latency(loads.Back)
                } : null,
                actions = s.Actions.Where(a => a.Sent > 0).ToDictionary(a => a.Action.ToString(), a => new
                {
                    sent = a.Sent, lost = a.Lost, latency = Latency(a.Hold),
                    refused = a.Refused.ToDictionary(p => RefusalName(p.Key), p => p.Value)
                }),
                kills = s.Counters.Kills,
                spellKills = s.Counters.SpellKills,
                walksLost = s.Counters.MovesLost,
                problems = s.Problems,
                memoryMb = s.Server?.WorkingSetMb.DefaultIfEmpty(0).Max(),
                allocMbPerSecond = Runtime(s.Server, "alloc-rate", l => l.Average()) / 1048576,
                gcPercent = Runtime(s.Server, "time-in-gc", l => l.Average()),
                gen2 = Runtime(s.Server, "gen-2-gc-count", l => l.Sum()),
                poolQueueMax = Runtime(s.Server, "threadpool-queue-length", l => l.Max()),
                exceptions = Runtime(s.Server, "exception-count", l => l.Sum()),
                lockMsPerSecond = s.Server is { } srv ? (srv.ContentionMs - srv.ContentionMsAtHold) / s.Hold.Seconds : 0,
                server = s.Server?.Histograms.Where(h => h.Key.StartsWith("navislamia.tick.duration") || h.Key.StartsWith("navislamia.send.delay"))
                    .ToDictionary(h => h.Key.StartsWith("navislamia.send") ? "send" : Tag(h.Key),
                        h => new { p50 = h.Value.HoldP50, p99 = h.Value.HoldP99, worst = h.Value.HoldWorstP99 }),
                profiledMsPerSecond = profiles.FirstOrDefault(p => p.Label == $"{s.Target}-clients") is { } p ? p.Samples / p.Seconds : 0
            })
        }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>A profile alone, for <c>analyze</c> and <c>analyze-etw</c>.</summary>
    public static string WriteProfileOnly(ProfileResult profile)
    {
        var r = new StringBuilder();
        var c = CultureInfo.GetCultureInfo("fr-FR");
        WriteProfile(r, profile, (v, f) => v.ToString(f, c));
        return r.ToString();
    }

    /// <summary>The CPU profile of a stage: hot lines, hot paths and the methods they spend their time in.</summary>
    private static void WriteProfile(StringBuilder r, ProfileResult p, Func<double, string, string> n)
    {
        string N(double v, string f = "0") => n(v, f);
        string Pct(long samples) => p.Samples == 0 ? "—" : N(samples * 100.0 / p.Samples, "0.0") + " %";
        string Ms(long samples) => N(samples / p.Seconds, "0");
        static string Cell(string text) => text.Replace("|", "\\|");

        r.AppendLine($"### Server CPU profile ({N(p.Seconds)} s sampled, {p.Kind})");
        r.AppendLine();
        r.AppendLine((p.Kind == "ETW"
                         ? $"**Full (ETW)** profile: {p.Samples} kernel samples for the server process — kernel, native runtime (GC, JIT, locks) and managed code —, "
                         : $"{p.Samples} samples of running managed code (EventPipe; {p.ParkedSamples} more left out, their thread asleep), ") +
                     $"that is ≈ {Ms(p.Samples)} ms of CPU per second " +
                     $"(≈ {N(p.Samples / p.Seconds / 10.0, "0.0")} % of a core); {Pct(p.OwnSamples)} go through the server's code. " +
                     $"Trace: `{Path.GetFileName(p.TracePath)}` (PerfView, Visual Studio), folded stacks: `{Path.GetFileName(p.FoldedPath ?? "")}` " +
                     "(https://www.speedscope.app or flamegraph.pl).");
        r.AppendLine();

        if (p.Modules.Count > 0)
        {
            r.AppendLine("**Time per module** (the module of each stack's leaf): " +
                         string.Join(" · ", p.Modules.Take(10).Select(m => $"{m.Module} {Pct(m.Samples)}")) + ".");
            r.AppendLine();
        }

        if (p.HotLines.Count > 0)
        {
            r.AppendLine("**Hot lines**: the first line of the server's code on each stack, with what it calls.");
            r.AppendLine();
            r.AppendLine("| Line | Method | share | ms/s | calls where the time goes |");
            r.AppendLine("|---|---|---:|---:|---|");
            foreach (var line in p.HotLines)
            {
                var callees = string.Join(" ; ", line.TopCallees.Select(c => $"{ShortName(c.Callee)} {Pct(c.Samples)}"));
                r.AppendLine($"| `{Cell(line.Location)}` | {Cell(ShortName(line.Method))} | {Pct(line.Samples)} | {Ms(line.Samples)} | {Cell(callees)} |");
            }

            r.AppendLine();
        }

        if (p.Paths.Count > 0)
        {
            r.AppendLine("**Hot paths**: the server code's calls, from the root to the leaf.");
            r.AppendLine();
            r.AppendLine("| Path | share | ms/s |");
            r.AppendLine("|---|---:|---:|");
            foreach (var (path, samples) in p.Paths)
                r.AppendLine($"| {Cell(path)} | {Pct(samples)} | {Ms(samples)} |");
            r.AppendLine();
        }

        if (p.Inclusive.Count > 0)
        {
            r.AppendLine("<details><summary>Server methods, inclusive time, and the costliest methods in self time</summary>");
            r.AppendLine();
            r.AppendLine("| Method (inclusive) | share |");
            r.AppendLine("|---|---:|");
            foreach (var (method, samples) in p.Inclusive) r.AppendLine($"| {Cell(ShortName(method))} | {Pct(samples)} |");
            r.AppendLine();
            r.AppendLine("| Method (self time, any module) | share |");
            r.AppendLine("|---|---:|");
            foreach (var (method, samples) in p.Self) r.AppendLine($"| {Cell(ShortName(method))} | {Pct(samples)} |");
            r.AppendLine();
            r.AppendLine("</details>");
            r.AppendLine();
        }
    }

    /// <summary>A method name without its parameter list, which TraceEvent spells out in full.</summary>
    private static string ShortName(string method)
    {
        var paren = method.IndexOf('(');
        return paren > 0 ? method[..paren] : method;
    }

    private static void Row(StringBuilder r, string label, Summary s) => r.AppendLine($"| {label} | {s.Count} | {s.Format()} |");

    private static void WriteServer(StringBuilder r, StageServerStats srv, StageResult s, Func<double, string, string> n)
    {
        string N(double v, string f = "0") => n(v, f);
        double Avg(List<double> l) => l.Count == 0 ? 0 : l.Average();
        double Max(List<double> l) => l.Count == 0 ? 0 : l.Max();
        List<double> Rt(string name) => srv.Runtime.GetValueOrDefault(name) ?? new List<double>();

        r.AppendLine("Server:");
        r.AppendLine();
        r.AppendLine($"- CPU burnt while every bot was in the world: **{N(s.Hold.CpuMsPerSecond)} ms per second** ({N(s.Hold.CpuMsPerSecond / 10, "0.0")} % of a core, kernel included, over {N(s.Hold.Seconds)} s); the machine's other programs, database included, took {N(s.Hold.OthersPercent, "0.0")} % of it (PostgreSQL alone: {N(s.Hold.DatabaseCpuMs / s.Hold.Seconds)} ms per second)");
        r.AppendLine($"- CPU {N(Avg(srv.CpuSamples))} % on average, {N(Max(srv.CpuSamples))} % at most (share of the machine); memory {N(Max(srv.WorkingSetMb))} MB at most; {N(Max(srv.Threads))} threads at most");
        if (srv.Runtime.Count > 0)
        {
            r.AppendLine($"- Thread pool: {N(Max(Rt("threadpool-thread-count")))} threads at most, queue {N(Max(Rt("threadpool-queue-length")))} at most");
            r.AppendLine($"- GC: {N(Avg(Rt("time-in-gc")), "0.0")} % of the time, {N(Rt("gen-2-gc-count").Sum())} generation 2 collections, allocation {N(Avg(Rt("alloc-rate")) / 1048576, "0.0")} MiB/s; exceptions {N(Rt("exception-count").Sum())}");
        }

        r.AppendLine($"- Locks: {srv.ContentionCount} waits, {N(srv.ContentionMs / s.Seconds, "0.0")} ms of waiting per second ({N(srv.ContentionMs)} ms in total)");
        r.AppendLine();

        var loops = srv.Histograms.Where(h => h.Key.StartsWith("navislamia.tick.duration")).ToList();
        if (loops.Count > 0)
        {
            r.AppendLine("| Loop | ticks | typical p50 | p95 / p99 of the worst second | interval |");
            r.AppendLine("|---|---:|---:|---|---:|");
            foreach (var (key, h) in loops.OrderByDescending(l => l.Value.WorstP99))
            {
                var loop = Tag(key);
                r.AppendLine($"| {loop} | {h.Count} | {N(h.TypicalP50, "0.00")} | {N(h.WorstP95, "0.0")} / {N(h.WorstP99, "0.0")} | {(LoopBudgetMs.TryGetValue(loop, out var b) ? N(b) : "?")} |");
            }

            r.AppendLine();
        }

        var other = srv.Histograms.Where(h => h.Key.StartsWith("navislamia.visibility") || h.Key.StartsWith("navislamia.send.delay")).ToList();
        if (other.Count > 0)
        {
            r.AppendLine("| Measure (server, ms) | n | typical p50 | p95 / p99 of the worst second |");
            r.AppendLine("|---|---:|---:|---|");
            foreach (var (key, h) in other.OrderBy(o => o.Key))
                r.AppendLine($"| {Label(key)} | {h.Count} | {N(h.TypicalP50, "0.00")} | {N(h.WorstP95, "0.0")} / {N(h.WorstP99, "0.0")} |");
            r.AppendLine();
        }

        var packets = srv.Histograms.Where(h => h.Key.StartsWith("navislamia.packet")).OrderByDescending(h => h.Value.WorstP99).Take(10).ToList();
        if (packets.Count > 0)
        {
            r.AppendLine("Synchronous handling of the received frames, the ten slowest:");
            r.AppendLine();
            r.AppendLine("| Frame | n | typical p50 | p95 / p99 of the worst second (ms) |");
            r.AppendLine("|---|---:|---:|---|");
            foreach (var (key, h) in packets)
                r.AppendLine($"| {Tag(key)} | {h.Count} | {N(h.TypicalP50, "0.000")} | {N(h.WorstP95, "0.00")} / {N(h.WorstP99, "0.00")} |");
            r.AppendLine();
        }

        if (srv.Histograms.TryGetValue("navislamia.send.frames", out var frames) && frames.Count > 0)
            r.AppendLine($"Socket writes: {N(frames.Count / s.Seconds)} per second, {N(frames.TypicalP50, "0.#")} frame(s) per write at the median " +
                         $"(p95 {N(frames.WorstP95, "0.#")} in the worst second).");
        if (srv.Counters.TryGetValue("navislamia.send.bytes", out var bytes))
            r.AppendLine($"The server wrote {N(bytes / s.Seconds / 1024, "0.0")} KiB/s on its sockets; {N(srv.Counters.GetValueOrDefault("navislamia.receive.frames") / s.Seconds)} game frames received per second.");
        r.AppendLine();
    }

    private static string Tag(string key)
    {
        var start = key.IndexOf('[');
        if (start < 0) return key;
        var tag = key[(start + 1)..^1];
        var eq = tag.IndexOf('=');
        return eq < 0 ? tag : tag[(eq + 1)..];
    }

    private static string Label(string key) =>
        key.StartsWith("navislamia.send.delay") ? "Send delay (queue → socket)"
        : key.Contains("op=objects") ? "Object visibility (NPCs, monsters, props, items)"
        : key.Contains("op=players") ? "Player visibility (a walk's broadcast)"
        : key;

    private static IEnumerable<string> Findings(StageResult s)
    {
        if (s.InWorld < s.Target) yield return $"{s.Target - s.InWorld} bot(s) out of the world at the end of the stage (see the problems).";
        if (s.MoveEcho.Count > 0 && s.MoveEcho.P95 > 100) yield return $"slow walk echo: p95 {s.MoveEcho.P95:0} ms.";
        if (s.ChatEcho.Count > 0 && s.ChatEcho.P95 > 100) yield return $"slow chat echo: p95 {s.ChatEcho.P95:0} ms.";
        if (s.PartyChatEcho.Count > 0 && s.PartyChatEcho.P95 > 100) yield return $"slow party chat echo: p95 {s.PartyChatEcho.P95:0} ms.";
        if (s.WorldEntry.Count > 0 && s.WorldEntry.P95 > 2000) yield return $"slow world entry: p95 {s.WorldEntry.P95:0} ms.";
        if (s.Counters.MovesSent > 0 && s.Counters.MovesLost * 100.0 / s.Counters.MovesSent > 1)
            yield return $"{s.Counters.MovesLost} walks out of {s.Counters.MovesSent} without an echo within 5 s.";
        if (s.Server is not { } srv) yield break;

        if (srv.CpuSamples.Count > 0 && srv.CpuSamples.Max() > 80) yield return $"server CPU at {srv.CpuSamples.Max():0} %.";
        if (srv.ContentionMs / s.Seconds > 50) yield return $"lock wait: {srv.ContentionMs / s.Seconds:0} ms per second.";
        if (srv.Runtime.GetValueOrDefault("threadpool-queue-length") is { Count: > 0 } queue && queue.Max() > 100)
            yield return $"thread pool queue up to {queue.Max():0} items.";
        foreach (var (key, h) in srv.Histograms.Where(h => h.Key.StartsWith("navislamia.tick.duration")))
        {
            var loop = Tag(key);
            if (LoopBudgetMs.TryGetValue(loop, out var budget) && h.WorstP99 > budget)
                yield return $"the \"{loop}\" loop exceeds its interval ({h.WorstP99:0} ms for {budget:0} ms).";
        }

        if (srv.Histograms.FirstOrDefault(h => h.Key.StartsWith("navislamia.send.delay")).Value is { WorstP99: > 50 } send)
            yield return $"server send delay: p99 {send.WorstP99:0} ms in the worst second.";
    }
}
