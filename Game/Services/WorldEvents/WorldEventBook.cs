using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Navislamia.Configuration.Options;
using Serilog;

namespace Navislamia.Game.Services.WorldEvents;

/// <summary>A state every player of the server carries (<c>add_event_state</c>).</summary>
public sealed record EventState(int StateId, int Level);

/// <summary>Items the monsters give away over a period: <see cref="Total"/> in all, spread from the start to the end.</summary>
public sealed class EventDrop
{
    public int Id { get; set; }
    public int ItemCode { get; set; }
    public long Total { get; set; }
    public long Left { get; set; }
    public DateTime StartsAt { get; set; }
    public DateTime EndsAt { get; set; }
}

/// <summary>Gifts handed to players at regular times: <see cref="Total"/> of them from the start to the end.</summary>
public sealed class EventSupply
{
    public int Id { get; set; }
    public int ItemCode { get; set; }
    public long Total { get; set; }
    public long Left { get; set; }
    public int MinCount { get; set; } = 1;
    public int MaxCount { get; set; } = 1;
    public DateTime StartsAt { get; set; }
    public DateTime EndsAt { get; set; }
}

/// <summary>A dungeon whose monsters drop more until <see cref="EndsAt"/>.</summary>
public sealed record EventDungeonRate(int DungeonId, double Rate, DateTime EndsAt);

/// <summary>
/// The events an operator runs: the official <c>StructEventItemManager</c> (drops, supplies, dungeon drop rates, there in the
/// <c>EventItemDropInfo</c>, <c>EventItemSupplyInfo</c> and <c>EventDungeonDropRateInfo</c> tables) and the event states of
/// <c>StructPlayer</c>. Kept in a file next to the <c>/rate</c> events, so that a restart changes nothing.
/// <para>It depends on nothing but its options: the drops, the casts and the login all read it.</para>
/// </summary>
public sealed class WorldEventBook
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly ILogger _logger = Log.ForContext<WorldEventBook>();
    private readonly System.Threading.Lock _lock = new();
    private readonly Func<DateTime> _clock;
    private readonly string _path;
    private Data _data = new();
    private bool _dirty;

    private sealed class Data
    {
        public List<EventState> States { get; set; } = new();
        public List<EventDrop> Drops { get; set; } = new();
        public List<EventSupply> Supplies { get; set; } = new();
        public List<EventDungeonRate> DungeonRates { get; set; } = new();
        public int LastId { get; set; }
    }

    public WorldEventBook(IOptions<GameRuleOptions> rules) : this(rules?.Value?.WorldEventsPath, null) { }

    public WorldEventBook(string path, Func<DateTime> clock)
    {
        _path = path;
        _clock = clock ?? (() => DateTime.UtcNow);
        Load();
    }

    public IReadOnlyList<EventState> States { get { lock (_lock) return _data.States.ToArray(); } }
    public IReadOnlyList<EventDrop> Drops { get { lock (_lock) return _data.Drops.ToArray(); } }
    public IReadOnlyList<EventSupply> Supplies { get { lock (_lock) return _data.Supplies.ToArray(); } }
    public IReadOnlyList<EventDungeonRate> DungeonRates { get { lock (_lock) return _data.DungeonRates.ToArray(); } }

    public bool IsEventState(int stateId) { lock (_lock) return _data.States.Any(state => state.StateId == stateId); }

    /// <summary>
    /// <c>AddEventState</c>: one level at a time per state. A lower level than the running one is refused, the same one
    /// changes nothing; null then. The caller has checked that the state exists.
    /// </summary>
    public EventState AddState(int stateId, int level)
    {
        lock (_lock)
        {
            if (_data.States.FirstOrDefault(state => state.StateId == stateId) is { } running)
            {
                if (level <= running.Level) return null;
                _data.States.Remove(running);
            }

            var added = new EventState(stateId, level);
            _data.States.Add(added);
            Save();
            return added;
        }
    }

    public bool RemoveState(int stateId)
    {
        lock (_lock)
        {
            if (_data.States.RemoveAll(state => state.StateId == stateId) == 0) return false;
            Save();
            return true;
        }
    }

    public EventDrop AddDrop(int itemCode, long total, TimeSpan duration)
    {
        lock (_lock)
        {
            var now = _clock();
            var drop = new EventDrop
            {
                Id = ++_data.LastId, ItemCode = itemCode, Total = total, Left = total, StartsAt = now, EndsAt = now + duration
            };
            _data.Drops.Add(drop);
            Save();
            return drop;
        }
    }

    public EventSupply AddSupply(int itemCode, long total, TimeSpan duration, int minCount, int maxCount)
    {
        lock (_lock)
        {
            var now = _clock();
            var supply = new EventSupply
            {
                Id = ++_data.LastId, ItemCode = itemCode, Total = total, Left = total, StartsAt = now, EndsAt = now + duration,
                MinCount = minCount, MaxCount = maxCount
            };
            _data.Supplies.Add(supply);
            Save();
            return supply;
        }
    }

    /// <summary>Ends a drop before its time.</summary>
    public bool RemoveDrop(int id) => Remove(_data.Drops, drop => drop.Id == id);

    /// <summary>Ends a supply before its time.</summary>
    public bool RemoveSupply(int id) => Remove(_data.Supplies, supply => supply.Id == id);

    private bool Remove<T>(List<T> events, Predicate<T> which)
    {
        lock (_lock)
        {
            if (events.RemoveAll(which) == 0) return false;
            Save();
            return true;
        }
    }

    /// <summary>One rate per dungeon; a rate of 1 ends the event.</summary>
    public void SetDungeonRate(int dungeonId, double rate, TimeSpan duration)
    {
        lock (_lock)
        {
            _data.DungeonRates.RemoveAll(event_ => event_.DungeonId == dungeonId);
            if (rate != 1) _data.DungeonRates.Add(new EventDungeonRate(dungeonId, rate, _clock() + duration));
            Save();
        }
    }

    /// <summary><c>GetEventDungeonDropRate</c>: 1 without a running event.</summary>
    public double DungeonRate(int dungeonId)
    {
        if (dungeonId == 0) return 1;
        lock (_lock)
        {
            return _data.DungeonRates.FirstOrDefault(event_ => event_.DungeonId == dungeonId) is { } running
                && running.EndsAt > _clock() ? running.Rate : 1;
        }
    }

    /// <summary>
    /// <c>GetActiveDrop</c>, asked at each monster's death: the item it also drops, or 0. The items are spread over the
    /// period: what should have fallen by now and has not is what makes a drop likely, so that a quiet night is caught up
    /// with in the morning. Nothing falls any more once the period is over, whatever is left (the official ratio is 0 then).
    /// </summary>
    /// <param name="penalty">The loot factor of the kill: a monster far below its killer gives as little of this as of the rest.</param>
    public int TakeDrop(double penalty, Random random)
    {
        if (penalty <= 0) return 0;
        lock (_lock)
        {
            if (_data.Drops.Count == 0) return 0;
            var now = _clock();
            var due = new List<(EventDrop Drop, long Count)>();
            long dueTotal = 0, goalTotal = 0;
            foreach (var drop in _data.Drops)
            {
                var length = (drop.EndsAt - drop.StartsAt).TotalSeconds;
                if (drop.Left < 1 || drop.Total < 1 || drop.EndsAt <= now || length <= 0) continue;
                var goal = (long)((now - drop.StartsAt).TotalSeconds / length * drop.Total);
                var count = goal - (drop.Total - drop.Left);
                if (goal < 1 || count < 1) continue;
                due.Add((drop, count));
                dueTotal += count;
                goalTotal += goal;
            }

            if (dueTotal < 1 || random.NextDouble() >= dueTotal * penalty / goalTotal) return 0;
            var pick = random.NextInt64(dueTotal);
            foreach (var (drop, count) in due)
            {
                pick -= count;
                if (pick >= 0) continue;
                drop.Left--;
                _dirty = true;
                return drop.ItemCode;
            }

            return 0;
        }
    }

    /// <summary>
    /// <c>GetActiveSupply</c>: the gift that is due. The gifts of a supply are given at equal intervals; once its period is
    /// over, what is left is given one at a time.
    /// </summary>
    public (int ItemCode, int Count)? TakeSupply(Random random)
    {
        lock (_lock)
        {
            var now = _clock();
            foreach (var supply in _data.Supplies)
            {
                if (supply.StartsAt > now || supply.Left < 1) continue;
                var interval = (supply.EndsAt - supply.StartsAt) / (supply.Total + 1);
                if (supply.EndsAt > now && supply.StartsAt + interval * (supply.Total - supply.Left + 1) > now) continue;
                supply.Left--;
                _dirty = true;
                return (supply.ItemCode, random.Next(supply.MinCount, supply.MaxCount + 1));
            }

            return null;
        }
    }

    /// <summary>Forgets what is over and writes what the kills and gifts have counted since the last call.</summary>
    public void Flush()
    {
        lock (_lock)
        {
            var now = _clock();
            var over = _data.Drops.RemoveAll(drop => drop.Left < 1 || drop.EndsAt <= now)
                + _data.Supplies.RemoveAll(supply => supply.Left < 1)
                + _data.DungeonRates.RemoveAll(event_ => event_.EndsAt <= now);
            if (_dirty || over > 0) Save();
        }
    }

    private void Load()
    {
        if (string.IsNullOrWhiteSpace(_path) || !File.Exists(_path)) return;
        try
        {
            var data = JsonSerializer.Deserialize<Data>(File.ReadAllText(_path), JsonOptions) ?? new Data();
            data.States ??= new(); data.Drops ??= new(); data.Supplies ??= new(); data.DungeonRates ??= new();
            _data = data;
            _logger.Information("World events: {states} states, {drops} drops, {supplies} supplies, {rates} dungeon rates",
                data.States.Count, data.Drops.Count, data.Supplies.Count, data.DungeonRates.Count);
        }
        catch (Exception exception)
        {
            // A broken file must not stop the server, as for the rate events.
            _logger.Error(exception, "Could not read the world events from {path}; starting without any", _path);
        }
    }

    /// <summary>Written to a temporary file then moved, so a crash mid-write never leaves half a file.</summary>
    private void Save()
    {
        _dirty = false;
        if (string.IsNullOrWhiteSpace(_path)) return;
        try
        {
            var temporary = _path + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(_data, JsonOptions));
            File.Move(temporary, _path, overwrite: true);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not save the world events to {path}; they will not survive a restart", _path);
        }
    }
}
