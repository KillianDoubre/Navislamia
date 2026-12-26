using System.Collections.Concurrent;

namespace Navislamia.LoadTest;

public sealed class Counter
{
    private long _value;
    public long Value => Interlocked.Read(ref _value);
    public void Increment() => Interlocked.Increment(ref _value);
    public void Add(long amount) => Interlocked.Add(ref _value, amount);
}

/// <summary>Every sample of one latency, kept for exact percentiles (a run holds a few hundred thousand at most).</summary>
public sealed class Recorder
{
    private readonly System.Threading.Lock _lock = new();
    private List<double> _samples = new();
    private int _hold;

    public void Record(double ms)
    {
        lock (_lock) _samples.Add(ms);
    }

    /// <summary>The ramp is over: what follows is <see cref="Hold"/>.</summary>
    public void MarkHold()
    {
        lock (_lock) _hold = _samples.Count;
    }

    /// <summary>The samples since <see cref="MarkHold"/>, without taking them: call it before <see cref="Drain"/>.</summary>
    public Summary Hold()
    {
        lock (_lock) return Summary.Of(_samples.GetRange(_hold, _samples.Count - _hold));
    }

    /// <summary>Takes the samples recorded since the last call.</summary>
    public Summary Drain()
    {
        List<double> taken;
        lock (_lock)
        {
            taken = _samples;
            _samples = new List<double>();
            _hold = 0;
        }

        return Summary.Of(taken);
    }

    /// <summary>The samples since the last <see cref="Drain"/>, without taking them.</summary>
    public Summary Peek()
    {
        lock (_lock) return Summary.Of(new List<double>(_samples));
    }
}

public readonly record struct Summary(int Count, double P50, double P95, double P99, double Max)
{
    public static Summary Of(List<double> samples)
    {
        if (samples.Count == 0) return default;
        samples.Sort();
        double At(double q) => samples[Math.Min(samples.Count - 1, (int)Math.Ceiling(q * samples.Count) - 1)];
        return new Summary(samples.Count, At(0.50), At(0.95), At(0.99), samples[^1]);
    }

    public string Format() => Count == 0 ? "—" : $"{P50:0.0} / {P95:0.0} / {P99:0.0} / {Max:0.0}";
}

/// <summary>What a bot does besides walking, talking and swinging; each is one request of the client and its answer.</summary>
public enum BotAction
{
    Cast,
    Equip,
    SwapSet,
    UseItem,
    Drop,
    Take,
    Destroy,
    SortBag,
    MoveItem,
    Emotion,
    Whisper,
    Talk,
    Trade,
    Region
}

/// <summary>One gesture over the run: how often, how fast it is answered, and what the server refused.</summary>
public sealed class ActionStats
{
    public ActionStats(BotAction action) => Action = action;

    public BotAction Action { get; }
    public Counter Sent { get; } = new();

    /// <summary>No answer within 5 seconds.</summary>
    public Counter Lost { get; } = new();
    public Recorder Latency { get; } = new();

    /// <summary>Refusals by <c>ResultCode</c>. Some are the game's rules at work, a loot another player took first for one.</summary>
    public ConcurrentDictionary<int, long> Refused { get; } = new();

    private long _sent, _lost;

    public ActionSummary Take()
    {
        var refused = new Dictionary<int, long>();
        foreach (var code in Refused.Keys.ToList())
            if (Refused.TryRemove(code, out var count)) refused[code] = count;
        var (sent, lost) = (Sent.Value, Lost.Value);
        var hold = Latency.Hold();
        var summary = new ActionSummary(Action, sent - _sent, lost - _lost, Latency.Drain(), hold, refused);
        (_sent, _lost) = (sent, lost);
        return summary;
    }
}

public sealed record ActionSummary(BotAction Action, long Sent, long Lost, Summary Latency, Summary Hold,
    Dictionary<int, long> Refused);

/// <summary>What the bots measure: the server's answer times as a client sees them, traffic and failures.</summary>
public sealed class RunMetrics
{
    public readonly Recorder AuthLogin = new();
    public readonly Recorder WorldEntry = new();

    /// <summary>The loading test: the list of the lobby, the entry until its last frame, the way back with its save.</summary>
    public readonly Recorder Lobby = new();
    public readonly Recorder FullEntry = new();
    public readonly Recorder BackToLobby = new();
    public readonly Counter Loads = new();

    /// <summary>The inventory records received by these entries.</summary>
    public readonly Counter ItemsLoaded = new();

    public readonly Recorder MoveEcho = new();
    public readonly Recorder ChatEcho = new();
    public readonly Recorder AttackFirstSwing = new();
    public readonly Recorder PartyChatEcho = new();

    public readonly Counter FramesSent = new();
    public readonly Counter FramesReceived = new();
    public readonly Counter BytesReceived = new();
    public readonly Counter MovesSent = new();
    public readonly Counter MovesLost = new();
    public readonly Counter ChatsSent = new();
    public readonly Counter AttacksSent = new();
    public readonly Counter Kills = new();
    public readonly Counter SwingsLanded = new();
    public readonly Counter Deaths = new();
    public readonly Counter PartyJoins = new();
    public readonly Counter PartyChatsSent = new();
    public readonly Counter Warps = new();

    /// <summary>Monsters whose last hit was a skill's, among <see cref="Kills"/>.</summary>
    public readonly Counter SpellKills = new();

    /// <summary>One entry per gesture, indexed by <see cref="BotAction"/>.</summary>
    public readonly ActionStats[] Actions = Enum.GetValues<BotAction>().Select(action => new ActionStats(action)).ToArray();

    public ActionStats Of(BotAction action) => Actions[(int)action];

    private IEnumerable<Recorder> HeldRecorders =>
        new[] { MoveEcho, ChatEcho, AttackFirstSwing, PartyChatEcho, WorldEntry, Lobby, FullEntry, BackToLobby }.Concat(Actions.Select(a => a.Latency));

    /// <summary>The ramp is over: see <see cref="Recorder.Hold"/>.</summary>
    public void MarkHold()
    {
        foreach (var recorder in HeldRecorders) recorder.MarkHold();
    }

    private int _connecting;
    private int _inWorld;

    public int Connecting => Volatile.Read(ref _connecting);
    public int InWorld => Volatile.Read(ref _inWorld);

    public void BeginConnecting() => Interlocked.Increment(ref _connecting);
    public void EndConnecting() => Interlocked.Decrement(ref _connecting);
    public void EnterWorld() => Interlocked.Increment(ref _inWorld);
    public void LeaveWorld() => Interlocked.Decrement(ref _inWorld);

    /// <summary>Failures and refusals by kind ("login: timeout", "result 5 → 6"…).</summary>
    public readonly ConcurrentDictionary<string, long> Problems = new();

    public void Problem(string kind) => Problems.AddOrUpdate(kind, 1, (_, n) => n + 1);
}
