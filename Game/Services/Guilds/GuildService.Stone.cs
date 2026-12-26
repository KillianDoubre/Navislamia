using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Navislamia.Configuration.Options;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Game;
using Serilog;

namespace Navislamia.Game.Services.Guilds;

/// <summary>The stone at a dungeon's entrance (<c>show_dungeon_stone</c>): who holds it, who asked for a raid, and the request itself.</summary>
public sealed partial class GuildService
{
    /// <summary><c>TS_SC_DIALOG::TYPE_DUNGEON_STONE</c>.</summary>
    public const int StoneDialogType = 1;

    private const string RaidRefused = "@636", CancelRefused = "@641", ConfirmCancel = "@12036";

    /// <summary><c>DungeonManager::STATUS_*</c>.</summary>
    private enum StoneStatus { Raid = 1, BeforeSiege = 2, Siege = 3, AfterSiege = 4 }

    public static bool IsStoneFunction(string function) => function is "request_dungeon_raid" or "cancel_dungeon_raid";

    public (int X, int Y)? SiegeRespawn(GameClient client) => _runtime.RespawnPoint(client.ConnectionInfo);

    public async Task ShowDungeonStoneAsync(GameClient client, uint propHandle, int dungeonId)
    {
        if (!_catalog.Dungeons.TryGetValue(dungeonId, out var dungeon) || dungeon.Kind != 0) return;
        var info = client.ConnectionInfo;
        var handle = info.CharacterHandle; var name = info.CharacterName;
        await _gate.WaitAsync();
        try
        {
            if (!Current(client, handle, name)) return;
            await using var db = new TelecasterContext(_options);
            var week = Week;
            var state = await db.Dungeons.AsNoTracking().SingleOrDefaultAsync(d => d.Id == dungeonId);
            var records = await db.GuildRaids.AsNoTracking().Where(r => r.DungeonId == dungeonId && r.Week == week)
                .ToDictionaryAsync(r => r.GuildId);
            var owner = state?.OwnerGuildId ?? 0;

            string ownerLine = string.Empty;
            var registered = new StringBuilder();
            var count = 0;
            foreach (var guild in await db.Guilds.AsNoTracking().Where(g => g.Id == owner || g.DungeonId == dungeonId)
                         .OrderBy(g => g.Id).ToArrayAsync())
            {
                var line = await StoneLineAsync(db, guild) + $"{records.GetValueOrDefault(guild.Id)?.BestTime ?? 0}|";
                if (guild.Id == owner) { ownerLine = line; continue; }
                registered.Append(line);
                count++;
            }

            var siege = await db.GuildSieges.AsNoTracking().SingleOrDefaultAsync(s => s.DungeonId == dungeonId && s.Week == week);
            var status = Open(dungeon, false) ? StoneStatus.Raid
                : siege is { FinishedAt: null } && Open(dungeon, true) ? StoneStatus.Siege
                : siege?.FinishedAt is not null || _time.GetUtcNow() > Deadline(week, dungeon.SiegeClose) ? StoneStatus.AfterSiege
                : StoneStatus.BeforeSiege;

            // A button that does nothing carries a single space.
            string request = " ", cancel = " ";
            var member = await db.Characters.AsNoTracking().SingleOrDefaultAsync(c => c.Id == handle && c.CharacterName == name);
            var own = member?.GuildId is > 0 ? await db.Guilds.AsNoTracking().SingleOrDefaultAsync(g => g.Id == member.GuildId) : null;
            if (own is not null && await EffectiveAsync(db, own) == own.Id && own.Id != owner && status == StoneStatus.Raid
                && GuildRules.Permitted(own, member, GuildPermissions.RequestDungeonRaid | GuildPermissions.AttackTeamCreate))
            {
                if (own.DungeonId is > 0)
                {
                    if (own.DungeonId == dungeonId && records.GetValueOrDefault(own.Id) is { StartedAt: null, LastCompletedAt: null })
                        cancel = "request_dungeon_raid( 0 )";
                }
                else if (info.CharacterLevel >= dungeon.Level - GuildRules.RaidRequestLevelGap && own.DungeonBlockTime <= UnixNow)
                {
                    request = $"request_dungeon_raid( {dungeonId} )";
                }
            }

            var menu = new List<NpcDialogMenuEntry>
            {
                new() { Label = "REQUEST", Trigger = request }, new() { Label = "CANCEL", Trigger = cancel },
                new() { Label = "MANAGE", Trigger = " " }
            };
            lock (info.NpcVisibilityLock)
            {
                info.ClearNpcDialog();
                info.NpcDialogHandle = propHandle;
                foreach (var entry in menu.Where(m => m.Trigger != " ")) info.NpcDialogTriggers.Add(entry.Trigger);
                client.Connection.Send(GameNpcDialogPackets.BuildDialog(propHandle,
                    $"{dungeonId}|{count}|{state?.TaxRate ?? 1}|{(int)status}|{ownerLine}", registered.ToString(), menu, StoneDialogType));
            }
        }
        catch (Exception exception) { Log.Error(exception, "Dungeon stone {Dungeon} failed for {Character}", dungeonId, name); }
        finally { _gate.Release(); }
    }

    /// <summary><c>guild|leader|alliance|members|</c>, the alliance's own when the guild leads one.</summary>
    private static async Task<string> StoneLineAsync(TelecasterContext db, GuildEntity guild)
    {
        var alliance = guild.AllianceId is > 0 ? await db.Alliances.AsNoTracking().SingleOrDefaultAsync(a => a.Id == guild.AllianceId) : null;
        var lead = alliance is null || alliance.LeadGuildId == guild.Id ? guild
            : await db.Guilds.AsNoTracking().SingleOrDefaultAsync(g => g.Id == alliance.LeadGuildId) ?? guild;
        var leader = await db.Characters.Where(c => c.Id == lead.LeaderId).Select(c => c.CharacterName).FirstOrDefaultAsync();
        var members = alliance is null
            ? await db.Characters.CountAsync(c => c.GuildId == guild.Id)
            : await db.Characters.CountAsync(c => db.Guilds.Any(g => g.Id == c.GuildId && g.AllianceId == alliance.Id));
        return $"{alliance?.Name ?? guild.Name}|{leader}|{(alliance is null ? 0 : 1)}|{members}|";
    }

    /// <summary><c>request_dungeon_raid(dungeon)</c>; 0 cancels, asking first when it disbands an attack team.</summary>
    public async Task RequestDungeonRaidAsync(GameClient client, int dungeonId)
    {
        if (dungeonId == 0)
        {
            if (_teams.Values.Any(t => t.EffectiveGuild == EffectiveGuild(client.ConnectionInfo.GuildId)))
                ScriptWindows.Show(client, "confirm_window", ConfirmCancel, "cancel_dungeon_raid(0)");
            else
                await CancelDungeonRaidAsync(client);
            return;
        }

        if (!await RunCommandAsync(client, $"/graid {dungeonId}", quiet: true))
            StoneNotice(client, RaidRefused);
    }

    public async Task CancelDungeonRaidAsync(GameClient client)
    {
        if (!await RunCommandAsync(client, "/graidcancel", quiet: true))
            StoneNotice(client, CancelRefused);
    }

    private static void StoneNotice(GameClient client, string text) =>
        client.Connection.Send(GameChatPackets.BuildChat("@NOTICE", (byte)ChatType.Notice, text));

    private void AnnounceRaid(GuildEntity guild, string line, int dungeonId) =>
        Broadcast(guild.Id, $"{line}\v#@guild_name@#\v{guild.Name}\v#@dungeon_name@#\v@{GuildRules.DungeonNames + dungeonId}");
}
