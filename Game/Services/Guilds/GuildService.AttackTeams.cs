using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Dungeons;

namespace Navislamia.Game.Services.Guilds;

public sealed partial class GuildService
{
    private sealed record AttackTeam(long PartyId, long EffectiveGuild, int DungeonId, int Type, long HeadParty);
    private readonly ConcurrentDictionary<long, AttackTeam> _teams = new();
    private readonly Dictionary<uint, Invitation> _teamInvitations = new();
    public async Task LoadAsync()
    {
        await _gate.WaitAsync();
        try
        {
            await using var db = new TelecasterContext(_options);
            await SyncAsync(db);
            _teams.Clear();
            // Official Community/PartyLoader.cpp:281-359, PartyManager.cpp:1452-1480.
            foreach (var party in _parties?.AttackParties() ?? Array.Empty<Party.DungeonParty>())
                _teams[party.Id] = new AttackTeam(party.Id, party.AttackGuild, party.DungeonId, party.Type, party.HeadParty);
        }
        finally { _gate.Release(); }
    }
    private bool TeamMatches(long party, long guild, int dungeon) => _teams.TryGetValue(party, out var team)
        && team.EffectiveGuild == guild && team.DungeonId == dungeon;
    public bool SameAttackTeam(GameClient first, GameClient second) => first.ConnectionInfo.PartyId is { } a
        && second.ConnectionInfo.PartyId is { } b && _teams.TryGetValue(a, out var one) && _teams.TryGetValue(b, out var two)
        && one.HeadParty == two.HeadParty;
    private void ClearTeams(int dungeon, long? guild = null)
    {
        foreach (var team in _teams.Values.Where(t => t.DungeonId == dungeon && (guild is null || t.EffectiveGuild == guild)).ToArray())
        { _parties?.DisbandAttackParty(team.PartyId); _teams.TryRemove(team.PartyId, out _); }
    }
    private async Task<bool> AttackTeamCommandAsync(TelecasterContext db, GameClient client, CharacterEntity member,
        GuildEntity guild, string command, string[] args, List<Action> notifications)
    {
        if (_parties is null || command is not ("rpcreate" or "rp_ginvite" or "rp_gjoin")) return false;

        // GameMessage.cpp onAttackTeamCreate, onAttackTeamInvite, onAttackTeamJoin: a refusal is a line of @RAID, whose
        // codes the client turns into its own messages.
        bool Refuse(string code)
        {
            client.Connection.Send(GameChatPackets.BuildChat("@RAID", (byte)ChatType.RaidSystem, code));
            return true;
        }

        if (command != "rp_ginvite")
        {
            if (_parties.DungeonParty(client) is not null) return Refuse("ERROR_ALREADY_PARTY_MEMBER");
            if (PlaceError(client) is { } place) return Refuse(place);
        }

        var effective = await EffectiveAsync(db, guild);
        var lead = await db.Guilds.SingleOrDefaultAsync(g => g.Id == effective);
        if (lead?.DungeonId is not > 0 || !_catalog.Dungeons.TryGetValue((int)lead.DungeonId.Value, out var dungeon))
            return Refuse("ERROR_NOT_RAID_GUILD");
        var raid = Open(dungeon, false);
        var type = raid ? 1 : 2;
        var state = await DungeonAsync(db, dungeon.Id);
        var max = Math.Max(1, raid ? dungeon.RaidParties : dungeon.GuildParties);
        if (command == "rpcreate")
        {
            if (args.Length != 1) return false;
            if (!GuildRules.Permitted(guild, member, GuildPermissions.AttackTeamCreate)) return Refuse("ERROR_NOT_GUILD_LEADER");
            // One completed raid a day.
            if (raid && await RaidedTodayAsync(db, effective, dungeon.Id)) return Refuse("ERROR_ALREADY_COMPLETE_RAID");
            if (_teams.Values.Any(t => t.EffectiveGuild == effective)) return Refuse("ERROR_ALREADY_PARTY_MEMBER");
            if (!GuildRules.ValidName(args[0])) return Refuse("INVALID_PARTY_NAME");
            if (raid ? state.OwnerGuildId == effective : !SiegeSide(dungeon, state, effective)) return Refuse("ERROR_NOT_SIEGE_TIME");
            // The refusal of the name itself, taken or banned, is the party's own.
            var id = _parties.CreateAttackParty(client, args[0], effective, type);
            if (id == 0) return true;
            _teams[id] = new AttackTeam(id, effective, dungeon.Id, type, id);
            _parties.LinkAttackParty(id, dungeon.Id, id, max);
            notifications.Add(() => Broadcast(guild.Id, $"@645\v#@guild_name@#\v{guild.Name}\v#@user_name@#\v{member.CharacterName}"));
            return true;
        }

        if (!raid && !SiegeSide(dungeon, state, effective)) return Refuse("ERROR_NOT_SIEGE_TIME");
        if (command == "rp_ginvite")
        {
            var party = _parties.DungeonParty(client);
            if (party is null || party.Leader != member.Id || !_teams.TryGetValue(party.Id, out var team) || team.HeadParty != party.Id
                || !GuildRules.Permitted(guild, member, GuildPermissions.AttackTeamCreate) || args.Length != 1) return false;
            var targetMember = await db.Characters.SingleOrDefaultAsync(c => c.CharacterName == args[0]);
            if (targetMember is null || !_players.TryResolveOnline((uint)targetMember.Id, out var live)) return false;
            var target = targetMember.GuildId is > 0 ? await db.Guilds.SingleOrDefaultAsync(g => g.Id == targetMember.GuildId) : null;
            if (target is null || await EffectiveAsync(db, target) != effective || _parties.DungeonParty(live) is not null)
                return Refuse("ERROR_TARGET_ANOTHER");
            if (PlaceError(live) is { } there) return Refuse(there.Replace("ERROR_IN_", "ERROR_TARGET_IN_"));
            if (live.ConnectionInfo.CharacterLevel < dungeon.Level - 40) return Refuse("ERROR_NOT_PROPER_LEVEL_FOR_DUNGEON");
            if (_teams.Values.Count(t => t.HeadParty == party.Id) >= max) return Refuse("ERROR_MAX");
            var invitation = new Invitation(live, client, party.Id, guild.Id, RandomNumberGenerator.GetInt32(1, int.MaxValue), _time.GetUtcNow().AddMinutes(2), (uint)member.Id, member.CharacterName);
            _teamInvitations[live.ConnectionInfo.CharacterHandle] = invitation;
            notifications.Add(() => live.Connection.Send(GameChatPackets.BuildChat("@RAID", (byte)ChatType.RaidSystem,
                $"RAID_GUILD_INVITE|{member.CharacterName}|{party.Name}|{party.Id}|{invitation.Token}|")));
            return true;
        }
        if (args.Length == 0 || !long.TryParse(args[0], out var head) || !_teams.ContainsKey(head)) return Refuse("ERROR_INVALID_PARTY");
        if (args.Length != 2 || !int.TryParse(args[1], out var token)
            || !_teamInvitations.TryGetValue((uint)member.Id, out var invited) || token != invited.Token
            || !ReferenceEquals(invited.Target, client) || invited.Group != head || invited.Expires < _time.GetUtcNow()
            || !Current(invited.Inviter, invited.InviterHandle, invited.InviterName)
            || !_teams.TryGetValue(head, out var leading) || leading.EffectiveGuild != effective || leading.Type != type
            || !GuildRules.Permitted(guild, member, GuildPermissions.AttackTeamJoin)) return Refuse("HAS_NO_AUTHORITY");
        if (_teams.Values.Count(t => t.HeadParty == head) >= max) return Refuse("ERROR_MAX");
        var newId = _parties.CreateLinkedAttackParty(client, head);
        if (newId == 0) return Refuse("CANT_JOIN");
        _teams[newId] = new AttackTeam(newId, effective, dungeon.Id, type, head);
        _parties.LinkAttackParty(newId, dungeon.Id, head, max);
        _teamInvitations.Remove((uint)member.Id);
        return true;
    }

    private string PlaceError(GameClient client) => _parties.AttackTeamPlaceError(client)
        ?? (_rooms.RoomOf(client) is { Key.Kind: DungeonRoomKind.Instance } ? "ERROR_IN_INSTANCE_DUNGEON" : null);

    /// <summary>Whether the guild defends or attacks this dungeon in a siege that has not closed this week.</summary>
    private bool SiegeSide(DungeonDefinition dungeon, DungeonEntity state, long effective) =>
        (state.OwnerGuildId == effective || state.RaidGuildId == effective) && _time.GetUtcNow() <= Deadline(Week, dungeon.SiegeClose);

    private async Task<bool> RaidedTodayAsync(TelecasterContext db, long guild, int dungeon)
    {
        var completed = await db.GuildRaids.Where(r => r.GuildId == guild && r.DungeonId == dungeon && r.Week == Week)
            .Select(r => r.LastCompletedAt).FirstOrDefaultAsync();
        return completed is { } at && TimeZoneInfo.ConvertTimeFromUtc(at, _zone).Date == TimeZoneInfo.ConvertTime(_time.GetUtcNow(), _zone).Date;
    }

    private void PruneTeams()
    {
        foreach (var team in _teams.Values)
            if (_parties?.AttackPartyExists(team.PartyId) != true) _teams.TryRemove(team.PartyId, out _);
    }
}
