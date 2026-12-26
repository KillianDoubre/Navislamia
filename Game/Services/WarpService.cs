using System;
using System.Collections.Generic;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Interfaces;
using Navislamia.Game.Services.Pets;
using Serilog;

namespace Navislamia.Game.Services;

/// <summary>
/// Moves a character across the world, mirroring the reference server's World::WarpBegin/WarpEnd:
/// leave the world, take the new position, warp, re-enter and re-stream the surroundings.
/// </summary>
public class WarpService : IWarpService
{
    private readonly ILogger _logger = Log.ForContext<WarpService>();
    private readonly INpcSpawnService _npcSpawnService;
    private readonly IMonsterSpawnService _monsterSpawnService;
    private readonly IFieldPropService _fieldPropService;
    private readonly ICombatService _combatService;
    private readonly IPetSummonService _petSummon;
    private readonly Creatures.ICreatureService _creatures;
    private readonly IPlayerVisibilityService _playerVisibility;
    private readonly IGroundItemService _groundItems;
    private readonly Dungeons.DungeonRooms _dungeons;
    private readonly EventAreaTransitions _areas;
    private readonly IPlayerLocationService _locations;

    public WarpService(INpcSpawnService npcSpawnService, IMonsterSpawnService monsterSpawnService,
        IFieldPropService fieldPropService, ICombatService combatService, IPetSummonService petSummon,
        IPlayerVisibilityService playerVisibility, IGroundItemService groundItems,
        Casting.ICastInterrupts casts = null, Compete.ICompeteService compete = null,
        Creatures.ICreatureService creatures = null, Dungeons.DungeonRooms dungeons = null,
        Huntaholic.IHuntaholicEvents huntaholic = null, EventAreaTransitions areas = null,
        IPlayerLocationService locations = null, Deathmatch.IDeathmatchEvents deathmatch = null,
        Channels.IChannelManager channels = null)
    {
        _channels = channels;
        _deathmatch = deathmatch;
        _locations = locations;
        _huntaholic = huntaholic;
        _areas = areas;
        _dungeons = dungeons;
        _creatures = creatures;
        _compete = compete;
        _casts = casts;
        _petSummon = petSummon;
        _npcSpawnService = npcSpawnService;
        _monsterSpawnService = monsterSpawnService;
        _fieldPropService = fieldPropService;
        _combatService = combatService;
        _playerVisibility = playerVisibility;
        _groundItems = groundItems;
    }

    /// <summary>WarpBegin cancels the cast in progress (StructCreature::CancelSkill).</summary>
    private readonly Casting.ICastInterrupts _casts;
    private readonly Compete.ICompeteService _compete;
    private readonly Huntaholic.IHuntaholicEvents _huntaholic;
    private readonly Deathmatch.IDeathmatchEvents _deathmatch;
    private readonly Channels.IChannelManager _channels;

    public void Warp(GameClient client, float x, float y)
        => Warp(client, x, y, client.ConnectionInfo.Layer);

    /// <summary>
    /// <c>PendWarp(x, y, layer)</c>: the same move onto another layer — a HuntaHolic lobby tier or a hunt room.
    /// The layer changes after the old place is left and before the new one is entered.
    /// </summary>
    public void Warp(GameClient client, float x, float y, byte layer)
    {
        var info = client.ConnectionInfo;

        var wasInDeathmatch = _deathmatch?.IsInDeathmatch(client) == true;

        // StructPlayer::ProcessWarp: leaving a HuntaHolic or Deathmatch cleans up before moving.
        _huntaholic?.BeforeWarp(client, x, y);
        _deathmatch?.BeforeWarp(client, x, y);

        try
        {
            // The current target is about to be a world away, so the swing loop has to stop before
            // the position changes rather than keep hitting across the map.
            _combatService.StopAttack(client);
            _casts?.Interrupt(client);
            _compete?.Leave(client, Compete.CompeteEndType.LeftField);
            _combatService.DropAggro(client);
            info.TargetHandle = 0;

            LeaveEverything(client);

            var resolvedLayer = _dungeons?.OnWarp(client, x, y, layer) ?? layer;
            // A private room keeps its own layer, whatever channel its map belongs to (an instance, a raid), and opens
            // no overflow layer there.
            var inRoom = _dungeons?.RoomOf(client) is not null;
            info.Layer = inRoom ? resolvedLayer : _channels?.ResolveWarpLayer(client, x, y, resolvedLayer) ?? resolvedLayer;
            info.X = x;
            info.Y = y;
            info.DestinationX = x;
            info.DestinationY = y;
            info.MoveStartTick = ServerClock.Now;
            info.ArrivedAt = ServerClock.Now;
            if (inRoom) _channels?.Leave(client);
            else _channels?.Enter(client, x, y, info.Layer);
            client.Connection.Send(GameSpawnPackets.BuildWarp(x, y, 0f, (sbyte)info.Layer));

            _npcSpawnService.Sync(client);
            _monsterSpawnService.Sync(client);
            _fieldPropService.Sync(client);
            _groundItems.Sync(client);

            // The new place registers itself in the presence index and the pairs exchange their ENTER:
            // the players' side of the re-entry (trigger 4).
            _playerVisibility.EnterWorld(client);

            // GameProc::onWarp ends with ChangeLocation: the new place and its weather.
            _locations?.Refresh(client);
            _deathmatch?.AfterWarp(client, wasInDeathmatch, x, y);

            // The pet and summons are not in a visible set: they leave before TS_SC_WARP (TS_SC_LEAVE only, no
            // 305/350 unsummon) and re-enter after TS_SC_WARP at the new position.
            _petSummon.EnterAfterWarp(client);
            _creatures?.EnterAfterWarp(client);
            _areas?.Changed?.Invoke(client);

            _logger.Debug("{clientTag} warped to ({x}, {y})", client.ClientTag, x, y);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "{clientTag} warp to ({x}, {y}) failed", client.ClientTag, x, y);
        }
    }

    /// <summary>
    /// The client keeps every object it was told about until it is told otherwise, so a warp that
    /// skips this leaves the old zone's objects floating at the new one.
    /// </summary>
    private void LeaveEverything(GameClient client)
    {
        var info = client.ConnectionInfo;

        // The players' pass: the departure is announced to every observer, and the parting client is
        // told its peers are gone, exactly as the object sets below are emptied for it.
        _petSummon.LeaveForWarp(client);
        _creatures?.LeaveForWarp(client);
        _playerVisibility.LeaveWorld(client, notifyWalker: true);
        _groundItems.LeaveWorld(client);

        LeaveAll(client, info.NpcVisibilityLock, info.SpawnedNpcs, info.SpawnedNpcIdsByHandle);
        LeaveAll(client, info.MonsterVisibilityLock, info.SpawnedMonsters);
        LeaveAll(client, info.PropVisibilityLock, info.SpawnedProps, info.SpawnedPropInstancesByHandle);

        lock (info.NpcVisibilityLock)
        {
            info.ClearNpcDialog();
        }

        // The storage was opened by a keeper who stays behind.
        info.StorageSecurityCheck = false;
    }

    private static void LeaveAll(GameClient client, System.Threading.Lock visibilityLock, Dictionary<long, uint> spawned,
        Dictionary<uint, long> idsByHandle = null)
    {
        lock (visibilityLock)
        {
            foreach (var handle in spawned.Values)
            {
                client.Connection.Send(GameSpawnPackets.BuildLeave(handle));
            }

            spawned.Clear();
            idsByHandle?.Clear();
        }
    }
}
