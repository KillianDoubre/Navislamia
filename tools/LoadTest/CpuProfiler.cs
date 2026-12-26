using System.Diagnostics.Tracing;
using Microsoft.Diagnostics.NETCore.Client;
using Microsoft.Diagnostics.Symbols;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Etlx;
using Microsoft.Diagnostics.Tracing.EventPipe;
using Microsoft.Diagnostics.Tracing.Parsers;
using Microsoft.Diagnostics.Tracing.Parsers.Clr;
using Microsoft.Diagnostics.Tracing.Parsers.Kernel;
using Microsoft.Diagnostics.Tracing.Session;

namespace Navislamia.LoadTest;

/// <summary>
/// CPU sampling of the game server, two ways.
/// <list type="bullet">
/// <item><b>EventPipe</b> (<see cref="CaptureAsync"/>), no setting and no right needed: the runtime's sample profiler
/// takes every managed thread's stack each millisecond, and the JIT/loader events plus the rundown let TraceEvent name
/// each frame and map it to a source line through the server's own PDBs. It only sees managed code, and takes some
/// parked threads for running ones: see <see cref="IsParked"/>.</item>
/// <item><b>ETW</b> (<see cref="CaptureEtwAsync"/>, <c>--etw</c>), the full CPU: the kernel samples every processor
/// each millisecond with the whole stack — kernel, native runtime (GC, JIT, locks) and managed — exactly what PerfView
/// records. It needs an elevated (administrator) process; native frames are named from the Microsoft symbol server.</item>
/// </list>
/// The capture only writes a file while the bots play; the analysis — CPU heavy — runs after the run.
/// </summary>
public static class CpuProfiler
{
    private const string SampleProvider = "Microsoft-DotNETCore-SampleProfiler";
    private const string EtwSessionName = "NavislamiaLoadTest";

    private static readonly ClrTraceEventParser.Keywords ClrKeywords =
        ClrTraceEventParser.Keywords.Jit | ClrTraceEventParser.Keywords.Loader
        | ClrTraceEventParser.Keywords.JittedMethodILToNativeMap | ClrTraceEventParser.Keywords.NGen;

    /// <summary>Records <paramref name="duration"/> of EventPipe samples into <paramref name="path"/>.</summary>
    public static async Task<bool> CaptureAsync(int pid, TimeSpan duration, string path, CancellationToken token)
    {
        var providers = new[]
        {
            new EventPipeProvider(SampleProvider, EventLevel.Informational),
            new EventPipeProvider("Microsoft-Windows-DotNETRuntime", EventLevel.Verbose, (long)ClrKeywords),
        };

        try
        {
            var client = new DiagnosticsClient(pid);
            using var session = client.StartEventPipeSession(providers, requestRundown: true, circularBufferMB: 1024);
            await using var file = File.Create(path);
            var copy = session.EventStream.CopyToAsync(file, CancellationToken.None);
            await Delay(duration, token);

            // Stop asks the runtime for its rundown (every method still loaded, with its IL map), then ends the stream.
            await session.StopAsync(CancellationToken.None);
            await copy;
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Console.WriteLine($"Profile: capture failed ({exception.Message}).");
            return false;
        }
    }

    public static bool IsElevated => TraceEventSession.IsElevated() == true;

    /// <summary>
    /// Records <paramref name="duration"/> of kernel CPU samples with their stacks, plus the CLR events that name the
    /// managed frames (method loads during the window, then a rundown of every method already loaded). Writes
    /// <paramref name="path"/> and <c>.rundown.etl</c> next to it.
    /// </summary>
    public static async Task<bool> CaptureEtwAsync(int pid, TimeSpan duration, string path, CancellationToken token)
    {
        if (!IsElevated)
        {
            Console.WriteLine("ETW profile: the test must run as administrator (elevated) to read the kernel samples.");
            return false;
        }

        var rundownPath = Path.ChangeExtension(path, ".rundown.etl");
        try
        {
            // A session left behind by an interrupted run would make the new one fail.
            TraceEventSession.GetActiveSession(EtwSessionName)?.Stop(true);

            using (var session = new TraceEventSession(EtwSessionName, path) { StopOnDispose = true })
            {
                session.CpuSampleIntervalMSec = 1f;
                // Since Windows 8 a private session takes the kernel provider beside the user ones.
                session.EnableKernelProvider(
                    KernelTraceEventParser.Keywords.Profile | KernelTraceEventParser.Keywords.ImageLoad
                    | KernelTraceEventParser.Keywords.Process | KernelTraceEventParser.Keywords.Thread,
                    KernelTraceEventParser.Keywords.Profile);
                // The CLR events of the server only: every .NET process of the machine would otherwise write its own.
                session.EnableProvider(ClrTraceEventParser.ProviderGuid, TraceEventLevel.Verbose, (ulong)ClrKeywords,
                    new TraceEventProviderOptions { ProcessIDFilter = new List<int> { pid } });
                await Delay(duration, token);
            }

            using (var rundown = new TraceEventSession(EtwSessionName + "Rundown", rundownPath) { StopOnDispose = true })
            {
                rundown.EnableProvider(ClrRundownTraceEventParser.ProviderGuid, TraceEventLevel.Verbose,
                    (ulong)(ClrRundownTraceEventParser.Keywords.Default | ClrRundownTraceEventParser.Keywords.ForceEndRundown),
                    new TraceEventProviderOptions { ProcessIDFilter = new List<int> { pid } });
                await Task.Delay(TimeSpan.FromSeconds(5), CancellationToken.None);
            }

            return true;
        }
        catch (Exception exception)
        {
            Console.WriteLine($"ETW profile: capture failed ({exception.GetType().Name}: {exception.Message}).");
            return false;
        }
    }

    private static async Task Delay(TimeSpan duration, CancellationToken token)
    {
        try
        {
            await Task.Delay(duration, token);
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// The methods a thread sleeps in. The runtime tags part of these samples "managed", as if they ran: at 500 clients
    /// they were 40 to 70 % of the profile, where the kernel samples of the same load (ETW, running code only) give the
    /// thread pool's semaphore under 6 %. What it spins before it sleeps is lost with them.
    /// </summary>
    private static readonly string[] ParkingMethods =
    {
        "System.Threading.LowLevelLifoSemaphore.Wait", "System.Threading.LowLevelLifoSemaphore.WaitForSignal",
        "System.Threading.LowLevelLifoSemaphore.WaitAsWaiter", "System.Threading.LowLevelLifoSemaphore.Block",
        "System.Threading.LowLevelLifoSemaphore.WaitCore", "System.Threading.LowLevelLifoSemaphore.WaitNative",
        "System.Threading.WaitHandle.WaitOneNoCheck", "System.Threading.WaitHandle.WaitOne",
        "System.Threading.WaitHandle.WaitOneCore", "System.Threading.WaitHandle.WaitMultipleIgnoringSyncContext",
        "System.Threading.WaitHandle.WaitAnyMultiple", "System.Threading.Monitor.Wait",
        "System.Threading.Monitor.ObjWait", "System.Threading.Condition.Wait", "System.Threading.Thread.Sleep",
        "System.Threading.Thread.SleepInternal", "System.Threading.Thread.Join",
        "System.Threading.PortableThreadPool+IOCompletionPoller.Poll",
        "Interop+Kernel32.GetQueuedCompletionStatus", "Interop+Kernel32.GetQueuedCompletionStatusEx",
    };

    /// <summary>Whether the leaf of a stack is a wait: the thread was asleep, whatever the sample's type says.</summary>
    public static bool IsParked(string leafMethod)
    {
        var paren = leafMethod.IndexOf('(');
        var name = paren > 0 ? leafMethod[..paren] : leafMethod;
        return Array.IndexOf(ParkingMethods, name) >= 0;
    }

    /// <summary>Reads an EventPipe capture (managed code that is running only).</summary>
    public static ProfileResult Analyze(string label, string path, double seconds, string? symbolDirectory, int top = 25)
    {
        var etlx = TraceLog.CreateFromEventPipeDataFile(path);
        var result = new ProfileResult(label, path, seconds, "EventPipe");
        try
        {
            using var log = new TraceLog(etlx);
            using var symbols = NewSymbolReader(symbolDirectory, server: false);
            // External = blocked or in native code: a waiting thread is not CPU (PerfView's own approximation).
            Aggregate(result, log, symbols, data => data.ProviderName == SampleProvider
                && (data is not ClrThreadSampleTraceData sample || sample.Type == ClrThreadSampleType.Managed), top,
                dropParked: true);
        }
        finally
        {
            TryDelete(etlx);
        }

        return result;
    }

    /// <summary>
    /// Reads an ETW capture: every CPU sample of the server process, whatever the code it was in. Native modules that
    /// weigh are named from the Microsoft symbol server (cached in <c>%TEMP%\NavislamiaSymbols</c>).
    /// </summary>
    public static ProfileResult AnalyzeEtw(string label, string path, double seconds, int pid, string? symbolDirectory,
        int top = 25)
    {
        // One file for TraceLog: the samples and the rundown merged, with the image identities the native symbols need
        // (KernelTraceControl, shipped with TraceEvent). TraceLog over a multi-file source fails in TraceEvent 3.2.8.
        var rundownPath = Path.ChangeExtension(path, ".rundown.etl");
        var merged = Path.ChangeExtension(path, ".merged.etl");
        if (!File.Exists(merged))
            TraceEventSession.Merge(File.Exists(rundownPath) ? new[] { path, rundownPath } : new[] { path }, merged);
        var etlx = Path.ChangeExtension(path, ".etlx");
        TraceLog.CreateFromEventTraceLogFile(merged, etlx, new TraceLogOptions { ConversionLog = TextWriter.Null });

        var result = new ProfileResult(label, path, seconds, "ETW");
        try
        {
            using var log = new TraceLog(etlx);
            using var symbols = NewSymbolReader(symbolDirectory, server: true);
            bool IsSample(TraceEvent data) => data is SampledProfileTraceData && data.ProcessID == pid;

            // The native modules worth naming: those the stacks of the server's samples run through most.
            var weight = new Dictionary<TraceModuleFile, long>();
            foreach (var data in log.Events)
            {
                if (!IsSample(data)) continue;
                for (var s = data.CallStack(); s is not null; s = s.Caller)
                {
                    var file = s.CodeAddress.ModuleFile;
                    if (file is null || s.CodeAddress.Method is not null) continue;
                    weight[file] = weight.GetValueOrDefault(file) + 1;
                }
            }

            foreach (var (file, _) in weight.OrderByDescending(w => w.Value).Take(12))
            {
                try
                {
                    log.CodeAddresses.LookupSymbolsForModule(symbols, file);
                }
                catch (Exception exception)
                {
                    Console.WriteLine($"  symbols of {file.Name} unavailable ({exception.Message})");
                }
            }

            Aggregate(result, log, symbols, IsSample, top);
        }
        finally
        {
            TryDelete(etlx);
        }

        return result;
    }

    private static SymbolReader NewSymbolReader(string? symbolDirectory, bool server)
    {
        var path = symbolDirectory ?? string.Empty;
        if (server)
        {
            var cache = Path.Combine(Path.GetTempPath(), "NavislamiaSymbols");
            path = $"{path};SRV*{cache}*https://msdl.microsoft.com/download/symbols";
        }

        return new SymbolReader(TextWriter.Null, path) { SecurityCheck = _ => true };
    }

    /// <summary>
    /// Hot lines (the first frame of the server's own code from the leaf, as file:line), self and inclusive time per
    /// method, time per module, the hottest paths through the server's code, and a folded-stack file next to the trace
    /// for a flame graph (speedscope.app, or flamegraph.pl).
    /// </summary>
    private static void Aggregate(ProfileResult result, TraceLog log, SymbolReader symbols, Func<TraceEvent, bool> isSample,
        int top, bool dropParked = false)
    {
        var lineCache = new Dictionary<CodeAddressIndex, string>();
        var hotLines = new Dictionary<string, Hot>();
        var self = new Dictionary<string, long>();
        var inclusive = new Dictionary<string, long>();
        var modules = new Dictionary<string, long>();
        var paths = new Dictionary<string, long>();
        var folded = new Dictionary<string, long>();
        var frames = new List<TraceCodeAddress>(64);
        var seen = new HashSet<string>();

        foreach (var data in log.Events)
        {
            if (!isSample(data)) continue;

            var stack = data.CallStack();
            if (stack is null) continue;
            frames.Clear();
            for (var s = stack; s is not null; s = s.Caller) frames.Add(s.CodeAddress);
            if (frames.Count == 0) continue;

            var leafName = Name(frames[0]);
            if (dropParked && IsParked(leafName))
            {
                result.ParkedSamples++;
                continue;
            }

            result.Samples++;
            self[leafName] = self.GetValueOrDefault(leafName) + 1;
            var module = ModuleOf(frames[0]);
            modules[module] = modules.GetValueOrDefault(module) + 1;

            seen.Clear();
            var ownIndex = -1;
            for (var i = 0; i < frames.Count; i++)
            {
                if (!IsOwn(frames[i])) continue;
                if (ownIndex < 0) ownIndex = i;
                var method = Name(frames[i]);
                if (seen.Add(method)) inclusive[method] = inclusive.GetValueOrDefault(method) + 1;
            }

            if (ownIndex >= 0)
            {
                result.OwnSamples++;
                var address = frames[ownIndex];
                if (!lineCache.TryGetValue(address.CodeAddressIndex, out var line))
                    lineCache[address.CodeAddressIndex] = line = Line(address, symbols);
                var hot = hotLines.TryGetValue(line, out var h) ? h : hotLines[line] = new Hot(Name(address));
                hot.Count++;
                if (ownIndex > 0) hot.Callees[leafName] = hot.Callees.GetValueOrDefault(leafName) + 1;

                // The server's own frames, root first, a recursion collapsed to one step.
                var steps = new List<string>();
                for (var i = frames.Count - 1; i >= 0; i--)
                {
                    if (!IsOwn(frames[i])) continue;
                    var step = Short(frames[i]);
                    if (steps.Count == 0 || steps[^1] != step) steps.Add(step);
                }

                var key = string.Join(" → ", steps);
                paths[key] = paths.GetValueOrDefault(key) + 1;
            }

            var all = new List<string>(frames.Count);
            for (var i = frames.Count - 1; i >= 0; i--) all.Add(Name(frames[i]).Replace(';', ','));
            var foldedKey = string.Join(';', all);
            folded[foldedKey] = folded.GetValueOrDefault(foldedKey) + 1;
        }

        result.HotLines = hotLines.OrderByDescending(h => h.Value.Count).Take(top)
            .Select(h => new HotLine(h.Key, h.Value.Method, h.Value.Count,
                h.Value.Callees.OrderByDescending(c => c.Value).Take(3).Select(c => (c.Key, c.Value)).ToList()))
            .ToList();
        result.Self = self.OrderByDescending(m => m.Value).Take(top).Select(m => (m.Key, m.Value)).ToList();
        result.Inclusive = inclusive.OrderByDescending(m => m.Value).Take(top).Select(m => (m.Key, m.Value)).ToList();
        result.Modules = modules.OrderByDescending(m => m.Value).Take(15).Select(m => (m.Key, m.Value)).ToList();
        result.Paths = paths.OrderByDescending(p => p.Value).Take(15).Select(p => (p.Key, p.Value)).ToList();

        result.FoldedPath = Path.ChangeExtension(result.TracePath, ".folded");
        File.WriteAllLines(result.FoldedPath, folded.OrderByDescending(f => f.Value).Select(f => $"{f.Key} {f.Value}"));
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
    }

    /// <summary>The server's own code: every assembly of the solution sits under the <c>Navislamia</c> namespace.</summary>
    private static bool IsOwn(TraceCodeAddress address) =>
        address.FullMethodName?.StartsWith("Navislamia.", StringComparison.Ordinal) == true;

    private static string ModuleOf(TraceCodeAddress address) =>
        string.IsNullOrEmpty(address.ModuleName) ? "?" : address.ModuleName;

    private static string Name(TraceCodeAddress address)
    {
        var method = address.FullMethodName;
        if (!string.IsNullOrEmpty(method))
            return address.Method is null && !string.IsNullOrEmpty(address.ModuleName) && !method.Contains('!')
                ? $"{address.ModuleName}!{method}"
                : method;
        return $"{ModuleOf(address)}!0x{address.Address:x}";
    }

    /// <summary>Type.Method without namespace or signature, for a readable path.</summary>
    private static string Short(TraceCodeAddress address)
    {
        var name = Name(address);
        var paren = name.IndexOf('(');
        if (paren > 0) name = name[..paren];
        var parts = name.Split('.');
        return parts.Length >= 2 ? $"{parts[^2]}.{parts[^1]}" : name;
    }

    private static string Line(TraceCodeAddress address, SymbolReader symbols)
    {
        try
        {
            var source = address.GetSourceLine(symbols);
            if (source?.SourceFile?.BuildTimeFilePath is { } file && source.LineNumber > 0)
                return $"{Relative(file)}:{source.LineNumber}";
        }
        catch (Exception)
        {
            // A PDB that cannot be read: fall back to the method and its IL offset.
        }

        return $"{Short(address)} +IL_{Math.Max(0, address.ILOffset):x4}";
    }

    /// <summary>The path from the repository's root folders (Game/, DevConsole/…), whatever the build machine.</summary>
    private static string Relative(string file)
    {
        var normalized = file.Replace('\\', '/');
        foreach (var root in new[] { "/Game/", "/DevConsole/", "/AuthServer/", "/Configuration/" })
        {
            var at = normalized.LastIndexOf(root, StringComparison.OrdinalIgnoreCase);
            if (at >= 0) return normalized[(at + 1)..];
        }

        return Path.GetFileName(file);
    }

    private sealed class Hot
    {
        public Hot(string method) => Method = method;
        public string Method { get; }
        public long Count;
        public readonly Dictionary<string, long> Callees = new();
    }
}

/// <summary>A line of the server's code and the samples spent in it or in what it calls.</summary>
public sealed record HotLine(string Location, string Method, long Samples, List<(string Callee, long Samples)> TopCallees);

public sealed class ProfileResult
{
    public ProfileResult(string label, string tracePath, double seconds, string kind)
    {
        Label = label;
        TracePath = tracePath;
        Seconds = seconds;
        Kind = kind;
    }

    public string Label { get; }
    public string TracePath { get; }
    public double Seconds { get; }

    /// <summary>"EventPipe" (managed code running only) or "ETW" (every CPU sample of the process).</summary>
    public string Kind { get; }

    public string? FoldedPath { get; set; }

    /// <summary>Samples: one per millisecond of CPU (EventPipe: of managed code running; ETW: of anything).</summary>
    public long Samples { get; set; }

    /// <summary>EventPipe samples left out because their thread was asleep (<see cref="CpuProfiler.IsParked"/>).</summary>
    public long ParkedSamples { get; set; }

    /// <summary>Samples with at least one frame of the server's own code on the stack.</summary>
    public long OwnSamples { get; set; }

    public List<HotLine> HotLines { get; set; } = new();
    public List<(string Method, long Samples)> Self { get; set; } = new();
    public List<(string Method, long Samples)> Inclusive { get; set; } = new();
    public List<(string Module, long Samples)> Modules { get; set; } = new();
    public List<(string Path, long Samples)> Paths { get; set; } = new();
}
