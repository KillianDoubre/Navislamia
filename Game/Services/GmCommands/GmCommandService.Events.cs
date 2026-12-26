using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Services.WorldEvents;

namespace Navislamia.Game.Services.GmCommands;

/// <summary>The events an operator runs (<see cref="WorldEventBook"/>) and the flag of the bots.</summary>
public partial class GmCommandService
{
    private async Task<bool> RunEventAsync(GameClient client, GmCommandDefinition definition, string[] args,
        IEnumerable<GameClient> everyone)
    {
        if (definition.Command is not (GmCommand.EventState or GmCommand.WorldState or GmCommand.EventDrop or GmCommand.EventSupply
            or GmCommand.DungeonRate or GmCommand.SetAutoUser)) return false;
        if (definition.Command == GmCommand.SetAutoUser)
        {
            await SetAutoUserAsync(client, definition, args, everyone);
            return true;
        }

        if (_worldEvents is null)
        {
            Reply(client, "No events on this server.");
            return true;
        }

        var understood = definition.Command switch
        {
            GmCommand.EventState => RunEventState(client, args),
            GmCommand.WorldState => RunWorldState(client, args),
            GmCommand.EventDrop => RunEventDrop(client, args),
            GmCommand.EventSupply => RunEventSupply(client, args),
            _ => RunDungeonRate(client, args)
        };
        if (!understood) Usage(client, definition);
        return true;
    }

    /// <summary><c>add_event_state</c> and <c>remove_event_state</c>: on every player until it is removed.</summary>
    private bool RunEventState(GameClient client, string[] args)
    {
        switch (args)
        {
            case []:
                var states = _worldEvents.Book.States;
                if (states.Count == 0) Reply(client, "No event state.");
                foreach (var running in states) Reply(client, $"State {running.StateId}, level {running.Level}.");
                return true;
            case ["add", var id, var level] when Whole(id, out var state) && Whole(level, out var stateLevel) && stateLevel <= ushort.MaxValue:
                Reply(client, !_stateCatalog.Exists((int)state) ? $"State {state} does not exist."
                    : _worldEvents.AddState((int)state, (int)stateLevel) ? $"State {state} is on every player."
                    : $"State {state} already runs at this level or a higher one.");
                return true;
            case ["remove", var id] when Whole(id, out var state):
                Reply(client, _worldEvents.RemoveState((int)state) ? $"State {state} is over." : $"State {state} is not an event's.");
                return true;
            default:
                return false;
        }
    }

    /// <summary>A state for a time on everybody in the game now, creatures included.</summary>
    private bool RunWorldState(GameClient client, string[] args)
    {
        if (args.Length != 3 || !Whole(args[0], out var state) || !Whole(args[1], out var level) || level > ushort.MaxValue
            || !GmCommandRules.TryParseDuration(args[2], out var duration)) return false;
        if (!_stateCatalog.Exists((int)state)) { Reply(client, $"State {state} does not exist."); return true; }
        var players = _worldEvents.GiveWorldState((int)state, (int)level, ServerClock.FromSeconds((int)duration.TotalSeconds));
        Reply(client, $"State {state} given to {players} players.");
        return true;
    }

    private bool RunEventDrop(GameClient client, string[] args)
    {
        switch (args)
        {
            case []:
                var drops = _worldEvents.Book.Drops;
                if (drops.Count == 0) Reply(client, "No event drop.");
                foreach (var drop in drops)
                    Reply(client, $"{drop.Id}: item {drop.ItemCode}, {drop.Left} of {drop.Total} left, until {drop.EndsAt:u}.");
                return true;
            case ["add", var item, var total, var time] when Whole(item, out var code) && Whole(total, out var count)
                && GmCommandRules.TryParseDuration(time, out var duration):
                if (!_itemCatalog.Contains(code)) { Reply(client, $"Item {code} does not exist."); return true; }
                Reply(client, $"Event drop {_worldEvents.Book.AddDrop((int)code, count, duration).Id} started.");
                return true;
            case ["remove", var id] when Whole(id, out var number):
                Reply(client, _worldEvents.Book.RemoveDrop((int)number) ? $"Event drop {number} is over." : $"No event drop {number}.");
                return true;
            default:
                return false;
        }
    }

    private bool RunEventSupply(GameClient client, string[] args)
    {
        switch (args)
        {
            case []:
                var supplies = _worldEvents.Book.Supplies;
                if (supplies.Count == 0) Reply(client, "No event gift.");
                foreach (var supply in supplies)
                    Reply(client, $"{supply.Id}: item {supply.ItemCode} x{supply.MinCount}-{supply.MaxCount}, {supply.Left} of {supply.Total} gifts left, until {supply.EndsAt:u}.");
                return true;
            case ["add", var item, var total, var time, .. var counts] when counts.Length <= 2 && Whole(item, out var code)
                && Whole(total, out var gifts) && GmCommandRules.TryParseDuration(time, out var duration):
                long min = 1;
                if (counts.Length > 0 && !Whole(counts[0], out min)) return false;
                var max = min;
                if (counts.Length > 1 && (!Whole(counts[1], out max) || max < min)) return false;
                if (!_itemCatalog.Contains(code)) { Reply(client, $"Item {code} does not exist."); return true; }
                Reply(client, $"Event gift {_worldEvents.Book.AddSupply((int)code, gifts, duration, (int)min, (int)max).Id} started.");
                return true;
            case ["remove", var id] when Whole(id, out var number):
                Reply(client, _worldEvents.Book.RemoveSupply((int)number) ? $"Event gift {number} is over." : $"No event gift {number}.");
                return true;
            default:
                return false;
        }
    }

    private bool RunDungeonRate(GameClient client, string[] args)
    {
        if (args.Length == 0)
        {
            var rates = _worldEvents.Book.DungeonRates;
            if (rates.Count == 0) Reply(client, "No dungeon rate.");
            foreach (var rate in rates)
                Reply(client, string.Create(CultureInfo.InvariantCulture, $"Dungeon {rate.DungeonId}: drops x{rate.Rate}, until {rate.EndsAt:u}."));
            return true;
        }

        if (args.Length != 3 || !Whole(args[0], out var dungeon)
            || !GmCommandRules.TryParseMultiplier(args[1], _rateService.MaxEventMultiplier, out var multiplier)
            || !GmCommandRules.TryParseDuration(args[2], out var duration)) return false;
        Reply(client, _worldEvents.SetDungeonRate((int)dungeon, multiplier, duration)
            ? string.Create(CultureInfo.InvariantCulture, $"Dungeon {dungeon}: drops x{multiplier}.")
            : $"Dungeon {dungeon} does not exist.");
        return true;
    }

    /// <summary>
    /// <c>set_auto_user( flag, name )</c>: 1 flags the character, and its account with it, as a bot's; 0 clears the whole
    /// account, which is what opens the way out of the Abyss.
    /// </summary>
    private async Task SetAutoUserAsync(GameClient client, GmCommandDefinition definition, string[] args,
        IEnumerable<GameClient> everyone)
    {
        if (args.Length != 2 || args[1] is not ("0" or "1")) { Usage(client, definition); return; }
        if (_jail is null) { Reply(client, "No jail on this server."); return; }
        var online = FindOnline(args[0], everyone);
        var character = online is null ? await _characterService.GetCharacterByNameAsync(args[0]) : null;
        var permission = online?.ConnectionInfo.CharacterPermission ?? character?.Permission;
        if (permission is null || !StaffRoles.CanTarget(client.ConnectionInfo.CharacterPermission, permission.Value))
        { Reply(client, "Player not found."); return; }
        var name = online?.ConnectionInfo.CharacterName ?? character.CharacterName;
        var flagged = args[1] == "1";
        Reply(client, !await _jail.SetAsync(online?.ConnectionInfo.AccountName ?? character.AccountName, name, flagged)
            ? "Player not found." : $"{name}: auto_user {(flagged ? 1 : 0)}.");
    }

    /// <summary>A positive whole number that fits an <see cref="int"/>.</summary>
    private static bool Whole(string text, out long value) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out value) && value is > 0 and <= int.MaxValue;
}
