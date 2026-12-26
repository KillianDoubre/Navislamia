using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Navislamia.Configuration.Options;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Auction;
using Navislamia.Game.Services.GmCommands;
using Navislamia.Game.Services.Interfaces;
using Navislamia.Game.Services.Stats;
using Serilog;

namespace Navislamia.Game.Services.WorldEvents;

public interface IWorldEventService
{
    WorldEventBook Book { get; }

    /// <summary>Puts a state on every player, now and at each entry. False when it does not exist or already runs at this level or a higher one.</summary>
    bool AddState(int stateId, int level);

    bool RemoveState(int stateId);

    /// <summary>A state for a time on everybody in the game, creatures included (<c>add_state_to_all</c>'s world buff).</summary>
    int GiveWorldState(int stateId, int level, uint durationTicks);

    /// <summary>The loot of a dungeon's monsters for a time, 1 to end it. False when there is no such dungeon.</summary>
    bool SetDungeonRate(int dungeonId, double rate, TimeSpan duration);

    /// <summary><c>DB_Login</c>: the running event states of a player who comes in.</summary>
    void OnWorldEntry(GameClient client);
}

/// <summary>What the events of <see cref="WorldEventBook"/> do to the players: their states, and the gifts.</summary>
public sealed class WorldEventService : IWorldEventService
{
    /// <summary>"#@skill_name@# for everyone!" and "Bye Bye #@skill_name@# !".</summary>
    private const int StateBegins = 444, StateEnds = 445;

    private readonly ILogger _logger = Log.ForContext<WorldEventService>();
    private readonly ISkillCastService _casts;
    private readonly IStateCatalog _states;
    private readonly IPlayerVisibilityService _players;
    private readonly ICharacterService _characters;
    private readonly EventItemNotice _notice;
    private readonly Dungeons.DungeonCatalog _dungeons;
    private readonly Random _random;
    private int _giving;

    public WorldEventService(WorldEventBook book, ISkillCastService casts, IStateCatalog states,
        IPlayerVisibilityService players, ICharacterService characters, EventItemNotice notice = null,
        Dungeons.DungeonCatalog dungeons = null, Random random = null)
    {
        _dungeons = dungeons;
        Book = book;
        _casts = casts;
        _states = states;
        _players = players;
        _characters = characters;
        _notice = notice;
        _random = random ?? Random.Shared;
    }

    public WorldEventBook Book { get; }

    private GameClient[] InGame => _players.Registry.Online.Where(client => client.ConnectionInfo.CharacterHandle != 0).ToArray();

    public bool AddState(int stateId, int level)
    {
        if (level < 1 || !_states.Exists(stateId) || Book.AddState(stateId, level) is null) return false;
        var players = InGame;
        foreach (var player in players) _casts.ApplyPermanentState(player, stateId, level);
        GmCommandService.Broadcast("@NOTICE", StateLine(StateBegins, stateId), players);
        return true;
    }

    public bool RemoveState(int stateId)
    {
        if (!Book.RemoveState(stateId)) return false;
        var players = InGame;
        foreach (var player in players) _casts.RemoveState(player, stateId);
        GmCommandService.Broadcast("@NOTICE", StateLine(StateEnds, stateId), players);
        return true;
    }

    public int GiveWorldState(int stateId, int level, uint durationTicks)
    {
        if (level < 1 || !_states.Exists(stateId)) return 0;
        var players = InGame;
        foreach (var player in players) _casts.ApplyWorldState(player, stateId, level, durationTicks);
        return players.Length;
    }

    public bool SetDungeonRate(int dungeonId, double rate, TimeSpan duration)
    {
        if (_dungeons?.Dungeons.ContainsKey(dungeonId) != true && _dungeons?.Instances.ContainsKey(dungeonId) != true) return false;
        Book.SetDungeonRate(dungeonId, rate, duration);
        return true;
    }

    public void OnWorldEntry(GameClient client)
    {
        foreach (var state in Book.States) _casts.ApplyPermanentState(client, state.StateId, state.Level);
    }

    private string StateLine(int text, int stateId) => $"@{text}\v#@skill_name@#\v" + (_states.NameIdOf(stateId) is var name and > 0
        ? $"@{name}" : stateId.ToString(System.Globalization.CultureInfo.InvariantCulture));

    public void Start() => PeriodicLoop.Start("world-events", TimeSpan.FromSeconds(1), Tick);

    /// <summary>The last changes of the book, once the loops are stopped.</summary>
    public void Stop() => Book.Flush();

    public void Tick()
    {
        PeriodicLoop.Step("world-events", Book.Flush);
        if (Interlocked.CompareExchange(ref _giving, 1, 0) == 0) _ = GiveDueAsync();
    }

    /// <summary>
    /// The gift that is due goes to a player drawn among those in the game. The official server hands it to the player whose
    /// script calls <c>supply_event_item()</c>, and no script it was shipped with does.
    /// </summary>
    public async Task GiveDueAsync()
    {
        try
        {
            if (Book.Supplies.Count == 0) return;
            var players = InGame.Where(player => !player.ConnectionInfo.AutoUsed).ToArray();
            if (players.Length == 0 || Book.TakeSupply(_random) is not { } gift) return;
            var winner = players[_random.Next(players.Length)];
            var name = winner.ConnectionInfo.CharacterName;
            if (await _characters.AddEventItemAsync(name, gift.ItemCode, gift.Count) is not { } given) return;
            _logger.Information("Event gift: {count} x {item} to {character}", gift.Count, gift.ItemCode, name);
            foreach (var packet in GameCharacterPackets.BuildInventory(new[] { given })) winner.Connection.Send(packet);
            _notice?.Announce(name, gift.ItemCode, InGame, always: true);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "An event gift could not be given");
        }
        finally
        {
            Interlocked.Exchange(ref _giving, 0);
        }
    }
}

/// <summary>"Congratulations to … for winning a(n) …!" (<c>@955</c>), told to everybody in the game.</summary>
public sealed class EventItemNotice
{
    private readonly IAuctionCatalog _names;
    private readonly IOptionsMonitor<GameRuleOptions> _rules;

    public EventItemNotice(IAuctionCatalog names, IOptionsMonitor<GameRuleOptions> rules)
    {
        _names = names;
        _rules = rules;
    }

    /// <param name="always">A gift is always told; an event item picked up only under <c>GameRules:BroadcastEventItemPickup</c>.</param>
    public void Announce(string character, int itemCode, IEnumerable<GameClient> everyone, bool always = false)
    {
        if (!always && !_rules.CurrentValue.BroadcastEventItemPickup || !_names.TryGetItem(itemCode, out var item)) return;
        GmCommandService.Broadcast("@NOTICE", $"@955\v#@picker_name@#\v{character}\v#@item_name@#\v@{item.NameId}", everyone);
    }
}
