using System.Diagnostics;
using System.Diagnostics.Tracing;
using Microsoft.Diagnostics.NETCore.Client;
using Microsoft.Diagnostics.Symbols;
using Microsoft.Diagnostics.Tracing.Etlx;
using Microsoft.Diagnostics.Tracing.EventPipe;
using Microsoft.Diagnostics.Tracing.Parsers;

namespace Navislamia.LoadTest;

/// <summary>
/// CPU sampling of the game server over EventPipe, with no setting on the server: the runtime's sample profiler takes
/// every managed thread's stack each millisecond, and the JIT/loader events (plus the rundown at the end) let TraceEvent
/// name each frame and map it to a source line through the server's own PDBs.
/// <para>
/// <see cref="CaptureAsync"/> only writes the <c>.nettrace</c> while the bots play; <see cref="Analyze"/> reads it after
/// the run, so the analysis — CPU heavy — never runs on the machine during a measured stage.
/// </para>
/// </summary>
public static class CpuProfiler
{
    private const string SampleProvider = "Microsoft-DotNETCore-SampleProfiler";

    /// <summary>Records <paramref name="duration"/> of samples into <paramref name="path"/>.</summary>
    public static async Task<bool> CaptureAsync(int pid, TimeSpan duration, string path, CancellationToken token)
    {
        var keywords = ClrTraceEventParser.Keywords.Jit | ClrTraceEventParser.Keywords.Loader
                       | ClrTraceEventParser.Keywords.JittedMethodILToNativeMap | ClrTraceEventParser.Keywords.NGen;
        var providers = new[]
        {
            new EventPipeProvider(SampleProvider, EventLevel.Informational),
            new EventPipeProvider("Microsoft-Windows-DotNETRuntime", EventLevel.Verbose, (long)keywords),
        };

        try
        {
            var client = new DiagnosticsClient(pid);
            using var session = client.StartEventPipeSession(providers, requestRundown: true, circularBufferMB: 1024);
            await using var file = File.Create(path);
            var copy = session.EventStream.CopyToAsync(file, CancellationToken.None);
            try
            {
                await Task.Delay(duration, token);
            }
            catch (OperationCanceledException)
            {
            }

            // Stop asks the runtime for its rundown (every method still loaded, with its IL map), then ends the stream.
            await session.StopAsync(CancellationToken.None);
            await copy;
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Console.WriteLine($"Profil : capture impossible ({exception.Message}).");
            return false;
        }
    }

    /// <summary>
    /// Reads a capture: hot lines (the first frame of the server's own code from the leaf, as file:line), self and
    /// inclusive time per method, the hottest paths through the server's code, and a folded-stack file next to the
    /// trace for a flame graph (speedscope.app, or flamegraph.pl).
    /// </summary>
    public static ProfileResult Analyze(string label, string path, double seconds, string? symbolDirectory, int top = 25)
    {
        var result = new ProfileResult(label, path, seconds);
        var etlx = TraceLog.CreateFromEventPipeDataFile(path);
        using var log = new TraceLog(etlx);
        using var symbols = new SymbolReader(TextWriter.Null, symbolDirectory ?? string.Empty)
        {
            SecurityCheck = _ => true,
        };

        var lineCache = new Dictionary<CodeAddressIndex, string>();
        var hotLines = new Dictionary<string, Hot>();
        var self = new Dictionary<string, long>();
        var inclusive = new Dictionary<string, long>();
        var paths = new Dictionary<string, long>();
        var folded = new Dictionary<string, long>();
        var frames = new List<TraceCodeAddress>(64);
        var seen = new HashSet<string>();

        foreach (var data in log.Events)
        {
            if (data.ProviderName != SampleProvider) continue;
            // External = blocked or in native code: a waiting thread is not CPU (PerfView's own approximation).
            if (data is ClrThreadSampleTraceData sample && sample.Type != ClrThreadSampleType.Managed) continue;

            var stack = data.CallStack();
            if (stack is null) continue;
            frames.Clear();
            for (var s = stack; s is not null; s = s.Caller) frames.Add(s.CodeAddress);
            if (frames.Count == 0) continue;

            result.Samples++;
            var leafName = Name(frames[0]);
            self[leafName] = self.GetValueOrDefault(leafName) + 1;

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
        result.Paths = paths.OrderByDescending(p => p.Value).Take(15).Select(p => (p.Key, p.Value)).ToList();

        result.FoldedPath = Path.ChangeExtension(path, ".folded");
        File.WriteAllLines(result.FoldedPath, folded.OrderByDescending(f => f.Value).Select(f => $"{f.Key} {f.Value}"));
        try
        {
            File.Delete(etlx);
        }
        catch (IOException)
        {
        }

        return result;
    }

    /// <summary>The server's own code: every assembly of the solution sits under the <c>Navislamia</c> namespace.</summary>
    private static bool IsOwn(TraceCodeAddress address) =>
        address.FullMethodName?.StartsWith("Navislamia.", StringComparison.Ordinal) == true;

    private static string Name(TraceCodeAddress address)
    {
        var method = address.FullMethodName;
        if (!string.IsNullOrEmpty(method)) return method;
        return $"{(string.IsNullOrEmpty(address.ModuleName) ? "?" : address.ModuleName)}!0x{address.Address:x}";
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
    public ProfileResult(string label, string tracePath, double seconds)
    {
        Label = label;
        TracePath = tracePath;
        Seconds = seconds;
    }

    public string Label { get; }
    public string TracePath { get; }
    public double Seconds { get; }
    public string? FoldedPath { get; set; }

    /// <summary>Managed samples (≈ milliseconds of CPU spent in managed code, the profiler samples each millisecond).</summary>
    public long Samples { get; set; }

    /// <summary>Samples with at least one frame of the server's own code on the stack.</summary>
    public long OwnSamples { get; set; }

    public List<HotLine> HotLines { get; set; } = new();
    public List<(string Method, long Samples)> Self { get; set; } = new();
    public List<(string Method, long Samples)> Inclusive { get; set; } = new();
    public List<(string Path, long Samples)> Paths { get; set; } = new();
}
