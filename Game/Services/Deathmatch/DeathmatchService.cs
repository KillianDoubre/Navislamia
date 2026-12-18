using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Dungeons;
using Navislamia.Game.Services.Huntaholic;
using Navislamia.Game.Services.Interfaces;
using Navislamia.Game.Services.Party;
using Navislamia.Game.Services.ReturnPoints;
using Navislamia.Game.Services.Stats;
using Serilog;

namespace Navislamia.Game.Services.Deathmatch;

public interface IDeathmatchService
{
    /// <summary><c>TM_CS_INSTANCE_GAME_ENTER</c> (4250) types 1 (ranked) and 2 (free).</summary>
    void InstanceGameEnter(GameClient client, int instanceGameType);

    /// <summary><c>TM_CS_INSTANCE_GAME_EXIT</c> (4251) while inside Deathmatch.</summary>
    void InstanceGameExit(GameClient client);

    /// <summary>Whether the character currently stands in a Deathmatch location (type 11).</summary>
    bool IsInDeathmatch(GameClient client);

    /// <summary>Whether (<paramref name="x"/>, <paramref name="y"/>) lies in a Deathmatch location (type 11).</summary>
    bool IsInDeathmatch(float x, float y);

    /// <summary>
    /// World entry (<c>DB_Login</c>): a character logged out inside Deathmatch goes back to where it entered from, or
    /// to its return point when that is not known, on layer 0; anywhere else the placement decided so far
    /// (<paramref name="x"/>, <paramref name="y"/>, <paramref name="layer"/>) is kept. Any
    /// <see cref="ItemUseFlag.UsableInOnlyDeathmatch"/> items are purged before the inventory is sent.
    /// </summary>
    Task<(float X, float Y, byte Layer)> PlaceAtLoginAsync(CharacterEntity character, float x, float y, byte layer,
        int returnX, int returnY);

    /// <summary>Removes <see cref="StateTimeType.EraseOnQuitDeathmatch"/> states left over at login.</summary>
    void PurgeStatesOnLogin(GameClient client);
}

/// <summary>
/// Official Deathmatch mode (Epic 7.3): <c>PendWarpToDeathmatch</c>, <c>ResurrectByDeathmatch</c>, zone state
/// isolation, free-for-all combat with 30% kill heal and <c>@9244</c> region broadcast, and persistent kill/death
/// counters served by <c>TM_SC_INSTANCE_GAME_SCORE_REQUEST</c> (4253).
/// </summary>
public sealed class DeathmatchService : IDeathmatchService, IDeathmatchEventListener
{
    private readonly ILogger _logger = Log.ForContext<DeathmatchService>();
    private readonly IDeathmatchCatalog _catalog;
    private readonly IHuntaholicCatalog _huntaholic;
    private readonly IWarpService _warp;
    private readonly ISkillCastService _casts;
    private readonly IPartyService _parties;
    private readonly IStatService _stats;
    private readonly ICharacterService _characters;
    private readonly IItemUseCatalog _useCatalog;
    private readonly IPlayerVisibilityService _players;
    private readonly Random _random;
    private readonly IWorldLocationService _locations;
    private readonly DungeonRooms _dungeonRooms;
    private readonly Channels.IChannelManager _channels;

    public DeathmatchService(
        IDeathmatchCatalog catalog,
        IWarpService warp,
        ISkillCastService casts,
        IPartyService parties,
        IStatService stats,
        ICharacterService characters,
        IItemUseCatalog useCatalog,
        IPlayerVisibilityService players,
        DeathmatchEvents events = null,
        IHuntaholicCatalog huntaholic = null,
        Random random = null,
        IWorldLocationService locations = null,
        DungeonRooms dungeonRooms = null,
        Channels.IChannelManager channels = null)
    {
        _channels = channels;
        _locations = locations;
        _dungeonRooms = dungeonRooms;
        _catalog = catalog;
        _warp = warp;
        _casts = casts;
        _parties = parties;
        _stats = stats;
        _characters = characters;
        _useCatalog = useCatalog;
        _players = players;
        _huntaholic = huntaholic;
        _random = random ?? Random.Shared;
        events?.Attach(this);
    }

    public bool IsInDeathmatch(GameClient client) =>
        client is not null && IsInDeathmatch(client.ConnectionInfo.X, client.ConnectionInfo.Y);

    public bool IsInDeathmatch(float x, float y) => _catalog.IsInDeathmatch(x, y);

    public bool OnIsInDeathmatch(GameClient client) => IsInDeathmatch(client);

    public bool OnIsInDeathmatch(float x, float y) => IsInDeathmatch(x, y);

    // ---- D1: 4250 / 4251 and instance skills 64816 / 64817 / 64827 ---------------------------------------------

    public void InstanceGameEnter(GameClient client, int instanceGameType)
    {
        const ushort id = (ushort)GamePackets.TM_CS_INSTANCE_GAME_ENTER;
        var result = CheckEnter(client, instanceGameType);
        if (result == ResultCode.Success)
        {
            _parties?.LeaveForInstanceGame(client);
            if (_parties is not null && _parties.PartyIdOf(client) != 0)
            {
                result = ResultCode.Unknown;
            }
            else
            {
                var skillId = DeathmatchRules.WarpSkillFor(instanceGameType);
                result = _casts.CastInstanceGameSkill(client, skillId) == ResultCode.Success
                    ? ResultCode.Success
                    : ResultCode.AccessDenied;
            }
        }

        client.SendResult(id, (ushort)result);
    }

    public void InstanceGameExit(GameClient client)
    {
        const ushort id = (ushort)GamePackets.TM_CS_INSTANCE_GAME_EXIT;
        var result = client.ConnectionInfo.CharacterHandle == 0
            ? ResultCode.NotExist
            : _casts.CastInstanceGameSkill(client, DeathmatchRules.ExitSkill) == ResultCode.Success
                ? ResultCode.Success
                : ResultCode.AccessDenied;
        client.SendResult(id, (ushort)result);
    }

    public ResultCode OnCheckInstanceSkill(GameClient client, int skillId)
    {
        if (skillId == DeathmatchRules.ExitSkill)
        {
            return IsInDeathmatch(client) ? ResultCode.Success : ResultCode.NotActable;
        }

        var type = DeathmatchRules.TypeOfWarpSkill(skillId);
        return type != 0 ? CheckEnter(client, type) : ResultCode.NotActable;
    }

    public ResultCode OnFireInstanceSkill(GameClient client, int skillId)
    {
        if (skillId == DeathmatchRules.ExitSkill)
        {
            if (!IsInDeathmatch(client)) return ResultCode.NotActable;
            WarpOut(client);
            return ResultCode.Success;
        }

        var type = DeathmatchRules.TypeOfWarpSkill(skillId);
        if (type == 0) return ResultCode.NotActable;
        var check = CheckEnter(client, type);
        if (check != ResultCode.Success) return check;

        var info = client.ConnectionInfo;
        if (!_catalog.TryGetZone(type, info.CharacterLevel, out var zone))
        {
            return ResultCode.NotEnoughLevel;
        }

        var spawn = DeathmatchRules.PickSpawn(zone, _random);
        info.DeathmatchType = type;

        // StoreCurrentStatesOnEnterInstanceGame: where the spell was cast is where the player comes back, after a
        // disconnection too.
        var (fromX, fromY) = info.PositionAt(ServerClock.Now);
        var entry = new ReturnPoint((int)fromX, (int)fromY);
        info.DeathmatchEntry = entry;
        _ = SaveEntrySafeAsync(info.CharacterName, entry);
        _warp.Warp(client, spawn.X, spawn.Y, _channels?.GetProperLayer(spawn.X, spawn.Y) ?? DeathmatchRules.ProperLayer(zone));
        return ResultCode.Success;
    }

    private ResultCode CheckEnter(GameClient client, int deathmatchType)
    {
        var info = client.ConnectionInfo;
        var locationType = _locations is not null && _locations.TryGet(info.LocationId, out var location)
            ? location.LocationType
            : (short)0;
        var room = _dungeonRooms?.RoomOf(client)?.Key.Kind;
        return DeathmatchRules.CheckEnter(new DeathmatchEntrySituation(
            InWorld: info.CharacterHandle != 0,
            InDeathmatch: IsInDeathmatch(info.X, info.Y),
            InHuntaholic: _huntaholic is not null && _huntaholic.GetHuntaholicId(info.X, info.Y) != 0,
            InSecretDungeon: locationType == DeathmatchRules.SecretDungeonLocationType,
            InInstanceDungeon: locationType == DeathmatchRules.InstanceDungeonLocationType
                || room == DungeonRoomKind.Instance,
            InSiegeOrRaid: IsInSiegeOrRaid(client) || IsAttackTeamInSiegeOrRaid(client),
            InAbaddon: info.LocationId == DeathmatchRules.AbaddonLocationId,
            Alive: info.CharacterHp > 0), deathmatchType, info.CharacterLevel, _catalog);
    }

    private bool IsInSiegeOrRaid(GameClient client) =>
        _dungeonRooms?.RoomOf(client)?.Key.Kind is DungeonRoomKind.Raid or DungeonRoomKind.Siege;

    /// <summary><c>PartyManager::IsSomeoneInSiegeOrRaidDungeon</c>: only the parties of an attack team count.</summary>
    private bool IsAttackTeamInSiegeOrRaid(GameClient client) =>
        _parties?.DungeonParty(client) is { Type: 1 or 2 } party && party.Online.Any(IsInSiegeOrRaid);

    private void WarpOut(GameClient client)
    {
        var info = client.ConnectionInfo;
        var (x, y) = info.DeathmatchEntry is { } entry ? (entry.X, entry.Y)
            : info.RespawnX > 0 && info.RespawnY > 0 ? (info.RespawnX, info.RespawnY)
            : ((float)HuntaholicDefaults.TownX, (float)HuntaholicDefaults.TownY);
        _warp.Warp(client, x, y, 0);
    }

    // ---- D2: zone entry / exit / login lifecycle ---------------------------------------------------------------

    public void OnBeforeWarp(GameClient client, float targetX, float targetY)
    {
        var info = client.ConnectionInfo;
        if (info.CharacterHandle == 0) return;
        var wasIn = IsInDeathmatch(info.X, info.Y);
        var goingIn = IsInDeathmatch(targetX, targetY);

        if (wasIn && !goingIn)
        {
            LeaveDeathmatch(client);
        }
    }

    public void OnAfterWarp(GameClient client, bool wasInDeathmatch, float targetX, float targetY)
    {
        var info = client.ConnectionInfo;
        if (info.CharacterHandle == 0) return;
        var nowIn = IsInDeathmatch(targetX, targetY);

        if (!wasInDeathmatch && nowIn)
        {
            EnterDeathmatch(client);
        }
    }

    private void EnterDeathmatch(GameClient client)
    {
        var info = client.ConnectionInfo;

        // StructPlayer (6809-6835): keep the current HP/MP, drop the erasable states for good, fill HP/MP, and grant
        // PROTECTING_FORCE_OF_BEGINNING (201085) for 20 seconds.
        info.DeathmatchEnterHp = info.CharacterHp;
        info.DeathmatchEnterMp = info.CharacterMp;
        _casts.RemoveStatesForDeathmatchEnter(client);

        var stats = _stats.Compute(info).Total;
        var maxHp = Math.Max(1, (int)stats.MaxHp);
        var maxMp = Math.Max(0, (int)stats.MaxMp);
        lock (info.ProgressLock)
        {
            info.CharacterHp = maxHp;
            info.CharacterMaxHp = maxHp;
            info.CharacterMp = maxMp;
        }

        client.SendVitalProperty(GameStatPackets.BuildProperty(info.CharacterHandle, "hp", maxHp));
        client.SendVitalProperty(GameStatPackets.BuildProperty(info.CharacterHandle, "mp", maxMp));
        _casts.ApplyState(client, DeathmatchRules.ProtectingStateId, 1, DeathmatchRules.ProtectingDurationTicks);
    }

    private void LeaveDeathmatch(GameClient client)
    {
        var info = client.ConnectionInfo;

        // StructPlayer (6836-6855): remove EraseOnQuitDeathmatch states, purge DM-only items, give the entry HP/MP back
        // (RestoreStatesOnLeaveInstanceGame, which restores nothing else) and forget the entry.
        _casts.RemoveStatesWithTimeFlag(client, StateTimeType.EraseOnQuitDeathmatch);
        _ = PurgeDeathmatchItemsAsync(client);

        if (info.DeathmatchEntry is not null)
        {
            info.DeathmatchEntry = null;
            _ = SaveEntrySafeAsync(info.CharacterName, null);
        }

        if (info.DeathmatchEnterHp >= 0 && info.DeathmatchEnterMp >= 0)
        {
            var stats = _stats.Compute(info).Total;
            var maxHp = Math.Max(1, (int)stats.MaxHp);
            var maxMp = Math.Max(0, (int)stats.MaxMp);
            var hp = Math.Clamp(info.DeathmatchEnterHp, 1, maxHp);
            var mp = Math.Clamp(info.DeathmatchEnterMp, 0, maxMp);
            info.DeathmatchEnterHp = -1;
            info.DeathmatchEnterMp = -1;
            lock (info.ProgressLock)
            {
                info.CharacterHp = hp;
                info.CharacterMaxHp = maxHp;
                info.CharacterMp = mp;
            }

            client.SendVitalProperty(GameStatPackets.BuildProperty(info.CharacterHandle, "hp", hp));
            client.SendVitalProperty(GameStatPackets.BuildProperty(info.CharacterHandle, "mp", mp));
        }

        info.DeathmatchType = 0;
    }

    private async Task PurgeDeathmatchItemsAsync(GameClient client)
    {
        var name = client.ConnectionInfo.CharacterName;
        if (string.IsNullOrEmpty(name) || _characters is null || _useCatalog is null) return;
        try
        {
            var removed = await _characters.RemoveItemsMatchingAsync(name, item =>
                ItemUseRules.HasFlag(_useCatalog.UseFlags((int)item.ItemResourceId), ItemUseFlag.UsableInOnlyDeathmatch));
            if (client.ConnectionInfo.CharacterName != name) return;
            foreach (var itemId in removed)
            {
                client.Connection.Send(GameCharacterPackets.BuildDestroyItem((uint)itemId));
            }
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not remove Deathmatch-only items for {name}", name);
        }
    }

    public async Task<(float X, float Y, byte Layer)> PlaceAtLoginAsync(CharacterEntity character, float x, float y,
        byte layer, int returnX, int returnY)
    {
        // DB_Login: the Deathmatch-only items go, whatever the place the character was saved in.
        if (_characters is not null && _useCatalog is not null && character.Items is { Count: > 0 })
        {
            var hasDmItems = character.Items.Any(item =>
                ItemUseRules.HasFlag(_useCatalog.UseFlags((int)item.ItemResourceId), ItemUseFlag.UsableInOnlyDeathmatch));
            if (hasDmItems)
            {
                var removed = await _characters.RemoveItemsMatchingAsync(character.CharacterName, item =>
                    ItemUseRules.HasFlag(_useCatalog.UseFlags((int)item.ItemResourceId), ItemUseFlag.UsableInOnlyDeathmatch));
                if (removed.Count > 0)
                {
                    var removedSet = removed.ToHashSet();
                    character.Items = character.Items.Where(item => !removedSet.Contains(item.Id)).ToList();
                }
            }
        }

        // GetPositionOnEnterInstanceGame: hx/hy when they were stored, else the return point. They are used once, and
        // forgotten when the character was saved elsewhere (a crash between the spell and the next save).
        var known = DeathmatchRules.TryReadEntry(character.FlagList, out var entry);
        if (known)
        {
            character.FlagList = DeathmatchRules.WriteEntry(character.FlagList, null);
            await SaveEntrySafeAsync(character.CharacterName, null);
        }

        if (!IsInDeathmatch(x, y)) return (x, y, layer);
        return known ? ((float)entry.X, (float)entry.Y, (byte)0) : ((float)returnX, (float)returnY, (byte)0);
    }

    public void PurgeStatesOnLogin(GameClient client)
    {
        _casts.RemoveStatesWithTimeFlag(client, StateTimeType.EraseOnQuitDeathmatch);
    }

    // ---- D3: kill handling (scores, 30% heal, @9244 broadcast) -------------------------------------------------

    public void OnPlayerKilled(GameClient killer, GameClient victim)
    {
        var killerInfo = killer.ConnectionInfo;
        var victimInfo = victim.ConnectionInfo;

        int kills, killerDeaths, victimKills, deaths;
        lock (killerInfo.ProgressLock)
        {
            kills = ++killerInfo.DeathmatchKills;
            killerDeaths = killerInfo.DeathmatchDeaths;
        }

        lock (victimInfo.ProgressLock)
        {
            victimKills = victimInfo.DeathmatchKills;
            deaths = ++victimInfo.DeathmatchDeaths;
        }

        if (_characters is not null)
        {
            _ = SaveScoresSafeAsync(killerInfo.CharacterName, kills, killerDeaths);
            _ = SaveScoresSafeAsync(victimInfo.CharacterName, victimKills, deaths);
        }

        // deathmatch.lua: killer heals 30% of max HP & MP when alive.
        if (killerInfo.CharacterHp > 0)
        {
            var stats = _stats.Compute(killerInfo).Total;
            int healedHp, healedMp, hp, mp;
            lock (killerInfo.ProgressLock)
            {
                healedHp = DeathmatchRules.KillHeal(killerInfo.CharacterHp, stats.MaxHp);
                healedMp = DeathmatchRules.KillHeal(killerInfo.CharacterMp, stats.MaxMp);
                killerInfo.CharacterHp += healedHp;
                killerInfo.CharacterMp += healedMp;
                hp = killerInfo.CharacterHp;
                mp = killerInfo.CharacterMp;
            }

            if (healedHp > 0 || healedMp > 0)
            {
                killer.SendVitalProperty(GameStatPackets.BuildProperty(killerInfo.CharacterHandle, "hp", hp));
                killer.SendVitalProperty(GameStatPackets.BuildProperty(killerInfo.CharacterHandle, "mp", mp));
                killer.SendToSelfAndObservers(GameStatPackets.BuildRegenHpMp(killerInfo.CharacterHandle, healedHp, healedMp, hp, mp));
            }
        }

        // PrintfLocalChatMessage(CHAT_NOTICE): read around the loser, not in the whole arena.
        var announcement = GameChatPackets.BuildChat("@SYSTEM", (byte)ChatType.Notice,
            DeathmatchRules.KillAnnouncement(killerInfo.CharacterName, victimInfo.CharacterName));
        if (_players is not null) _players.SendToObservers(victim, announcement, includeSelf: true);
        else victim.Connection.Send(announcement);
    }

    private async Task SaveScoresSafeAsync(string characterName, int kills, int deaths)
    {
        if (string.IsNullOrEmpty(characterName)) return;
        try
        {
            await _characters.SaveDeathmatchScoresAsync(characterName, kills, deaths);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not save Deathmatch scores for {name}", characterName);
        }
    }

    private async Task SaveEntrySafeAsync(string characterName, ReturnPoint? entry)
    {
        if (string.IsNullOrEmpty(characterName) || _characters is null) return;
        try
        {
            await _characters.SaveDeathmatchEntryAsync(characterName, entry);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not save the Deathmatch entry of {name}", characterName);
        }
    }

    // ---- D4: Resurrection (513 type 4) -------------------------------------------------------------------------

    public bool OnTryResurrect(GameClient client)
    {
        var info = client.ConnectionInfo;
        if (!IsInDeathmatch(info.X, info.Y)) return false;

        DeathmatchZone zone = null;
        if (info.DeathmatchType != 0)
        {
            _catalog.TryGetZone(info.DeathmatchType, info.CharacterLevel, out zone);
        }

        if (zone is null)
        {
            _catalog.TryGetNearestZone(info.X, info.Y, out zone);
        }

        if (zone is null) return false;

        var spawn = DeathmatchRules.PickSpawn(zone, _random);
        var stats = _stats.Compute(info).Total;
        var (hp, mp) = ResurrectionRules.RestoredVitals(stats.MaxHp, stats.MaxMp);
        lock (info.ProgressLock)
        {
            info.CharacterHp = hp;
            info.CharacterMaxHp = hp;
            info.CharacterMp = mp;
            info.DeathExpLoss = 0;
        }

        _warp.Warp(client, spawn.X, spawn.Y, info.Layer);
        client.SendVitalProperty(GameStatPackets.BuildProperty(info.CharacterHandle, "hp", hp));
        client.SendVitalProperty(GameStatPackets.BuildProperty(info.CharacterHandle, "mp", mp));
        _casts.ApplyState(client, DeathmatchRules.ProtectingStateId, 1, DeathmatchRules.ProtectingDurationTicks);
        return true;
    }
}
