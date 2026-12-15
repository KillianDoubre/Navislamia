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
        ["regeneration"] = 3000, ["autosave"] = 1000,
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
                     (o.Combat ? $"combat against the monsters within {N(o.HuntRange)} units ({N(o.AttackSeconds)} s per target)" : "no combat"));
        if (o.Crowd || o.PartySize > 1)
            r.AppendLine($"- Load: {(o.Crowd ? "crowd — every character created with the same race, on the same start point (each sees all the others)" : "bots spread over the three start points")}" +
                         (o.PartySize > 1 ? $", parties of {o.PartySize} (creation, invitations, party chat every ~{N(o.PartyChatInterval, "0.#")} s)" : ""));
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

            var t = s.Counters;
            r.AppendLine($"Traffic: {N(t.FramesReceived / s.Seconds)} frames/s and {N(t.BytesReceived / s.Seconds / 1024, "0.0")} KiB/s received by all the bots, " +
                         $"{N(t.FramesSent / s.Seconds)} frames/s sent. Walks {t.MovesSent} (no echo within 5 s: {t.MovesLost}), " +
                         $"chats {t.ChatsSent}, attacks {t.AttacksSent}, swings landed {t.SwingsLanded}, monsters killed {t.Kills}, deaths {t.Deaths}" +
                         (o.PartySize > 1 ? $", party joins {t.PartyJoins}, party chats {t.PartyChatsSent}." : "."));
            r.AppendLine();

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

    /// <summary>A profile alone, for <c>analyze-etw</c>.</summary>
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
                         : $"{p.Samples} samples of running managed code (EventPipe), ") +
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
