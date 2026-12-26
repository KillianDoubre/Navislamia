using System;
using System.Linq;
using System.Buffers.Binary;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Network.Packets.Interfaces;
using Navislamia.Game.Services;
using Navislamia.Game.Services.AntiBot;
using Navislamia.Game.Services.GmCommands;
using Serilog;
using Serilog.Events;

using Navislamia.Game.Network.Clients.Actions;
using Navislamia.Game.Services.Movement;

namespace Navislamia.Game.Network.Clients;

public partial class GameClient : Client
{
    private readonly ILogger _logger = Log.ForContext<GameClient>();
    private readonly NetworkService _networkService;
    private readonly GameServices _services;
    internal GameServices Dependencies => _services;
    private int _returnToLobbyInProgress;
    private readonly SemaphoreSlim _learnSkillLock = new(1, 1);

    public GameClient(Socket socket, NetworkService networkService, GameServices services)
        : base(networkService, ClientType.Game, new GameActions(networkService, services))
    {
        _services = services;
        _networkService = networkService;
        Connection = new CipherConnection(socket, networkService.NetworkOptions.CipherKey);
        _frames = new FrameBudget(networkService.NetworkOptions.MaxFramesPerSecond);
    }

    /// <summary>Held until the account is verified (<see cref="LoggedIn"/>) or the connection closed.</summary>
    private ConnectionGuard.Ticket _pending;
    private readonly FrameBudget _frames;

    /// <summary>The account is verified: the connection no longer counts among those that wait.</summary>
    public void LoggedIn() => _pending?.Dispose();

    /// <summary>False when the client's address holds too many connections that never logged in.</summary>
    public bool TryEnter(ConnectionGuard guard)
    {
        _pending = guard.Enter(Connection.RemoteAddress, () =>
        {
            _logger.Debug("{clientTag} did not log in in time", ClientTag);
            Connection.Disconnect();
        });
        return _pending is not null;
    }

    public void CreateClientConnection()
    {
        Connection.OnDataSent = OnDataSent;
        Connection.OnDataReceived = OnDataReceived;
        Connection.OnDisconnected = () =>
        {
            _pending?.Dispose();
            OnDisconnect();
        };
        Connection.Start();
    }

    public override void SendMessage(IPacket msg)
    {
        // Serilog boxes every argument into an object[] before it checks the level once a template has
        // more than three properties, so these two lines allocated on every packet sent, logged or not.
        if (!_logger.IsEnabled(LogEventLevel.Debug))
        {
            base.SendMessage(msg);
            return;
        }

        if (msg is Packet<TS_SC_RESULT> resultPacket)
        {
            var result = resultPacket.DataStruct;
            _logger.Debug(
                "{name} ({id}) Length: {length}, request={requestId}, result={result}, value={value} sent to {clientTag}",
                msg.StructName, msg.Id, msg.Length, result.RequestMsgID, result.Result, result.Value, ClientTag);
        }
        else
        {
            _logger.Debug("{name} ({id}) Length: {length} sent to {clientTag}", msg.StructName, msg.Id, msg.Length,
                ClientTag);
        }

        base.SendMessage(msg);
    }

    public void SendResult(ushort id, ushort result, int value = 0)
    {
        var message = new Packet<TS_SC_RESULT>((ushort)GamePackets.TM_SC_RESULT, new TS_SC_RESULT(id, result, value));
        SendMessage(message);
    }

    /// <summary>A frame about this player for the player and every player who sees them.</summary>
    public void SendToSelfAndObservers(byte[] frame)
    {
        _services.PlayerVisibilityService.SendToObservers(this, frame, includeSelf: true);
    }

    /// <summary>
    /// Sends a vital <c>TS_SC_PROPERTY</c> (hp, mp, max_hp, max_mp) to the player, and the new vitals to the
    /// players who see them as <c>TS_SC_HPMP</c> (509) — what the reference broadcasts for a unit's HP/MP
    /// (NGemity <c>Messages::BroadcastHPMPMessage</c>); the property frame is the local player's own.
    /// </summary>
    public void SendVitalProperty(byte[] propertyFrame)
    {
        Connection.Send(propertyFrame);

        var info = ConnectionInfo;
        if (info.CharacterHandle == 0)
        {
            return;
        }

        var maxHp = info.CharacterMaxHp;
        var maxMp = info.CharacterMp;
        if (_services.StatService is { } stats)
        {
            var total = stats.Compute(info).Total;
            if (total is not null)
            {
                maxHp = (int)total.MaxHp;
                maxMp = (int)total.MaxMp;
            }
        }

        _services.PlayerVisibilityService.SendToObservers(this, GameStatPackets.BuildHpMp(
            info.CharacterHandle, 0, info.CharacterHp, Math.Max(maxHp, info.CharacterHp), 0, info.CharacterMp,
            Math.Max(maxMp, info.CharacterMp)));
        _services.PartyService?.OnVitalsChanged(this);
        _services.GuildService?.OnVitalsChanged(this);
    }

    public void SendGameTime()
    {
        var message = new Packet<TS_SC_GAME_TIME>((ushort)GamePackets.TM_SC_GAME_TIME,
            new TS_SC_GAME_TIME { T = ServerClock.Now, GameTime = WorldClock.GameTimeNow });
        Connection.Send(message.Data);
    }

    /// <summary>Begins the clock handshake (<see cref="ClockSync"/>): world entry, a HuntaHolic room, a clock that drifted.</summary>
    public void SendTimeSync() => SendTimeSync(ConnectionInfo.Clock.Begin(ServerClock.Now));

    private void SendTimeSync(uint time)
    {
        var message = new Packet<TS_TIMESYNC>((ushort)GamePackets.TM_TIMESYNC, new TS_TIMESYNC { Time = time });
        Connection.Send(message.Data);
    }

    /// <summary>
    /// TM_SC_WEATHER_INFO (902) sent to this client alone: <paramref name="regionId"/> is the
    /// <c>WorldLocation.id</c> of the location, never a visibility region index.
    /// </summary>
    public void SendWeatherInfo(uint regionId, ushort weatherId)
    {
        Connection.Send(GameWeatherPackets.BuildWeatherInfo(regionId, weatherId));
    }

    /// <summary>
    /// Publishes this client's own actor status mask as a <c>TM_SC_STATUS_CHANGE</c> (500): the complete
    /// instant snapshot composed by <see cref="ActorStatus.ForPlayer(ConnectionInfo)"/> — PK bit (<see
    /// cref="CreatureStatus.PlayerPkOn"/>, bit 11), sitting, battle mode, walking and booth. Every site that
    /// changes one of those states goes through here, so none of them can publish a mask that clears another
    /// flag. The 7.3 client reads bit 11 to choose between <c>TM_CS_TURN_ON_PK_MODE</c> (800) and its twin
    /// 801, so a stale mask makes it oscillate between the two. The frame also goes to every player who sees
    /// this one, as the booth status does: a peer keeps the mask of its <c>TM_SC_ENTER</c> otherwise.
    /// </summary>
    public void SendActorStatus()
    {
        var info = ConnectionInfo;
        var frame = GameCharacterPackets.BuildStatusChange(info.CharacterHandle, ActorStatus.ForPlayer(info));
        if (_services.PlayerVisibilityService is { } visibility)
        {
            visibility.SendToObservers(this, frame, includeSelf: true);
            return;
        }

        Connection.Send(frame);
    }

    private void HandleTimeSync(byte[] packet)
    {
        if (packet.Length < 11)
        {
            _logger.Warning("Malformed time synchronization received from {clientTag} (Length: {length})", ClientTag, packet.Length);
            return;
        }

        var echoed = BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(7, 4));
        switch (ConnectionInfo.Clock.Echo(echoed, ServerClock.Now, out var value))
        {
            case ClockStep.Again:
                SendTimeSync(value);
                break;
            case ClockStep.Settled:
                _logger.Debug("Clock synchronized for {clientTag}: {gap} ticks after {rounds} rounds", ClientTag, value,
                    ConnectionInfo.Clock.Rounds);
                Connection.Send(new Packet<TS_SC_SET_TIME>((ushort)GamePackets.TM_SC_SET_TIME,
                    new TS_SC_SET_TIME { Gap = (int)value }).Data);
                break;
        }
    }

    /// <summary>Header (7) + handle, x, y, cur_time (16) + speed (1) + count (2): the waypoints start at 26.</summary>
    private const int MoveRequestFixedLength = 26;

    /// <summary>
    /// Whether the character stands in a dungeon, where each leg of a walk is checked against the obstacles: the type
    /// of its current location (<see cref="ConnectionInfo.LocationId"/>, kept by <c>PlayerLocationService</c>).
    /// </summary>
    private bool InDungeon() =>
        ConnectionInfo.LocationId != 0 && _services.WorldLocationService is { } locations
        && locations.TryGet(ConnectionInfo.LocationId, out var location)
        && PlayerMoveRules.IsDungeonLocation(location.LocationType);

    private void HandleMoveRequest(byte[] buffer)
    {
        // The waypoint count is the client's to claim: without this check a short frame threw inside the
        // receive callback, which terminated the whole server.
        if (buffer.Length < MoveRequestFixedLength
            || buffer.Length < MoveRequestFixedLength
            + BinaryPrimitives.ReadUInt16LittleEndian(buffer.AsSpan(24, 2)) * 8)
        {
            _logger.Warning("Malformed move request received from {clientTag} (Length: {length})", ClientTag,
                buffer.Length);
            return;
        }

        var input = buffer.AsSpan(7);
        var handle = BinaryPrimitives.ReadUInt32LittleEndian(input.Slice(0, 4));
        var curTime = BinaryPrimitives.ReadUInt32LittleEndian(input.Slice(12, 4));
        var count = BinaryPrimitives.ReadUInt16LittleEndian(input.Slice(17, 2));
        var waypoints = input.Slice(19, count * 8);

        // The handle is the client's to claim too: relaying a foreign handle would walk another client's
        // actor at every observer. A session that holds no character yet (handle 0) has no actor to protect
        // and keeps its echo. onMoveRequest: a summon of the character walks too, at its own speed or its
        // master's (speed_sync).
        if (ConnectionInfo.CharacterHandle != 0 && handle != ConnectionInfo.CharacterHandle
            && _services.CreatureService is { } creatures && creatures.OwnsSummon(this, handle))
        {
            creatures.MoveSummon(this, handle, BinaryPrimitives.ReadSingleLittleEndian(input.Slice(4, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(input.Slice(8, 4)), curTime, input[16], waypoints);
            return;
        }

        if (ConnectionInfo.CharacterHandle != 0 && handle != ConnectionInfo.CharacterHandle)
        {
            bool isActivePet;
            lock (ConnectionInfo.PetLock)
            {
                isActivePet = ConnectionInfo.ActivePet?.Handle == handle;
            }

            // Loot pet movement is driven server-side by PetBehaviorService; ignore client-originated move
            // requests for the player's own active loot pet instead of spamming foreign-handle warnings.
            if (isActivePet)
            {
                return;
            }

            _logger.Warning("{clientTag} claimed handle {handle} instead of {ownHandle} in a move request",
                ClientTag, handle, ConnectionInfo.CharacterHandle);
            return;
        }

        // onMoveRequest: a dead character does not walk (IsDead, GameMessage.cpp:372). The client starts a walk the
        // moment it is clicked, before the echo: a click sent just before it learnt of the death walked the body to
        // its destination, since the official server drops the request without a word. The stop goes to this client
        // alone — its observers never had the walk.
        if (ConnectionInfo.CharacterHandle != 0 && ConnectionInfo.CharacterHp <= 0)
        {
            Connection.Send(GameMovePackets.BuildStopMove(ConnectionInfo.CharacterHandle,
                ServerClock.Now, ConnectionInfo.Layer));
            return;
        }

        // onMoveRequest echoes GetRealMoveSpeed(): the stat move speed, slowed by the load
        // (StructPlayer::GetMoveSpeed), divided by 7. The echo, the peers' copy and the position estimate all
        // use it.
        if (Navislamia.Game.Services.Creatures.SummonFall.IsActive(ConnectionInfo, ServerClock.Now)) return;

        // IsMovable: rooted, stunned, or casting. The client that walks all the same is stopped, alone: nobody else
        // was told of its walk.
        if (ConnectionInfo.CharacterHandle != 0 && (ConnectionInfo.IsUsingSkill || ConnectionInfo.IsHeld(ServerClock.Now)
            || _services.SkillCastService?.Blocks(ConnectionInfo, Navislamia.Game.Services.Combat.ActionBlock.Move) == true))
        {
            SendResult((ushort)GamePackets.TM_CS_MOVE_REQUEST, (ushort)ResultCode.NotActable);
            Connection.Send(GameMovePackets.BuildStopMove(ConnectionInfo.CharacterHandle,
                ServerClock.Now, ConnectionInfo.Layer));
            return;
        }

        // GetValidWayPoint: the walk is judged against where the server has the character, before anything
        // moves.
        var claimedX = BinaryPrimitives.ReadSingleLittleEndian(input.Slice(4, 4));
        var claimedY = BinaryPrimitives.ReadSingleLittleEndian(input.Slice(8, 4));
        var path = new (float X, float Y)[count];
        for (var i = 0; i < count; i++)
        {
            path[i] = (BinaryPrimitives.ReadSingleLittleEndian(waypoints.Slice(i * 8, 4)),
                BinaryPrimitives.ReadSingleLittleEndian(waypoints.Slice(i * 8 + 4, 4)));
        }

        var now = ServerClock.Now;
        var (serverX, serverY) = Navislamia.Game.Services.Buffs.SkillCastRangeRules.PlayerPosition(ConnectionInfo, now);
        var verdict = ConnectionInfo.CharacterHandle == 0
            ? MoveVerdict.Accept
            : PlayerMoveRules.Judge(serverX, serverY, claimedX, claimedY, path, _services.WorldCollision?.Map,
                InDungeon());
        // onMoveRequest: an account flagged as a bot's crosses the Abyss by short walks only.
        if (verdict == MoveVerdict.Accept && ConnectionInfo.AutoUsed && BotJailRules.IsInAbyss(serverX, serverY)
            && PlayerMoveRules.Distance(serverX, serverY, path[^1].X, path[^1].Y) > BotJailRules.LongestWalk)
        {
            verdict = MoveVerdict.Ignore;
        }

        var speed = _services.CarriedWeightService?.RealMoveSpeed(ConnectionInfo)
                    ?? ConnectionInfo.EchoedMoveSpeed;
        // A rider moves at its mount's speed when that is faster (StructSummon::GetRidingMoveSpeed).
        if (_services.CreatureService?.RidingSpeed(ConnectionInfo) is { } riding && riding > speed)
        {
            speed = riding;
        }

        // A ride item's mount moves at its state's speed (onMoveRequest: GetRealRidingSpeed under HasRidingState).
        if (Navislamia.Game.Services.Riding.ItemRiding.Speed(ConnectionInfo, speed) is { } itemRiding)
        {
            speed = itemRiding;
        }

        if (verdict == MoveVerdict.Accept && ConnectionInfo.CharacterHandle != 0
            && !ConnectionInfo.WalkLead.Take(PlayerMoveRules.Distance(serverX, serverY, claimedX, claimedY), speed, now))
        {
            verdict = MoveVerdict.Refuse;
        }

        ConnectionInfo.MoveSpeed = speed;
        switch (verdict)
        {
            case MoveVerdict.Ignore:
                return;
            case MoveVerdict.Refuse:
            case MoveVerdict.Correct:
                LogMoveRefusal(verdict, claimedX, claimedY, serverX, serverY);
                SendResult((ushort)GamePackets.TM_CS_MOVE_REQUEST, (ushort)ResultCode.AccessDenied);
                // A position the server cannot accept is walked back to the server's: an obstacle, as the official
                // does, and a distance too (a deviation: the official only answers, which could strand a client).
                if (PlayerMoveRules.InMap(claimedX, claimedY))
                {
                    PlayerMoves.WalkBackTo(this, _services.PlayerVisibilityService, serverX, serverY);
                    SyncVisibleObjects();
                    _services.PlayerVisibilityService.OnMove(this, Array.Empty<byte>());
                }

                return;
        }

        // StructPlayer::StandUp: a sitting character stands up to walk.
        if (ConnectionInfo.IsSitting)
        {
            ConnectionInfo.IsSitting = false;
            SendActorStatus();
        }

        var total = 7 + 12 + count * 8;
        var packet = new byte[total];
        var s = packet.AsSpan();

        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(0, 4), (uint)total);
        BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(4, 2), (ushort)GamePackets.TM_SC_MOVE);
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(7, 4), curTime);
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(11, 4), handle);
        s[15] = 0;
        s[16] = speed;
        BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(17, 2), count);
        waypoints.CopyTo(s.Slice(19));

        byte checksum = 0;
        for (var i = 0; i < 6; i++) checksum += packet[i];
        packet[6] = checksum;

        Connection.Send(packet);

        if (ConnectionInfo.Clock.HasDrifted(curTime, now)) SendTimeSync();

        // SetMultipleMove: the walk starts at the client's position (startPos) and follows its waypoints at the echoed
        // speed: the server's estimate of the character until the next request (what its pet trails, what the next
        // walk is judged against).
        ConnectionInfo.BeginWalk(claimedX, claimedY, path, now);

        SyncVisibleObjects();
        RefreshEventArea();

        // The players: the entry moves in the presence index, the two sides of every pair are put back
        // in step, and the walk is relayed to whoever sees the walker (trigger 2).
        _services.PlayerVisibilityService.OnMove(this, waypoints.ToArray());
    }

    /// <summary>A position reported outside a walk, kept when it is close and the client is not gaining ground by it.</summary>
    private (float X, float Y) Reported(float serverX, float serverY, float x, float y, uint now)
    {
        var kept = PlayerMoveRules.Trusted(serverX, serverY, x, y);
        return ConnectionInfo.WalkLead.Take(PlayerMoveRules.Distance(serverX, serverY, kept.X, kept.Y),
            ConnectionInfo.MoveSpeed, now)
            ? kept
            : (serverX, serverY);
    }

    private void HandleRegionUpdate(byte[] buffer)
    {
        // x, y and z are read at 11, 15 and 19.
        if (buffer.Length < 23)
        {
            _logger.Warning("Malformed region update received from {clientTag} (Length: {length})", ClientTag,
                buffer.Length);
            return;
        }

        var input = buffer.AsSpan(7);
        var now = ServerClock.Now;
        var reportedX = BinaryPrimitives.ReadSingleLittleEndian(input.Slice(4, 4));
        var reportedY = BinaryPrimitives.ReadSingleLittleEndian(input.Slice(8, 4));
        var (serverX, serverY) = Navislamia.Game.Services.Buffs.SkillCastRangeRules.PlayerPosition(ConnectionInfo, now);
        var (x, y) = ConnectionInfo.CharacterHandle == 0
            ? (reportedX, reportedY)
            : Reported(serverX, serverY, reportedX, reportedY, now);
        ConnectionInfo.Z = BinaryPrimitives.ReadSingleLittleEndian(input.Slice(12, 4));

        // The walk goes on from the position kept (onRegionUpdate takes no position from the client; a close one is
        // kept here, which absorbs the drift of the estimate).
        ConnectionInfo.Rebase(x, y, now);
        SyncVisibleObjects();
        RefreshEventArea();

        // A frontier is a move too, but the client sent no path: the neighbours change, nobody walks
        // (trigger 3).
        _services.PlayerVisibilityService.Sync(this);
    }

    private void HandleChangeLocation(byte[] buffer)
    {
        // x and y are read at 7 and 11.
        if (buffer.Length < 15)
        {
            _logger.Warning("Malformed location change received from {clientTag} (Length: {length})", ClientTag,
                buffer.Length);
            return;
        }

        var input = buffer.AsSpan(7);
        var x = BinaryPrimitives.ReadSingleLittleEndian(input.Slice(0, 4));
        var y = BinaryPrimitives.ReadSingleLittleEndian(input.Slice(4, 4));

        // StructPlayer::ChangeLocation judges the claim against the server's estimate before the session takes it:
        // TM_SC_CHANGE_LOCATION (901), and the new place's weather.
        _services.PlayerLocationService?.ChangeByRequest(this, x, y);
        if (ConnectionInfo.CharacterHandle != 0)
        {
            var now = ServerClock.Now;
            var (serverX, serverY) = Navislamia.Game.Services.Buffs.SkillCastRangeRules.PlayerPosition(ConnectionInfo, now);
            (x, y) = Reported(serverX, serverY, x, y, now);
            ConnectionInfo.Rebase(x, y, now);
        }
        else
        {
            ConnectionInfo.X = x;
            ConnectionInfo.Y = y;
        }

        SyncVisibleObjects();
        RefreshEventArea();
    }

    /// <summary>
    /// The client's 15/16 packets are never the only trigger: the server knows the position and the
    /// loaded polygons, so every position change re-checks the session's event area. This is also
    /// what ends the area state on a map change or a warp, instead of a blind reset that would make
    /// the next position update re-enter the area the character never left.
    /// </summary>
    private void RefreshEventArea() => _services.EventAreaService.Refresh(this);

    /// <summary>
    /// TM_CS_REQUEST (60): a raw command channel, never a player action. The frame is variable — the
    /// selector <c>t</c> at offset 7, then the command running to the end of the datagram with its NUL
    /// terminator, <c>Length = 9 + L</c> (see GameRequestPackets). Nothing is ported here because there
    /// is nothing to port: rzu declares the packet and never consumes it, Chihiro logs 60 as an unknown
    /// packet and keeps the connection, and the 7.3 client neither names nor emits it. The only producer
    /// found anywhere is a supervision tool shipping a cipher-blobbed SQL statement, so this arm does the
    /// strict minimum a reading without any decryption allows: bound the frame, log its sizes, execute
    /// nothing, answer nothing, sanction nothing.
    /// </summary>
    private void HandleRequest(byte[] buffer)
    {
        if (!GameRequestPackets.TryReadRequest(buffer, out var selector, out var command))
        {
            _logger.Warning("Malformed TM_CS_REQUEST received from {clientTag} (Length: {length})",
                ClientTag, buffer.Length);
            return;
        }

        // Sizes and the selector only, at the Debug level the undeclared id already used. The command
        // itself is never written to the log, not even its first bytes: it is opaque (zlib + simple
        // cipher, hex encoded by the one producer we know) and as large as the receive buffer.
        _logger.Debug(
            "TM_CS_REQUEST ({id}) Length: {length} received from {clientTag}: t={selector} commandLength={commandLength}",
            (ushort)GamePackets.TM_CS_REQUEST, buffer.Length, ClientTag, selector, command.Length);
    }

    /// <summary>
    /// TM_CS_GET_REGION_INFO (550): the client converted its own position into region indices and asks for
    /// the region it occupies, so the answer is computed from the two floats it just sent — not from
    /// ConnectionInfo.X/Y, which may lag one move behind. The divisor is the one announced to the client at
    /// login (WorldVisibility.RegionSize, written into TS_SC_LOGIN_RESULT.RegionSize), and the division is
    /// truncated toward zero, exactly as the client does it. Only the asking client is answered.
    /// </summary>
    private void HandleGetRegionInfo(byte[] buffer)
    {
        if (!GameActionPackets.TryReadGetRegionInfo(buffer, out var request))
        {
            _logger.Warning("Malformed region info request received from {clientTag} (Length: {length})",
                ClientTag, buffer.Length);
            return;
        }

        if (ConnectionInfo.CharacterHandle == 0)
        {
            _logger.Warning("Region info request received from {clientTag} before the character entered the world",
                ClientTag);
            return;
        }

        var rx = GameMovePackets.GetRegionIndex(request.X);
        var ry = GameMovePackets.GetRegionIndex(request.Y);

        Connection.Send(GameMovePackets.BuildRegionAck(rx, ry));
        _logger.Debug(
            "TM_CS_GET_REGION_INFO ({id}) Length: {length} received from {clientTag}: x={x} y={y} -> rx={rx} ry={ry}",
            (ushort)GamePackets.TM_CS_GET_REGION_INFO, buffer.Length, ClientTag, request.X, request.Y, rx, ry);
    }

    /// <summary>
    /// TM_CS_TAKEOUT_COMMERCIAL_ITEM (10005): the player pulled an item out of the commercial storage
    /// window. The container is the table <c>PaidItems</c>, and this gesture has a real effect now: the row
    /// is resolved under the ownership conditions, the goods go to the bag through the ordinary inventory
    /// packets and the line is consumed — no answer carries the takeout itself, since the family has no
    /// result code. The frame is read here so that a malformed one is logged with its client, and the work
    /// runs in the background like the storage request (300/212) does.
    /// </summary>
    private void HandleTakeoutCommercialItem(byte[] buffer)
    {
        if (!GameActionPackets.TryReadTakeoutCommercialItem(buffer, out var request))
        {
            _logger.Warning("Malformed commercial item takeout received from {clientTag} (Length: {length})",
                ClientTag, buffer.Length);
            return;
        }

        _logger.Debug(
            "TM_CS_TAKEOUT_COMMERCIAL_ITEM ({id}) Length: {length} received from {clientTag}: uid={uid} count={count}",
            (ushort)GamePackets.TM_CS_TAKEOUT_COMMERCIAL_ITEM, buffer.Length, ClientTag, request.Uid, request.Count);

        _ = TakeoutCommercialItemAsync(request);
    }

    private async Task TakeoutCommercialItemAsync(GameActionPackets.TakeoutCommercialItemRequest request)
    {
        try
        {
            await _services.CommercialStorageService.HandleTakeoutAsync(this, request);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not process commercial item takeout for {clientTag}", ClientTag);
        }
    }

    /// <summary>
    /// TM_CS_GET_WEATHER_INFO (903): the client asks for the weather of a location id. The id it sends is
    /// opaque — no 7.3 client site builds this packet — so Navislamia reads it as the only identity both
    /// sides can share: <c>WorldLocation.id</c>, the same value a 902 carries. A known id is answered with
    /// a 902 to the asking client alone; an unknown one is answered with nothing at all, because no
    /// reference defines a result or an error for this family. Only the exact 11-byte request is read.
    /// </summary>
    private void HandleGetWeatherInfo(byte[] buffer)
    {
        if (!GameWeatherPackets.TryReadGetWeatherInfo(buffer, out var regionId))
        {
            _logger.Warning("Malformed weather info request received from {clientTag} (Length: {length})",
                ClientTag, buffer.Length);
            return;
        }

        if (ConnectionInfo.CharacterHandle == 0)
        {
            _logger.Warning("Weather info request received from {clientTag} before the character entered the world",
                ClientTag);
            return;
        }

        if (regionId > int.MaxValue ||
            !_services.WorldLocationService.TryGet((int)regionId, out var location))
        {
            _logger.Debug(
                "TM_CS_GET_WEATHER_INFO ({id}) Length: {length} received from {clientTag}: unknown location {regionId}, no answer",
                (ushort)GamePackets.TM_CS_GET_WEATHER_INFO, buffer.Length, ClientTag, regionId);
            return;
        }

        SendWeatherInfo(regionId, location.CurrentWeather);
        _logger.Debug(
            "TM_CS_GET_WEATHER_INFO ({id}) Length: {length} received from {clientTag}: location {regionId} -> weather_id={weatherId}",
            (ushort)GamePackets.TM_CS_GET_WEATHER_INFO, buffer.Length, ClientTag, regionId,
            location.CurrentWeather);
    }

    /// <summary>
    /// TM_CS_AUCTION_SELLING_LIST (1302): the player opened, or paged, the sales tab of the auction house;
    /// answered by its page of TM_SC_AUCTION_SELLING_LIST (1303). A malformed frame gets a result, never a page.
    /// </summary>
    private void HandleAuctionSellingList(byte[] buffer)
    {
        if (!GameAuctionPackets.TryReadAuctionSellingList(buffer, out var pageNum))
        {
            SendResult((ushort)GamePackets.TM_CS_AUCTION_SELLING_LIST, (ushort)ResultCode.InvalidArgument);
            return;
        }

        if (_logger.IsEnabled(LogEventLevel.Debug))
        {
            _logger.Debug(
                "TM_CS_AUCTION_SELLING_LIST ({id}) Length: {length} received from {clientTag}: page_num={pageNum}",
                (ushort)GamePackets.TM_CS_AUCTION_SELLING_LIST, buffer.Length, ClientTag, pageNum);
        }

        if (_services.AuctionService is { } auctions)
            _ = auctions.SellingListAsync(this, pageNum);
        else
            Connection.Send(GameAuctionPackets.BuildAuctionSellingList(pageNum, 0));
    }

    /// <summary>
    /// TM_CS_CHECK_ILLEGAL_USER (57): the client's own security watch reports a suspected illegal program
    /// — never a player action, and the client writes the length in hard at 11, so the frame has no other
    /// form. There is no server to client answer of this family in rzu, NGemity, the community opcode list or the 7.3
    /// client's own incoming dispatcher, and no reference sanctions the sender: the frame is read, logged
    /// at Debug (the level the undeclared id already used) and dropped, without inventing a response or a
    /// sanction.
    /// </summary>
    private void HandleCheckIllegalUser(byte[] buffer)
    {
        if (!GameActionPackets.TryReadCheckIllegalUser(buffer, out var logCode))
        {
            _logger.Warning("Malformed illegal user report received from {clientTag} (Length: {length})",
                ClientTag, buffer.Length);
            return;
        }

        _logger.Debug(
            "TM_CS_CHECK_ILLEGAL_USER ({id}) Length: {length} received from {clientTag}: log_code={logCode}",
            (ushort)GamePackets.TM_CS_CHECK_ILLEGAL_USER, buffer.Length, ClientTag, logCode);
    }

    /// <summary>
    /// TM_CS_AUCTION_BIDDED_LIST (1304): the player opened, or paged, the "my bids" tab of the auction house;
    /// answered by its page of TM_SC_AUCTION_BIDDED_LIST (1305). A malformed frame gets a result, never a page.
    /// </summary>
    private void HandleAuctionBiddedList(byte[] buffer)
    {
        if (!GameAuctionPackets.TryReadAuctionBiddedList(buffer, out var pageNum))
        {
            SendResult((ushort)GamePackets.TM_CS_AUCTION_BIDDED_LIST, (ushort)ResultCode.InvalidArgument);
            return;
        }

        if (_logger.IsEnabled(LogEventLevel.Debug))
        {
            _logger.Debug(
                "TM_CS_AUCTION_BIDDED_LIST ({id}) Length: {length} received from {clientTag}: page_num={pageNum}",
                (ushort)GamePackets.TM_CS_AUCTION_BIDDED_LIST, buffer.Length, ClientTag, pageNum);
        }

        if (_services.AuctionService is { } auctions)
            _ = auctions.BiddedListAsync(this, pageNum);
        else
            Connection.Send(GameAuctionPackets.BuildAuctionBiddedList(pageNum, 0));
    }

    /// <summary>
    /// TM_CS_XTRAP_CHECK (59): the XTrap integrity check, 135 bytes of header plus a fixed 128 byte
    /// payload. No reference server implements it and the 7.3 client never emits it — no constructor
    /// writing id 59 exists in SFrame.exe — so there is no logic to port. The frame is read for its
    /// declared size only and dropped: no answer (nothing in rzu, NGemity, the community opcode list or the client's
    /// incoming dispatcher names one, and the client parses its counterpart 58 into an empty branch),
    /// no sanction, and the opaque buffer is never interpreted or logged. Nothing about the content of
    /// pCheckBuffer is established, so nothing can be judged from it.
    /// </summary>
    private void HandleXtrapCheck(byte[] buffer)
    {
        if (!GameXtrapPackets.TryReadXtrapCheck(buffer, out var checkBuffer))
        {
            _logger.Warning("Malformed XTrap check frame received from {clientTag} (Length: {length})",
                ClientTag, buffer.Length);
            return;
        }

        // Only the sizes are logged, at the Debug level the undeclared id already used. The 128 payload
        // bytes are opaque and are never written to the log.
        _logger.Debug(
            "TM_CS_XTRAP_CHECK ({id}) Length: {length} pCheckBuffer: {bufferLength} bytes received from {clientTag}",
            (ushort)GamePackets.TM_CS_XTRAP_CHECK, buffer.Length, checkBuffer.Length, ClientTag);
    }

    /// <summary>
    /// TM_CS_AUCTION_SEARCH (1300), 51 bytes: a search in the auction house, answered by its page of
    /// TM_SC_AUCTION_SEARCH (1301). A frame the client could not have built gets the family's result, never a page.
    /// </summary>
    private void HandleAuctionSearch(byte[] buffer)
    {
        if (!GameAuctionPackets.TryReadAuctionSearch(buffer, out var request))
        {
            SendResult((ushort)GamePackets.TM_CS_AUCTION_SEARCH, (ushort)ResultCode.InvalidArgument);
            return;
        }

        if (_logger.IsEnabled(LogEventLevel.Debug))
        {
            _logger.Debug(
                "TM_CS_AUCTION_SEARCH ({id}) Length: {length} received from {clientTag}: category_id={categoryId}, sub_category_id={subCategoryId}, keyword={keyword}, page_num={pageNum}, is_equipable={isEquipable}",
                (ushort)GamePackets.TM_CS_AUCTION_SEARCH, buffer.Length, ClientTag, request.CategoryId,
                request.SubCategoryId, request.Keyword, request.PageNum, request.IsEquipable);
        }

        if (_services.AuctionService is { } auctions)
            _ = auctions.SearchAsync(this, request);
        else
            Connection.Send(GameAuctionPackets.BuildAuctionSearch(request.PageNum, 0));
    }

    /// <summary>
    /// TM_CS_TURN_ON_PK_MODE (800): the player switched PK mode on from the client (the toggle key, or the
    /// <c>/PKON</c> line the client turns into the same constructor), a header-only frame of 7 bytes with an
    /// empty body. The treatment is exactly the one the GM command <c>/pk</c> already applies to the same
    /// session state — mutate <see cref="ConnectionInfo.PkMode"/> and republish the actor status mask
    /// through <see cref="SendActorStatus"/> — because the mask is the only channel that state travels on.
    /// Nothing is answered: no <c>TM_SC_*</c> PK packet exists in rzu, NGemity or the 7.3 client's incoming
    /// dispatcher, and the texts the client shows (<c>smsq_pkmode_on</c>, the countdown) are its own, played
    /// locally before it even sends. No restriction is invented either: the client refuses on its own in the
    /// areas it judges closed, from a field of its state not named here, and the server keeps no
    /// copy of that rule. Persistence is already in place: the session save writes
    /// <c>ConnectionInfo.PkMode</c> back to <c>Characters.PkMode</c> on disconnect.
    /// </summary>
    private void HandleTurnOnPkMode(byte[] buffer)
    {
        if (!GameActionPackets.TryReadTurnOnPkMode(buffer))
        {
            _logger.Warning("Malformed TM_CS_TURN_ON_PK_MODE ({id}) Length: {length} received from {clientTag}",
                (ushort)GamePackets.TM_CS_TURN_ON_PK_MODE, buffer.Length, ClientTag);
            return;
        }

        // The official switch (onTurnOnPkMode): a PK field only, a 10-second countdown, a result either way.
        if (_services.PkModeService is { } pk)
        {
            SendResult((ushort)GamePackets.TM_CS_TURN_ON_PK_MODE, (ushort)pk.RequestOn(this));
            return;
        }

        var wasPkOn = ConnectionInfo.PkMode;
        ConnectionInfo.PkMode = true;
        if (!wasPkOn) _services.CombatService.OnPkEnabled(this);
        SendActorStatus();

        _logger.Debug("TM_CS_TURN_ON_PK_MODE ({id}) Length: {length} received from {clientTag}: PK mode on",
            (ushort)GamePackets.TM_CS_TURN_ON_PK_MODE, buffer.Length, ClientTag);
    }

    /// <summary>
    /// TM_CS_TURN_OFF_PK_MODE (801): the player switched PK mode off from the client (the toggle key, or the
    /// <c>/PKOFF</c> line the client turns into the same constructor), a header-only frame of 7 bytes with an
    /// empty body. The treatment is exactly the one the GM command <c>/pk</c> already applies to the same
    /// session state — mutate <see cref="ConnectionInfo.PkMode"/> and republish the actor status mask through
    /// <see cref="SendActorStatus"/> — because the mask is the only channel that state travels on. Nothing is
    /// answered: no <c>TM_SC_*</c> PK packet exists in rzu, NGemity or the 7.3 client's incoming dispatcher
    /// (grepped, none), and the texts the client shows (<c>smsq_pkmode_off</c>) are its own, played locally
    /// before it even sends. No restriction is invented either: the client's "off" path never consults the
    /// area lock its "on" path reads (SFrame.exe+0x684fc7), so no state in which turning the mode off would be
    /// refused is established, and the server keeps no copy of that rule. The frame is not a toggle: receiving
    /// it twice republishes the same mask, because <see cref="ConnectionInfo.PkMode"/> is the only source of
    /// truth. Persistence is already in place: the session save writes <c>ConnectionInfo.PkMode</c> back to
    /// <c>Characters.PkMode</c> on disconnect.
    /// </summary>
    private void HandleTurnOffPkMode(byte[] buffer)
    {
        if (!GameActionPackets.TryReadTurnOffPkMode(buffer))
        {
            _logger.Warning("Malformed TM_CS_TURN_OFF_PK_MODE ({id}) Length: {length} received from {clientTag}",
                (ushort)GamePackets.TM_CS_TURN_OFF_PK_MODE, buffer.Length, ClientTag);
            return;
        }

        // The official switch (onTurnOffPkMode): a 30-second countdown, a result either way.
        if (_services.PkModeService is { } pk)
        {
            SendResult((ushort)GamePackets.TM_CS_TURN_OFF_PK_MODE, (ushort)pk.RequestOff(this));
            return;
        }

        ConnectionInfo.PkMode = false;
        SendActorStatus();

        _logger.Debug("TM_CS_TURN_OFF_PK_MODE ({id}) Length: {length} received from {clientTag}: PK mode off",
            (ushort)GamePackets.TM_CS_TURN_OFF_PK_MODE, buffer.Length, ClientTag);
    }

    /// <summary>
    /// TM_CS_GET_SUMMON_SETUP_INFO (324), 8 bytes: the client asks for the creature formation again, most
    /// often with show_dialog set when the player opens the window. The answer is a TM_EQUIP_SUMMON (303)
    /// carrying the same six handles as the frame sent at world entry, with the open_dialog byte replaying
    /// what was received. Nothing is written and no TS_SC_RESULT is sent: 324 has no result packet, the
    /// 303 is its only acknowledgement.
    /// </summary>
    private void HandleGetSummonSetupInfo(byte[] buffer)
    {
        if (!GameActionPackets.TryReadGetSummonSetupInfo(buffer, out var request))
        {
            _logger.Warning("Malformed summon setup info request received from {clientTag} (Length: {length})",
                ClientTag, buffer.Length);
            return;
        }

        if (ConnectionInfo.CharacterHandle == 0)
        {
            _logger.Warning(
                "Summon setup info request received from {clientTag} before the character entered the world",
                ClientTag);
            return;
        }

        Connection.Send(GameCharacterPackets.BuildEquipSummon(ConnectionInfo.SummonSlots, request.ShowDialog));
        _logger.Debug(
            "TM_CS_GET_SUMMON_SETUP_INFO ({id}) Length: {length} received from {clientTag}: show_dialog={showDialog}",
            (ushort)GamePackets.TM_CS_GET_SUMMON_SETUP_INFO, buffer.Length, ClientTag, request.ShowDialog);
    }

    /// <summary>
    /// TM_CS_AUCTION_CANCEL (1310), 11 bytes: the player withdraws one of their own announcements
    /// (<c>AuctionService.CancelAsync</c>). No frame of its own answers it: the window asks for its selling list (1302)
    /// right after sending this one.
    /// </summary>
    private void HandleAuctionCancel(byte[] buffer)
    {
        if (!GameAuctionPackets.TryReadAuctionCancel(buffer, out var auctionUid))
        {
            SendResult((ushort)GamePackets.TM_CS_AUCTION_CANCEL, (ushort)ResultCode.InvalidArgument);
            return;
        }

        if (_logger.IsEnabled(LogEventLevel.Debug))
        {
            _logger.Debug(
                "TM_CS_AUCTION_CANCEL ({id}) Length: {length} received from {clientTag}: auction_uid={auctionUid}",
                (ushort)GamePackets.TM_CS_AUCTION_CANCEL, buffer.Length, ClientTag, auctionUid);
        }

        if (_services.AuctionService is { } auctions) _ = auctions.CancelAsync(this, unchecked((int)auctionUid));
    }

    /// <summary>
    /// TM_EQUIP_SUMMON (303) from the client, 32 bytes: the player validated a creature formation.
    /// <c>StructPlayer::EquipSummon</c> keeps a card only when it is a summon card owned by the player and carrying
    /// <c>ITEM_FLAG_SUMMON</c> (bit 31, a tamed card), within the slot count the Creature Control skill (1801)
    /// allows, then <b>always</b> answers with the resulting formation (<c>CreatureService.EquipAsync</c>, which logs
    /// each card it leaves out and why).
    /// </summary>
    private void HandleEquipSummon(byte[] buffer)
    {
        if (!GameActionPackets.TryReadEquipSummon(buffer, out var request))
        {
            _logger.Warning("Malformed creature formation received from {clientTag} (Length: {length})",
                ClientTag, buffer.Length);
            return;
        }

        if (ConnectionInfo.CharacterHandle == 0)
        {
            _logger.Warning("Creature formation received from {clientTag} before the character entered the world",
                ClientTag);
            return;
        }

        if (_logger.IsEnabled(LogEventLevel.Debug))
        {
            _logger.Debug(
                "TM_EQUIP_SUMMON ({id}) received from {clientTag}: open_dialog={openDialog} cards={cards}",
                (ushort)GamePackets.TM_EQUIP_SUMMON, ClientTag, request.OpenDialog,
                string.Join(",", request.CardHandles));
        }

        // StructPlayer::EquipSummon.
        if (_services.CreatureService is { } creatures)
        {
            _ = EquipCreaturesAsync(creatures, request);
            return;
        }

        Connection.Send(GameCharacterPackets.BuildEquipSummon(ConnectionInfo.SummonSlots, request.OpenDialog));
    }

    private async Task EquipCreaturesAsync(Navislamia.Game.Services.Creatures.ICreatureService creatures,
        GameActionPackets.EquipSummonRequest request)
    {
        try
        {
            await creatures.EquipAsync(this, request.CardHandles, request.OpenDialog);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Creature formation of {clientTag} failed", ClientTag);
        }
    }

    /// <summary>
    /// 452: the 11-byte card flip request. The official onSummonCardSkillList answers with 451
    /// (base skill levels, no actor handle).
    /// </summary>
    private void HandleSummonCardSkillList(byte[] buffer)
    {
        if (!GameActionPackets.TryReadSummonCardSkillList(buffer, out var itemHandle))
        {
            _logger.Warning("Malformed summon card skill list frame received from {clientTag} (Length: {length})",
                ClientTag, buffer.Length);
            return;
        }

        if (_logger.IsEnabled(LogEventLevel.Debug))
        {
            _logger.Debug(
                "TM_CS_SUMMON_CARD_SKILL_LIST ({id}) Length: {length} item_handle={itemHandle} received from {clientTag}",
                (ushort)GamePackets.TM_CS_SUMMON_CARD_SKILL_LIST, buffer.Length, itemHandle, ClientTag);
        }

        // 451 lists base levels; 403 remains the bootstrap/learned-skill packet.
        if (_services.CreatureService is { } creatures)
        {
            _ = creatures.SendCardSkillListAsync(this, itemHandle);
        }
    }

    private void SyncVisibleObjects()
    {
        using var _ = ServerMetrics.Visibility("objects");
        _services.NpcSpawnService.Sync(this);
        _services.MonsterSpawnService.Sync(this);
        _services.FieldPropService.Sync(this);
        _services.GroundItemService.Sync(this);
    }

    private void HandleTargeting(byte[] buffer)
    {
        if (buffer.Length != 11) return;
        var target = GameActionPackets.ReadTargetHandle(buffer);
        ConnectionInfo.TargetHandle = target;

        if (target == 0)
        {
            _services.CombatService.StopAttack(this);
        }
    }

    internal void HandleCancelAction(byte[] buffer)
    {
        if (buffer.Length != 11) return;
        var handle = GameActionPackets.ReadCancelActionHandle(buffer);
        _logger.Verbose("{clientTag} cancelled action for handle {handle}", ClientTag, handle);
        if (handle != ConnectionInfo.CharacterHandle)
        {
            if (_services.CreatureService?.OwnsSummon(this, handle) != true) return;
            _services.CreatureService.SummonAttack(this, handle, 0);
            _services.SkillCastService?.CancelSummonCast(this, handle);
            return;
        }
        _services.CombatService.StopAttack(this);

        // onCancelAction also cancels the cast in progress (StructCreature::CancelSkill).
        _services.SkillCastService?.CancelCast(this);
    }

    private void HandleResurrection(byte[] buffer)
    {
        if (!GameActionPackets.TryReadResurrection(buffer, out var request))
        {
            SendResult((ushort)GamePackets.TM_CS_RESURRECTION, (ushort)ResultCode.InvalidArgument);
            return;
        }

        _services.ResurrectionService.Resurrect(this, request);
    }

    private void HandleEmotion(byte[] buffer)
    {
        if (!GameActionPackets.TryReadEmotion(buffer, out var emotion))
        {
            _logger.Warning("Malformed emotion packet received from {clientTag}", ClientTag);
            return;
        }

        // The emotion value is opaque: neither rzu nor NGemity validates a range and the client 7.3
        // resolves the animation and the local message itself, so it is echoed verbatim. No TS_SC_RESULT
        // is sent — nothing identifies an acknowledgement for 1202 and the 1201 alone plays the animation.
        _services.PlayerVisibilityService.SendToObservers(this,
            GameCharacterPackets.BuildEmotion(ConnectionInfo.CharacterHandle, emotion), includeSelf: true);
        _logger.Debug("TM_CS_EMOTION ({id}) Length: {length} received from {clientTag}: emotion={emotion}",
            (ushort)GamePackets.TM_CS_EMOTION, buffer.Length, ClientTag, emotion);
    }

    /// <summary>
    /// TM_CS_RANKING_TOP_RECORD (5000): the client asks for the top records of one ranking and expects a
    /// single TM_SC_RANKING_TOP_RECORD (5001) — no TS_SC_RESULT, and no state is armed on its side.
    /// Donation type 0 reads the persisted monthly score ledger; scores use c_fixed10 units.
    /// The official reward roster (1) and unsupported Hunta types do not return invented score lists.
    /// </summary>
    internal void HandleRankingTopRecord(byte[] buffer)
    {
        if (!GameActionPackets.TryReadRankingTopRecord(buffer, out var request))
        {
            // A length other than 8 cannot come from the 7.3 client; the specification decides no answer
            // for it, and a TS_SC_RESULT tagged 5000 has no established display.
            _logger.Warning("Malformed ranking top record request received from {clientTag} (Length: {length})",
                ClientTag, buffer.Length);
            return;
        }

        _ = SendDonationRankingAsync(request.RankingType);

        _logger.Debug(
            "TM_CS_RANKING_TOP_RECORD ({id}) Length: {length} received from {clientTag}: ranking_type={rankingType}",
            (ushort)GamePackets.TM_CS_RANKING_TOP_RECORD, buffer.Length, ClientTag, request.RankingType);
    }

    private async Task SendDonationRankingAsync(sbyte type)
    {
        var handle = ConnectionInfo.CharacterHandle; var name = ConnectionInfo.CharacterName;
        try
        {
            var packet = _services.DonationRankingService is { } ranking
                ? await ranking.GetAsync(handle, type) : null;
            if (packet is not null && ConnectionInfo.CharacterHandle == handle && ConnectionInfo.CharacterName == name)
                Connection.Send(packet);
        }
        catch (Exception ex) { _logger.Error(ex, "Could not read donation ranking for {Client}", ClientTag); }
    }

    /// <summary>
    /// TM_CS_REQUEST_FARM_INFO (6000), the creature farm window asking for its content — the client sends it on
    /// open and on every refresh (SFrame.exe 0x6109f0). The answer is a TM_SC_FARM_INFO (6001) filled from the
    /// farm's storage (<see cref="Navislamia.Game.Services.Creatures.CreatureFarmService"/>): one entry per
    /// deposited invocation, and the 8-byte empty frame when the farm holds none.
    ///
    /// A frame whose length is not 7 is malformed, not a request: the client writes the length in hard and no
    /// reference establishes an answer for it, so it is only logged.
    /// </summary>
    private async Task HandleRequestFarmInfoAsync(byte[] buffer)
    {
        if (!GameFarmPackets.HasNoPayload(buffer))
        {
            _logger.Warning("Malformed TM_CS_REQUEST_FARM_INFO ({id}) Length: {length} received from {clientTag}",
                (ushort)GamePackets.TM_CS_REQUEST_FARM_INFO, buffer.Length, ClientTag);
            return;
        }

        _logger.Debug("TM_CS_REQUEST_FARM_INFO ({id}) Length: {length} received from {clientTag}",
            (ushort)GamePackets.TM_CS_REQUEST_FARM_INFO, buffer.Length, ClientTag);

        var farm = _services.CreatureFarmService;
        if (farm is null)
        {
            // A harness without a farm answers the empty frame, as the socle did before the table existed.
            Connection.Send(GameFarmPackets.BuildEmptyFarmInfo());
            return;
        }

        // Started without being awaited by the receive loop: what it throws would go unobserved.
        try
        {
            await farm.SendFarmInfoAsync(this);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not answer the creature farm request of {clientTag}", ClientTag);
        }
    }

    private async Task InFarmAsync(Func<byte[], Task> handler, byte[] buffer)
    {
        var info = ConnectionInfo;
        await info.FarmLock.WaitAsync();
        try
        {
            await handler(buffer);
        }
        finally
        {
            info.FarmLock.Release();
        }
    }

    /// <summary>
    /// TM_CS_FOSTER_CREATURE (6002), the farm's "assign" button: the card to leave in the farm and the ticket
    /// and cracker stacks it consumes. A well formed frame is always answered with TM_SC_RESULT_FOSTER (6003) —
    /// 8 bytes, <c>1</c> for an accepted deposition and <c>0</c> for a refusal, the values the reference fixes.
    /// A malformed frame (truncated, counters against the length) is logged and left unanswered, this deposit's
    /// convention for what the parser rejects.
    /// <para>
    /// The gesture itself — the card, the ticket cost of the summon's key, the two stacks, the slot and the
    /// write — belongs to <see cref="Navislamia.Game.Services.Creatures.ICreatureFarmDepositService"/>; the
    /// refusal is answered here, so that no failure path can leave the client without its 6003.
    /// </para>
    /// </summary>
    private async Task HandleFosterCreatureAsync(byte[] buffer)
    {
        if (!GameFarmPackets.TryReadFosterCreature(buffer, out var request))
        {
            _logger.Warning("Malformed TM_CS_FOSTER_CREATURE ({id}) Length: {length} received from {clientTag}",
                (ushort)GamePackets.TM_CS_FOSTER_CREATURE, buffer.Length, ClientTag);
            return;
        }

        // Six properties: guarded, or the argument array is built before the level check.
        if (_logger.IsEnabled(LogEventLevel.Debug))
        {
            _logger.Debug(
                "TM_CS_FOSTER_CREATURE ({id}) Length: {length} received from {clientTag}: card_handle={cardHandle} " +
                "tickets={tickets} crackers={crackers}",
                (ushort)GamePackets.TM_CS_FOSTER_CREATURE, buffer.Length, ClientTag, request.CreatureCardHandle,
                request.Tickets.Length, request.Crackers.Length);
        }

        var deposit = _services.CreatureFarmDepositService;
        if (deposit is null)
        {
            // A harness with no deposition service can validate nothing: refuse rather than claim the card was
            // taken in. Only a host that wired no farm reaches this.
            Connection.Send(GameFarmPackets.BuildResultFoster(GameFarmPackets.FosterResultRefused));
            return;
        }

        var taken = false;
        try
        {
            taken = await deposit.FosterCreatureAsync(this, request);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not deposit card {cardHandle} for {clientTag}",
                request.CreatureCardHandle, ClientTag);
        }

        Connection.Send(GameFarmPackets.BuildResultFoster(taken
            ? GameFarmPackets.FosterResultAccepted
            : GameFarmPackets.FosterResultRefused));
    }

    /// <summary>
    /// TM_CS_RETRIEVE_CREATURE (6004), the farm's "regain" button: the card the player takes back. The frame is
    /// read bounded to its 11 bytes, the retrieval runs through the farm's seam, and the answer is
    /// TM_SC_RESULT_RETRIEVE (6005) — 1 when the card was taken back, 0 on any refused exit
    /// (<see cref="Navislamia.Game.Services.Creatures.ICreatureFarmService.RetrieveCreatureAsync"/>).
    /// <para>
    /// A frame whose length is not 11 is malformed, not a request: the client builds only that one form and the
    /// 7.3 server never tests the length, so a malformed one is only logged and nothing is answered. A well
    /// formed one is <b>always</b> answered, including when the retrieval throws — a refused answer is better
    /// than a client left without one.
    /// </para>
    /// </summary>
    private async Task HandleRetrieveCreatureAsync(byte[] buffer)
    {
        if (!GameFarmPackets.TryReadRetrieveCreature(buffer, out var creatureCardHandle))
        {
            _logger.Warning("Malformed TM_CS_RETRIEVE_CREATURE ({id}) Length: {length} received from {clientTag}",
                (ushort)GamePackets.TM_CS_RETRIEVE_CREATURE, buffer.Length, ClientTag);
            return;
        }

        // Four properties: guarded, or the argument array is built before the level check.
        if (_logger.IsEnabled(LogEventLevel.Debug))
        {
            _logger.Debug(
                "TM_CS_RETRIEVE_CREATURE ({id}) Length: {length} received from {clientTag}: card_handle={cardHandle}",
                (ushort)GamePackets.TM_CS_RETRIEVE_CREATURE, buffer.Length, ClientTag, creatureCardHandle);
        }

        var characterHandle = ConnectionInfo.CharacterHandle;
        var characterName = ConnectionInfo.CharacterName;
        var farm = _services.CreatureFarmService;
        var retrieved = false;
        if (farm is null)
        {
            // A harness without a farm: nothing could be taken back, and the refusal says so.
            _logger.Warning("TM_CS_RETRIEVE_CREATURE ({id}) received from {clientTag} without a farm service",
                (ushort)GamePackets.TM_CS_RETRIEVE_CREATURE, ClientTag);
        }
        else
        {
            try
            {
                retrieved = await farm.RetrieveCreatureAsync(this, creatureCardHandle);
            }
            catch (Exception exception)
            {
                _logger.Error(exception, "Could not retrieve card {cardHandle} for {clientTag}",
                    creatureCardHandle, ClientTag);
            }
        }

        // The session may have moved on while the farm was being written: the answer goes to the same one.
        if (ConnectionInfo.CharacterHandle == characterHandle && ConnectionInfo.CharacterName == characterName)
        {
            Connection.Send(GameFarmPackets.BuildResultRetrieve(retrieved
                ? GameFarmPackets.RetrieveResultAccepted
                : GameFarmPackets.RetrieveResultRefused));
        }
    }

    /// <summary>
    /// TM_CS_NURSE_CREATURE (6006), the farm's "ministration" buttons (one per farm slot in the client): the
    /// same 11-byte frame as 6004, carrying the handle of the card being ministered. The answer the client
    /// always waits for is the 8-byte TM_SC_RESULT_NURSE (6007) carrying 0 FAILED, 1 NO_REWARD or 2 REWARDED
    /// (<see cref="Navislamia.Game.Services.Creatures.CreatureFarmService.NurseAsync"/>). A frame whose length
    /// is not 11 is malformed, not a request: the client writes the length in hard, and no reference
    /// establishes an answer to one, so it is only logged and never answered.6 (the repository's silence
    /// policy).
    /// </summary>
    private async Task HandleNurseCreatureAsync(byte[] buffer)
    {
        if (!GameFarmPackets.TryReadNurseCreature(buffer, out var creatureCardHandle))
        {
            _logger.Warning("Malformed TM_CS_NURSE_CREATURE ({id}) Length: {length} received from {clientTag}",
                (ushort)GamePackets.TM_CS_NURSE_CREATURE, buffer.Length, ClientTag);
            return;
        }

        // Four properties: guarded, or the argument array is built before the level check.
        if (_logger.IsEnabled(LogEventLevel.Debug))
        {
            _logger.Debug(
                "TM_CS_NURSE_CREATURE ({id}) Length: {length} received from {clientTag}: card_handle={cardHandle}",
                (ushort)GamePackets.TM_CS_NURSE_CREATURE, buffer.Length, ClientTag, creatureCardHandle);
        }

        var farm = _services.CreatureFarmService;
        if (farm is null)
        {
            // A harness without a farm owes the verdict all the same: FAILED leaves the client silent.
            Connection.Send(GameFarmPackets.BuildResultNurse(NurseResult.Failed));
            return;
        }

        // Started without being awaited by the receive loop: what it throws would go unobserved.
        try
        {
            await farm.NurseAsync(this, creatureCardHandle);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not answer the nursing request of {clientTag}", ClientTag);
        }
    }

    /// <summary>
    /// TM_CS_REQUEST_FARM_MARKET (6008), the farm window's shop button: official onRequestFarmMarket answers with the
    /// TM_SC_MARKET (250) of the creature_farm market, npc_handle 0 (GameMessage.cpp:11943-11952).
    /// </summary>
    private void HandleRequestFarmMarket(byte[] buffer)
    {
        if (!GameFarmPackets.HasNoPayload(buffer))
        {
            _logger.Warning("Malformed TM_CS_REQUEST_FARM_MARKET ({id}) Length: {length} received from {clientTag}",
                (ushort)GamePackets.TM_CS_REQUEST_FARM_MARKET, buffer.Length, ClientTag);
            return;
        }

        _logger.Debug("TM_CS_REQUEST_FARM_MARKET ({id}) Length: {length} received from {clientTag}",
            (ushort)GamePackets.TM_CS_REQUEST_FARM_MARKET, buffer.Length, ClientTag);
        _services.CreatureFarmService?.OpenMarket(this);
    }

    private void HandleAttackRequest(byte[] buffer)
    {
        if (buffer.Length != 15 || ConnectionInfo.CharacterHp <= 0) return;
        var target = GameAttackPackets.ReadAttackTarget(buffer);

        // onAttackRequest: a handle other than the character's names one of its summons.
        var attacker = buffer.Length >= 11 ? BinaryPrimitives.ReadUInt32LittleEndian(buffer.AsSpan(7, 4)) : 0;
        if (attacker != 0 && attacker != ConnectionInfo.CharacterHandle
            && _services.CreatureService is { } creatures && creatures.OwnsSummon(this, attacker))
        {
            creatures.SummonAttack(this, attacker, target);
            return;
        }

        if (attacker != ConnectionInfo.CharacterHandle)
        { Connection.Send(GameStateResultPackets.CantAttack(attacker, target, ResultCode.NotOwn)); return; }
        if (target == 0) _services.CombatService.StopAttack(this);
        else _services.CombatService.StartAttack(this, target);
    }

    /// <summary>
    /// TM_CS_COMPETE_REQUEST (4500), the duel invitation: <c>compete_type</c> at offset 7 and the target's name as
    /// a fixed 31-byte C string at offset 8, given to <c>CompeteService.Request</c>. Without that service it is refused with
    /// the code the client displays (<see cref="GameCompetePackets.RequestRefusalCode"/>).
    /// <para>
    /// A malformed frame (length other than 39, or a name without its NUL inside the 31 bytes) is only logged. The server
    /// never emits a 4500: the 7.3 client does not route that id.
    /// </para>
    /// </summary>
    private void HandleCompeteRequest(byte[] buffer)
    {
        if (!GameCompetePackets.TryReadRequest(buffer, out var request))
        {
            _logger.Warning("Malformed compete request received from {clientTag} (Length: {length})", ClientTag,
                buffer.Length);
            return;
        }

        // compete_type is not validated: the 7.3 client copies it without testing it and every observed frame
        // carries 0. Its domain is not established, so the value is only logged.
        _logger.Debug(
            "TM_CS_COMPETE_REQUEST ({id}) Length: {length} received from {clientTag}: competeType={competeType}, requestee={requestee}",
            (ushort)GamePackets.TM_CS_COMPETE_REQUEST, buffer.Length, ClientTag, request.CompeteType,
            request.Requestee);

        if (_services.CompeteService is { } compete)
        {
            compete.Request(this, request);
            return;
        }

        SendResult((ushort)GamePackets.TM_CS_COMPETE_REQUEST, (ushort)GameCompetePackets.RequestRefusalCode);
    }

    /// <summary>
    /// TM_CS_COMPETE_ANSWER (4502), the answer to an invitation: <c>compete_type</c> at offset 7 and
    /// <c>answer_type</c> at offset 8. A value outside the three the client emits is logged as a warning, a malformed frame
    /// (length other than 9) is only logged.
    /// </summary>
    private void HandleCompeteAnswer(byte[] buffer)
    {
        if (!GameCompetePackets.TryReadAnswer(buffer, out var answer))
        {
            _logger.Warning("Malformed compete answer received from {clientTag} (Length: {length})", ClientTag,
                buffer.Length);
            return;
        }

        if (!GameCompetePackets.IsObservedAnswerType(answer.AnswerType))
        {
            _logger.Warning(
                "TM_CS_COMPETE_ANSWER ({id}) from {clientTag} carries an answer type outside the observed values 0, 1 and 2: {answerType}",
                (ushort)GamePackets.TM_CS_COMPETE_ANSWER, ClientTag, answer.AnswerType);
        }

        _logger.Debug(
            "TM_CS_COMPETE_ANSWER ({id}) Length: {length} received from {clientTag}: competeType={competeType}, answerType={answerType}",
            (ushort)GamePackets.TM_CS_COMPETE_ANSWER, buffer.Length, ClientTag, answer.CompeteType,
            answer.AnswerType);

        if (_services.CompeteService is { } compete)
        {
            compete.Answer(this, answer);
            return;
        }

        SendResult((ushort)GamePackets.TM_CS_COMPETE_ANSWER, (ushort)GameCompetePackets.AnswerRefusalCode);
    }

    /// <summary><c>szTarget</c> of <c>TS_CS_CHAT_REQUEST</c>: 21 bytes, then <c>request_id</c>.</summary>
    private const int WhisperTargetSize = 21;

    private void HandleChatRequest(byte[] buffer)
    {
        if (buffer.Length < 32)
        {
            return;
        }

        var input = buffer.AsSpan(7);
        var count = input[22];
        var type = input[23];
        if (count == 0 || input.Length < 24 + count)
        {
            return;
        }

        var message = GameChatPackets.Text.GetString(input.Slice(24, count)).TrimEnd('\0');
        if (type != (byte)ChatType.Whisper && message.StartsWith('/')
            && _services.GuildService?.TryHandleCommand(this, message) == true) return;

        // The messenger window has no opcode either: /add_friend, /del_friend, /add_denial, /del_denial and the
        // @FRIEND answers.
        if (type != (byte)ChatType.Whisper && message.StartsWith('/')
            && _services.FriendService?.TryHandleCommand(this, message) == true) return;

        // The party window has no opcode: it sends /pcreate, /pinvite, /pjoin... as chat lines and parses
        // the @PARTY answers. They are player commands, not GM ones.
        if (type != (byte)ChatType.Whisper && message.StartsWith('/')
            && _services.PartyService.TryHandleCommand(this, message))
        {
            return;
        }

        // A line starting with '/' is a GM command, never relayed as chat (NGemity's rule,
        // WorldSession::onChatRequest). The handler awaits the database for /item, so it is fired and not
        // awaited here: the receive loop must not wait on it.
        if (GmCommandParser.IsCommand(type, message))
        {
            _ = _services.GmCommandService.HandleAsync(this, message,
                _networkService.AuthorizedGameClients.Values);
            return;
        }

        var info = ConnectionInfo;
        if (info.CharacterHandle == 0 || string.IsNullOrEmpty(message))
        {
            return;
        }

        info.ArrivedAt = null;
        if (info.ChatBlockRemaining(ServerClock.Now) is var remaining and > 0)
        {
            Connection.Send(GameChatPackets.BuildChat("@SYSTEM", (byte)ChatType.Normal,
                $"@1654\v#@player_name@#\v{info.CharacterName}\v#@remaining_time@#\v{remaining}"));
            SendResult((ushort)GamePackets.TM_CS_CHAT_REQUEST, (ushort)ResultCode.BlockChat);
            return;
        }

        // The client reads <...> as markup: a player's own is shown as text.
        message = message.Replace('<', '(').Replace('>', ')');
        if (_services.ChatLimitService?.Allows(this, type, message) == false) return;

        if (type == (byte)ChatType.Yell)
        {
            SendYell(GameChatPackets.BuildChatLocal(info.CharacterHandle, type, message));
            return;
        }

        if (type == (byte)ChatType.Normal)
        {
            var reply = GameChatPackets.BuildChatLocal(info.CharacterHandle, type, message);
            Connection.Send(reply);
            foreach (var peer in _services.PlayerVisibilityService.Index.PeersInViewOf(info.CharacterHandle))
            {
                if (_services.PlayerVisibilityService.Registry.TryResolve(peer.Handle, out var recipient))
                {
                    recipient.Connection.Send(reply);
                }
            }
            return;
        }

        // A game master's global line and whisper go out on CHAT_GM / CHAT_GM_WHISPER (GameMessage.cpp:6607, :6706),
        // which the client marks as staff speech; the routing below still reads the requested type.
        var shown = StaffRoles.Of(info.CharacterPermission) < StaffRole.GameMaster ? type : type switch
        {
            (byte)ChatType.Global => (byte)ChatType.Gm,
            (byte)ChatType.Whisper => (byte)ChatType.GmWhisper,
            _ => type
        };
        var chat = GameChatPackets.BuildChat(info.CharacterName, shown, message);
        if (type == (byte)ChatType.Whisper)
        {
            // szTarget is 21 bytes and request_id follows it: the name ends at its first NUL, never at the
            // end of a wider slice, or a non-zero request_id would be read as a last character.
            var targetField = input.Slice(0, WhisperTargetSize);
            var nul = targetField.IndexOf((byte)0);
            var target = GameChatPackets.Text.GetString(nul < 0 ? targetField : targetField.Slice(0, nul));

            // NGemity WorldSession::onChatRequest: the line goes to the target alone and the sender gets a
            // result on the chat request, Success or NotExist — the message is not echoed back to them.
            foreach (var recipient in _services.PlayerVisibilityService.Registry.Online)
            {
                if (string.Equals(recipient.ConnectionInfo.CharacterName, target,
                    StringComparison.OrdinalIgnoreCase))
                {
                    // CHAT_WHISPER: a target blocking the sender refuses it with RESULT_ACCESS_DENIED.
                    if (_services.FriendService?.Blocks(recipient, this) == true)
                    {
                        SendResult((ushort)GamePackets.TM_CS_CHAT_REQUEST, (ushort)ResultCode.AccessDenied);
                        return;
                    }

                    // A silenced player hears, but cannot answer: the sender is told.
                    if (recipient.ConnectionInfo.ChatBlockRemaining(ServerClock.Now) > 0)
                    {
                        Connection.Send(GameChatPackets.BuildChat("@SYSTEM", (byte)ChatType.Normal,
                            $"@690000153\v#@player_name@#\v{recipient.ConnectionInfo.CharacterName}"));
                    }

                    recipient.Connection.Send(chat);
                    SendResult((ushort)GamePackets.TM_CS_CHAT_REQUEST, (ushort)ResultCode.Success);
                    return;
                }
            }

            SendResult((ushort)GamePackets.TM_CS_CHAT_REQUEST, (ushort)ResultCode.NotExist);
            return;
        }

        foreach (var recipient in _services.PlayerVisibilityService.Registry.Online)
        {
            var other = recipient.ConnectionInfo;
            var deliver = type switch
            {
                (byte)ChatType.Global or (byte)ChatType.Advertisement => true,
                (byte)ChatType.Party => info.PartyId is not null && info.PartyId == other.PartyId,
                (byte)ChatType.Guild => info.GuildId is > 0 && info.GuildId == other.GuildId,
                (byte)ChatType.AttackTeam => _services.GuildService?.SameAttackTeam(this, recipient) == true,
                // onChatRequest: "invalid chatting message", said to nobody.
                _ => false
            };
            if (deliver) recipient.Connection.Send(chat);
        }
    }

    /// <summary>
    /// <c>GameRule::CHAT_YELL_RANGE</c>: a shout carries 40 regions around (<c>SendYellChatMessage</c>, the same in the
    /// Epic 7 server), far beyond what is seen.
    /// </summary>
    private const int YellRegions = 40;

    private void SendYell(byte[] frame)
    {
        var now = ServerClock.Now;
        var info = ConnectionInfo;
        var (x, y) = Services.Buffs.SkillCastRangeRules.PlayerPosition(info, now);
        static int Region(float position) => (int)(position / WorldVisibility.RegionSize);
        Connection.Send(frame);
        foreach (var recipient in _services.PlayerVisibilityService.Registry.Clients)
        {
            var other = recipient.ConnectionInfo;
            if (ReferenceEquals(recipient, this) || other.Layer != info.Layer) continue;
            var (otherX, otherY) = Services.Buffs.SkillCastRangeRules.PlayerPosition(other, now);
            if (Math.Abs(Region(otherX) - Region(x)) <= YellRegions && Math.Abs(Region(otherY) - Region(y)) <= YellRegions)
            {
                recipient.Connection.Send(frame);
            }
        }
    }

    private async void HandleSetProperty(byte[] buffer)
    {
        const int maxClientInfoLength = 4096;
        if (!GameStatPackets.TryReadSetProperty(buffer, out var name, out var value))
        {
            _logger.Warning("Malformed property update received from {clientTag}", ClientTag);
            return;
        }

        if (!string.Equals(name, "client_info", StringComparison.Ordinal) || value.Length > maxClientInfoLength)
        {
            _logger.Warning("Rejected property {name} ({length} bytes) from {clientTag}", name, value.Length,
                ClientTag);
            return;
        }

        try
        {
            if (!await _services.CharacterService.UpdateClientInfoAsync(ConnectionInfo.CharacterName, value))
            {
                _logger.Warning("Could not persist client settings for {character} from {clientTag}",
                    ConnectionInfo.CharacterName, ClientTag);
            }
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not persist client settings for {character} from {clientTag}",
                ConnectionInfo.CharacterName, ClientTag);
        }
    }

    private async Task HandleHideEquipInfoAsync(byte[] buffer)
    {
        if (!GameActionPackets.TryReadHideEquipInfo(buffer, out var hideEquipFlag))
        {
            _logger.Warning("Malformed hide-equip update received from {clientTag}", ClientTag);
            return;
        }

        var flag = unchecked((int)hideEquipFlag);

        try
        {
            // Neither reference server answers 221, and no TS_SC_RESULT is identified for it: the one
            // established acknowledgement is the 222 echo, which the client already handles at bootstrap.
            Connection.Send(GameCharacterPackets.BuildHideEquipInfo(ConnectionInfo.CharacterHandle, flag));

            if (!await _services.CharacterService.UpdateHideEquipFlagAsync(ConnectionInfo.CharacterName, flag))
            {
                _logger.Warning("Could not persist the hide-equip flag for {character} from {clientTag}",
                    ConnectionInfo.CharacterName, ClientTag);
            }
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not handle the hide-equip flag for {character} from {clientTag}",
                ConnectionInfo.CharacterName, ClientTag);
        }
    }

    private async Task HandleTradeAsync(byte[] buffer)
    {
        if (!PlayerTradePackets.TryRead(buffer, out var request))
        {
            _logger.Warning("TS_TRADE ({id}) of {length} bytes from {clientTag} refused: {size} expected",
                (ushort)GamePackets.TM_TRADE, buffer.Length, ClientTag, PlayerTradePackets.Size);
            return;
        }

        try
        {
            await _services.PlayerTradeService.HandleAsync(this, request);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Trade step {mode} of {clientTag} failed", request.Mode, ClientTag);
        }
    }

    private readonly System.Threading.Lock _entryLock = new();
    private TaskCompletionSource _entry;

    /// <summary>
    /// Reserves the entry of a character into the world. A modified client asking for a second one while the first is
    /// loading, while the character plays or while it is being saved would read back an older one, with the gold it has
    /// spent since.
    /// </summary>
    public bool TryBeginWorldEntry()
    {
        lock (_entryLock)
        {
            if (_entry is not null || Released || ConnectionInfo.CharacterHandle != 0
                || Volatile.Read(ref _returnToLobbyInProgress) != 0) return false;
            _entry = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return true;
        }
    }

    public void EndWorldEntry()
    {
        lock (_entryLock)
        {
            _entry?.TrySetResult();
            _entry = null;
        }
    }

    /// <summary>
    /// The entry failed: nothing was played and part of the character may be missing, so it leaves unsaved. The client waits for
    /// an answer that will not come, or stands in a world that lacks something: it is refused, then shown out.
    /// </summary>
    public void FailWorldEntry(ushort request)
    {
        _entryFailed = true;
        if (ConnectionInfo.CharacterHandle == 0) SendResult(request, (ushort)ResultCode.DBError);
        Connection.Disconnect();
    }

    private volatile bool _entryFailed;

    /// <summary>A character half loaded cannot be saved: leaving waits until it has entered.</summary>
    private Task WorldEntryAsync()
    {
        lock (_entryLock) return _entry?.Task ?? Task.CompletedTask;
    }

    public override async void OnDisconnect()
    {
        try
        {
            await StepAsync("the wait", LingerAsync);
            await ExitAsync("while disconnecting");
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not cleanly disconnect {clientTag}", ClientTag);
        }
        finally
        {
            base.OnDisconnect();
        }
    }

    private readonly System.Threading.Lock _exitLock = new();
    private Task _exit;

    /// <summary>The last time the player leaves the world: once, whether the connection closes or the server stops.</summary>
    private Task ExitAsync(string operation)
    {
        lock (_exitLock) return _exit ??= Task.Run(() => LeaveWorldAsync(operation));
    }

    /// <summary>
    /// The server stops: the connection closes, so no request changes the character any more, and the task ends once it is
    /// saved. A fight holds nobody back.
    /// </summary>
    public Task LeaveForShutdownAsync()
    {
        Connection.Disconnect();
        return ExitAsync("while the server stops");
    }

    /// <summary>
    /// The server ends before this character is saved: what it holds goes to a file at once, whatever its save becomes.
    /// </summary>
    public void RescueUnsaved()
    {
        lock (_exitLock)
        {
            if (_exit is { IsCompleted: true }) return;
        }

        var info = ConnectionInfo;
        if (_entryFailed || info.CharacterHandle == 0) return;
        Rescue("creatures", info.CreatureProgress());
        Rescue("character", info.ReadProgress());
    }

    /// <summary>A player who may not leave yet stays in the world, where it can still be struck, whatever its connection.</summary>
    private async Task LingerAsync()
    {
        if (_services.LogoutService is not { } logout) return;
        await WorldEntryAsync();
        var linger = logout.Linger(ConnectionInfo);
        if (linger <= TimeSpan.Zero) return;
        _logger.Information("{clientTag} may not leave yet: its character stays {seconds} s", ClientTag, linger.TotalSeconds);
        await Task.Delay(linger);
    }

    /// <summary>25 and 26: onRequestLogoutTimer. The client counts the seconds of a refusal down, then leaves.</summary>
    private void AnswerLogoutRequest(ushort request)
    {
        var wait = _services.LogoutService?.Request(ConnectionInfo) ?? 0;
        SendResult(request, (ushort)(wait == 0 ? ResultCode.Success : ResultCode.CoolTime), wait);
    }

    /// <summary>
    /// Takes the character out of the world, then saves it. Each step stands alone: whatever one service fails at, the
    /// others still let go of the player and the save still happens.
    /// </summary>
    private async Task LeaveWorldAsync(string operation)
    {
        await StepAsync("the world entry", WorldEntryAsync);
        Step("the attack", () => _services.CombatService.StopAttack(this));
        Step("the aggro", () => _services.CombatService.DropAggro(this));
        Step("the duel", () => _services.CompeteService?.Leave(this, Navislamia.Game.Services.Compete.CompeteEndType.Logout));
        var secondSummon = Task.CompletedTask;
        Step("the creatures", () => secondSummon = _services.CreatureService?.OnWorldExit(this) ?? Task.CompletedTask);
        // It may put its penalty on the player, so the states are let go of after it.
        Step("HuntaHolic", () => _services.HuntaholicService?.OnWorldExit(this));
        Step("the casts", () => _services.SkillCastService.Unregister(this));

        // Every observer is told before the asynchronous save and the socket cleanup. An open booth closes before, so
        // its watchers receive their 709.
        Step("the booth", () => _services.BoothTradeService.CloseBooth(this));
        Step("the trade", () => _services.PlayerTradeService?.CancelFor(this));
        Step("the view", () => _services.PlayerVisibilityService.LeaveWorld(this));
        Step("the party", () => _services.PartyService?.OnWorldExit(this));
        Step("the friends", () => _services.FriendService?.OnWorldExit(this));
        await StepAsync("the guild", () => _services.GuildService?.OnWorldExitAsync(this));
        Step("the private room", () => _services.DungeonRooms?.OnWorldExit(this));
        Step("the channel", () => _services.ChannelManager?.Leave(this));
        await StepAsync("the quests", () => _services.QuestService?.LeaveWorldAsync(this));
        await StepAsync("the second creature", () => secondSummon);
        await SaveProgressSafelyAsync(operation);
    }

    private void Step(string what, Action leave)
    {
        try
        {
            leave();
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not settle {what} of {clientTag}", what, ClientTag);
        }
    }

    private async Task StepAsync(string what, Func<Task> leave)
    {
        try
        {
            await (leave() ?? Task.CompletedTask);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not settle {what} of {clientTag}", what, ClientTag);
        }
    }

    private async Task ReturnToLobbyAsync()
    {
        var info = ConnectionInfo;
        var mayLeave = true;
        Step("the wait", () => mayLeave = _services.LogoutService?.CanLeave(info) ?? true);
        // onReturnLobby: unanswered while the wait is not over.
        if (!mayLeave) return;

        if (Interlocked.CompareExchange(ref _returnToLobbyInProgress, 1, 0) != 0)
        {
            return;
        }

        try
        {
            _logger.Debug("{clientTag} returning to character selection", ClientTag);
            await LeaveWorldAsync("before returning to character selection");
            ConnectionInfo = info.ForNextCharacter();
            SendResult((ushort)GamePackets.TM_CS_RETURN_LOBBY, (ushort)ResultCode.Success);
            _logger.Debug("{clientTag} completed the character selection transition", ClientTag);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not return {clientTag} to character selection", ClientTag);
        }
        finally
        {
            lock (_saveLock) _leavingWorld = false;
            Volatile.Write(ref _returnToLobbyInProgress, 0);
        }
    }

    private readonly System.Threading.Lock _saveLock = new();
    private Task _periodicSave = Task.CompletedTask;
    private bool _periodicSaveRunning;
    private bool _leavingWorld;

    /// <summary>
    /// The periodic save (<see cref="Navislamia.Game.Services.PeriodicSaveService"/>, official <c>StructPlayer::Save</c>
    /// from <c>onProcess</c>): states and progress, while the character stays in the world. One at a time; none while
    /// the character leaves, whose own save waits for the one in flight so an older snapshot never lands last.
    /// </summary>
    public Task SavePeriodicallyAsync()
    {
        lock (_saveLock)
        {
            if (_leavingWorld || _periodicSaveRunning || ConnectionInfo.CharacterHandle == 0) return Task.CompletedTask;
            _periodicSaveRunning = true;
            // It yields at once, so the lock only covers its start: the exit save cannot miss it.
            return _periodicSave = RunPeriodicSaveAsync();
        }
    }

    private async Task RunPeriodicSaveAsync()
    {
        try
        {
            await Task.Yield();
            await SaveStateAsync("periodically", leaving: false);
        }
        finally
        {
            lock (_saveLock) _periodicSaveRunning = false;
        }
    }

    internal async Task SaveProgressSafelyAsync(string operation)
    {
        Task periodic;
        lock (_saveLock)
        {
            _leavingWorld = true;
            periodic = _periodicSave;
        }

        try { await periodic; }
        catch (Exception exception) { _logger.Error(exception, "Periodic save failed before saving {clientTag}", ClientTag); }
        var info = ConnectionInfo;
        Task renaming; lock (info.NameChangeLock) renaming = info.NameChangeCompletion;
        try { await renaming; }
        catch (Exception exception) { _logger.Error(exception, "Name change failed before saving {clientTag}", ClientTag); }
        try { await info.LeaveAsync().WaitAsync(TimeSpan.FromSeconds(10)); }
        catch (TimeoutException) { _logger.Error("An operation of {clientTag} never ended, saved without it", ClientTag); }
        if (_entryFailed) return;
        await StepAsync("the event areas", () => _services.EventAreaService?.LeaveWorldAsync(this));
        await StepAsync("the worn gear", () => _services.EtherealWear?.FlushAsync(this));
        await SaveStateAsync(operation, leaving: true);
    }

    private async Task SaveStateAsync(string operation, bool leaving)
    {
        var info = ConnectionInfo;
        try
        {
            await _services.SkillCastService.SaveBuffsAsync(this);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not save buffs {operation} for {clientTag}", operation, ClientTag);
        }
        try
        {
            await (_services.CreatureService?.SaveAsync(this) ?? Task.CompletedTask);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not save the creatures {operation} for {clientTag}", operation, ClientTag);
            if (leaving) Rescue("creatures", info.CreatureProgress());
        }
        try
        {
            await _services.CharacterService.SaveProgressAsync(info.CharacterName,
                leaving ? info.CloseProgress : info.ReadProgress);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not save progress {operation} for {clientTag}", operation, ClientTag);
            if (leaving) Rescue("character", info.CloseProgress());
        }
        await StepAsync("the item clocks", () => info.HasItemClocks
            ? _services.CharacterService.SaveItemClocksAsync(info.CharacterName, leaving) : Task.CompletedTask);
        await StepAsync("the chat block", () =>
            _services.CharacterService.SaveChatBlockTimeAsync(info.CharacterName, info.ChatBlockRemaining(ServerClock.Now)));
    }

    /// <summary>The database refused the last save of a character, after its retries: what it held is kept in a file.</summary>
    private void Rescue(string what, object state)
    {
        try
        {
            _logger.Error("What {what} {name} held is in {file}", what, ConnectionInfo.CharacterName,
                Navislamia.Game.Services.Maintenance.RescueFile.Write(ConnectionInfo.CharacterName, what, state));
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not write the rescue file of {clientTag}", ClientTag);
        }
    }

    private async Task HandlePutonItemAsync(byte[] packet)
    {
        if (!GameActionPackets.TryReadPutonItem(packet, out var request))
        {
            SendResult((ushort)GamePackets.TM_CS_PUTON_ITEM, (ushort)ResultCode.InvalidArgument);
            return;
        }

        try
        {
            // onPutonItem: a target other than the character is one of its summons. Routed here: EquipmentService
            // cannot depend on the creatures (combat → death drop → equipment cycle).
            if (request.TargetHandle != 0 && request.TargetHandle != ConnectionInfo.CharacterHandle
                && _services.CreatureService is { } creatures)
            {
                await creatures.EquipItemAsync(this, request);
            }
            else
            {
                await _services.EquipmentService.EquipAsync(this, request);
            }
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not process equip for {clientTag}", ClientTag);
        }
    }

    private async Task HandlePutonItemSetAsync(byte[] packet)
    {
        if (!GameActionPackets.TryReadPutonItemSet(packet, out var handles))
        {
            SendResult((ushort)GamePackets.TM_CS_PUTON_ITEM_SET, (ushort)ResultCode.InvalidArgument);
            return;
        }

        try
        {
            await _services.EquipmentService.EquipSetAsync(this, handles);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not process equipment set for {clientTag}", ClientTag);
        }
    }

    private async Task HandlePutonCardAsync(byte[] packet)
    {
        if (!GameActionPackets.TryReadPutonCard(packet, out var request))
        {
            SendResult((ushort)GamePackets.TM_CS_PUTON_CARD, (ushort)ResultCode.InvalidArgument);
            return;
        }

        try
        {
            await _services.BeltService.PutOnAsync(this, request);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not put a card on the belt of {clientTag}", ClientTag);
        }
    }

    private async Task HandleArrangeItemAsync(byte[] packet)
    {
        if (!GameActionPackets.TryReadArrangeItem(packet, out var isStorage))
        {
            SendResult((ushort)GamePackets.TM_CS_ARRANGE_ITEM, (ushort)ResultCode.InvalidArgument);
            return;
        }

        try
        {
            await _services.InventoryService.ArrangeAsync(this, isStorage);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not process arrange item for {clientTag}", ClientTag);
        }
    }

    private async Task HandleEraseItemAsync(byte[] packet)
    {
        if (!GameActionPackets.TryReadEraseItem(packet, out var requests))
        {
            SendResult((ushort)GamePackets.TM_CS_ERASE_ITEM, (ushort)ResultCode.InvalidArgument);
            return;
        }

        try
        {
            await _services.InventoryService.EraseAsync(this, requests);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not process erase item for {clientTag}", ClientTag);
        }
    }

    /// <summary>
    /// <c>TM_CS_SELL_ITEM</c> (252), one frame per sold item (the client loops over its trade lines). The
    /// frame is read and bounded here; the gesture — the price, the erase, the gold and the two answers —
    /// belongs to <c>IMarketSellService</c>.
    /// </summary>
    private async Task HandleSellItemAsync(byte[] packet)
    {
        if (!GameTradePackets.TryReadSellItem(packet, out var itemHandle, out var sellCount))
        {
            SendResult((ushort)GamePackets.TM_CS_SELL_ITEM, (ushort)ResultCode.InvalidArgument);
            return;
        }

        try
        {
            await _services.MarketSellService.SellAsync(this, itemHandle, sellCount);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not process sell item for {clientTag}", ClientTag);
        }
    }

    private async Task HandleTakeItemAsync(byte[] packet)
    {
        if (!GameActionPackets.TryReadTakeItem(packet, out var takerHandle, out var itemHandle))
        {
            SendResult((ushort)GamePackets.TM_CS_TAKE_ITEM, (ushort)ResultCode.InvalidArgument);
            return;
        }

        // IsItemPickable, for the player only: its pet collects whatever the master does.
        if ((takerHandle == 0 || takerHandle == ConnectionInfo.CharacterHandle)
            && (!CanAct() || ConnectionInfo.IsSitting || ConnectionInfo.IsUsingSkill))
        {
            SendResult((ushort)GamePackets.TM_CS_TAKE_ITEM, (ushort)ResultCode.NotActable, unchecked((int)itemHandle));
            return;
        }

        try
        {
            await _services.GroundItemService.TakeAsync(this, takerHandle, itemHandle);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not process take item for {clientTag}", ClientTag);
        }
    }

    /// <summary>
    /// TM_CS_DONATE_REWARD (259): the rewards the player confirmed in the donation window, slot indices and quantities,
    /// bought with moral points by <c>ItemDonateService</c>. The client waits for the result of request 259.
    /// </summary>
    private void HandleDonateReward(byte[] packet)
    {
        const ushort requestId = (ushort)GamePackets.TM_CS_DONATE_REWARD;

        if (!GameActionPackets.TryReadDonateReward(packet, out var rewards))
        {
            _logger.Debug("Refused a non conforming TM_CS_DONATE_REWARD ({id}) Length: {length} from {clientTag}",
                requestId, packet.Length, ClientTag);
            SendResult(requestId, (ushort)ResultCode.InvalidArgument);
            return;
        }

        _logger.Debug("TM_CS_DONATE_REWARD ({id}) Length: {length} with {count} reward(s) received from {clientTag}",
            requestId, packet.Length, rewards.Length, ClientTag);

        foreach (var reward in rewards)
        {
            _logger.Debug("Donation reward slot {rewardType} carries {count} for {clientTag}",
                reward.RewardType, reward.Count, ClientTag);
        }

        // onDonateReward: the moral points buy the reward items.
        if (_services.ItemDonateService is { } donations)
        {
            _ = AnswerDonateRewardAsync(donations, rewards);
            return;
        }

        SendResult(requestId, (ushort)ResultCode.Success);
    }

    private async Task AnswerDonateRewardAsync(IItemDonateService donations,
        GameActionPackets.DonateRewardEntry[] rewards)
    {
        var result = ResultCode.DBError;
        try { result = await donations.RewardAsync(this, rewards); }
        catch (Exception exception) { _logger.Error(exception, "Could not process donate reward for {clientTag}", ClientTag); }
        SendResult((ushort)GamePackets.TM_CS_DONATE_REWARD, (ushort)result);
    }

    private async Task HandleDropItemAsync(byte[] packet)
    {
        if (!GameActionPackets.TryReadDropItem(packet, out var request))
        {
            SendResult((ushort)GamePackets.TM_CS_DROP_ITEM, (ushort)ResultCode.InvalidArgument);
            return;
        }

        // onDropItem: the client never drops nothing, and the official server jails whoever does.
        if (request.Count == 0 && _services.BotJailService?.Convict(this, "dropped zero items") == true) return;

        try
        {
            await _services.GroundItemService.DropFromInventoryAsync(this, request.ItemHandle,
                request.Count);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not process drop item for {clientTag}", ClientTag);
        }
    }

    /// <summary>
    /// TM_CS_AUCTION_BID (1306), 19 bytes: a bid on an announcement (<c>AuctionService</c>), the only act of the family whose
    /// answer is a TM_SC_RESULT naming the request.
    /// </summary>
    private void HandleAuctionBid(byte[] buffer)
    {
        if (!GameAuctionPackets.TryReadAuctionBid(buffer, out var auctionUid, out var price))
        {
            SendResult((ushort)GamePackets.TM_CS_AUCTION_BID, (ushort)ResultCode.InvalidArgument);
            return;
        }

        if (_logger.IsEnabled(LogEventLevel.Debug))
        {
            _logger.Debug(
                "TM_CS_AUCTION_BID ({id}) Length: {length} received from {clientTag}: auction_uid={auctionUid}, price={price}",
                (ushort)GamePackets.TM_CS_AUCTION_BID, buffer.Length, ClientTag, auctionUid, price);
        }

        if (_services.AuctionService is { } auctions) _ = auctions.BidAsync(this, auctionUid, price);
    }

    private async Task HandleDropQuestAsync(byte[] packet)
    {
        if (!GameActionPackets.TryReadDropQuest(packet, out var request))
        {
            SendResult((ushort)GamePackets.TM_CS_DROP_QUEST, (ushort)ResultCode.InvalidArgument);
            return;
        }

        try
        {
            await _services.QuestService.DropQuestAsync(this, request);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not process drop quest for {clientTag}", ClientTag);
        }
    }

    /// <summary>
    /// <c>TM_CS_QUEST_INFO</c> (604): the player selected a quest in the journal and pressed
    /// <c>quest_info_button</c>. The official <c>onQuestInfo</c> answers with the quest's page (<c>TS_SC_DIALOG</c>),
    /// which is also where a quest without an NPC is handed in.
    /// </summary>
    private void HandleQuestInfo(byte[] packet)
    {
        if (!GameActionPackets.TryReadQuestInfo(packet, out var request))
        {
            _logger.Warning("Malformed quest info request received from {clientTag} (Length: {length})",
                ClientTag, packet.Length);
            return;
        }

        _logger.Debug("TM_CS_QUEST_INFO ({id}) Length: {length} received from {clientTag}: code={code}",
            (ushort)GamePackets.TM_CS_QUEST_INFO, packet.Length, ClientTag, request.Code);
        if (request.Code != 0) _services.NpcDialogService.ShowQuestInfo(this, request.Code);
    }

    /// <summary>
    /// <c>TM_CS_END_QUEST</c> (605): the confirmation button of the quest window. A frame of another length
    /// than 12 is refused with <c>InvalidArgument</c> like a malformed 603; everything else is judged by the
    /// quest service.
    /// </summary>
    private async Task HandleEndQuestAsync(byte[] packet)
    {
        if (!GameActionPackets.TryReadEndQuest(packet, out var request))
        {
            _logger.Warning("Malformed end quest request received from {clientTag} (Length: {length})",
                ClientTag, packet.Length);
            SendResult((ushort)GamePackets.TM_CS_END_QUEST, (ushort)ResultCode.InvalidArgument);
            return;
        }

        try
        {
            await _services.QuestService.EndQuestAsync(this, request);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not process end quest for {clientTag}", ClientTag);
        }
    }

    /// <summary>
    /// TM_CS_AUCTION_INSTANT_PURCHASE (1308), 11 bytes: an announcement bought at its fixed price
    /// (<c>AuctionService</c>). The client reads a TM_SC_RESULT naming 1308.
    /// </summary>
    private void HandleAuctionInstantPurchase(byte[] buffer)
    {
        if (!GameAuctionPackets.TryReadAuctionInstantPurchase(buffer, out var auctionUid))
        {
            SendResult((ushort)GamePackets.TM_CS_AUCTION_INSTANT_PURCHASE, (ushort)ResultCode.InvalidArgument);
            return;
        }

        if (_logger.IsEnabled(LogEventLevel.Debug))
        {
            _logger.Debug(
                "TM_CS_AUCTION_INSTANT_PURCHASE ({id}) Length: {length} received from {clientTag}: auction_uid={auctionUid}",
                (ushort)GamePackets.TM_CS_AUCTION_INSTANT_PURCHASE, buffer.Length, ClientTag, auctionUid);
        }

        if (_services.AuctionService is { } auctions)
            _ = auctions.InstantPurchaseAsync(this, unchecked((int)auctionUid));
    }

    /// <summary><c>IsActable</c>.</summary>
    private bool CanAct() => ConnectionInfo.CharacterHp > 0
        && _services.SkillCastService?.IsHelpless(ConnectionInfo) != true;

    /// <summary>
    /// <c>TM_CS_START_BOOTH</c> (700). The frame is read and judged before anything is stored, and a
    /// refusal is answered with <c>TS_SC_RESULT</c> carrying the request id, because the family has no
    /// acknowledgement packet at all: <c>703</c>, <c>708</c>, <c>709</c> and <c>710</c> are the only
    /// answers the 7.3 client can receive, and an accepted <c>700</c> is answered with nothing.
    /// </summary>
    private void HandleStartBooth(byte[] packet)
    {
        if (_services.DeathmatchService?.IsInDeathmatch(this) == true)
        {
            SendResult((ushort)GamePackets.TM_CS_START_BOOTH, (ushort)ResultCode.NotActableInDeathmatch);
            return;
        }

        if (!BoothRules.TryAcceptStartBooth(packet, ConnectionInfo.CharacterLevel, out var request,
                out var result))
        {
            _logger.Debug("TM_CS_START_BOOTH refused for {clientTag}: {result}", ClientTag, result);
            SendResult((ushort)GamePackets.TM_CS_START_BOOTH, (ushort)result);
            return;
        }

        _ = _services.BoothTradeService.OpenBoothAsync(this, request);
    }

    /// <summary>
    /// <c>TM_CS_STOP_BOOTH</c> (701). Closing with no booth open stays idempotent and answers
    /// <c>Success</c>: it is a deliberate choice, no source fixes it. The items the client declared are
    /// forgotten and nothing is persisted — a booth does not survive the session.
    /// </summary>
    private void HandleStopBooth(byte[] packet)
    {
        if (!BoothPackets.TryReadStopBooth(packet))
        {
            SendResult((ushort)GamePackets.TM_CS_STOP_BOOTH, (ushort)ResultCode.InvalidArgument);
            return;
        }

        var wasOpen = ConnectionInfo.IsBoothOpen;
        _services.BoothTradeService.CloseBooth(this);
        _logger.Debug("TM_CS_STOP_BOOTH from {clientTag}: booth was {state}", ClientTag,
            wasOpen ? "open" : "already closed");
        SendResult((ushort)GamePackets.TM_CS_STOP_BOOTH, (ushort)ResultCode.Success);
    }

    /// <summary>
    /// <c>TM_CS_CHECK_BOOTH_STARTABLE</c> (711), the client's "can a booth be started here?" frame.
    /// It is 7 bytes — the header and nothing else — and the 7.3 client <b>does</b> send it (frame
    /// builder <c>VA 0x48CFD0</c>, one call site <c>0x49A176</c>); it is answered by a
    /// <c>TS_SC_RESULT</c>, as the official <c>onCheckBoothStartable</c> does. A frame whose declared
    /// length is not 7 is logged and dropped rather than refused.
    /// </summary>
    private void HandleCheckBoothStartable(byte[] packet)
    {
        if (!BoothPackets.TryReadCheckBoothStartable(packet))
        {
            _logger.Warning(
                "Malformed TM_CS_CHECK_BOOTH_STARTABLE ({id}) Length: {length} received from {clientTag}",
                (ushort)GamePackets.TM_CS_CHECK_BOOTH_STARTABLE, packet.Length, ClientTag);
            return;
        }

        _services.BoothTradeService.CheckStartable(this);
    }

    private async Task HandleChangeItemPositionAsync(byte[] packet)
    {
        if (!GameActionPackets.TryReadChangeItemPosition(packet, out var request))
        {
            SendResult((ushort)GamePackets.TM_CS_CHANGE_ITEM_POSITION, (ushort)ResultCode.InvalidArgument);
            return;
        }

        try
        {
            await _services.InventoryService.SwapPositionsAsync(this, request);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not process change item position for {clientTag}", ClientTag);
        }
    }

    private async Task HandleStorageAsync(byte[] packet)
    {
        if (!GameActionPackets.TryReadStorage(packet, out var request))
        {
            SendResult((ushort)GamePackets.TM_CS_STORAGE, (ushort)ResultCode.InvalidArgument);
            return;
        }

        // onStorage: only the closing is left to a player who can no longer act.
        if (request.Mode != StorageRules.CloseMode && (!CanAct() || ConnectionInfo.IsUsingSkill))
        {
            SendResult((ushort)GamePackets.TM_CS_STORAGE, (ushort)ResultCode.NotActable, unchecked((int)request.ItemHandle));
            return;
        }

        try
        {
            await _services.StorageService.HandleAsync(this, request);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not process storage request for {clientTag}", ClientTag);
        }
    }

    private async Task HandlePutoffItemAsync(byte[] packet)
    {
        if (!GameActionPackets.TryReadPutoffItem(packet, out var request))
        {
            SendResult((ushort)GamePackets.TM_CS_PUTOFF_ITEM, (ushort)ResultCode.InvalidArgument);
            return;
        }

        try
        {
            if (request.TargetHandle != 0 && request.TargetHandle != ConnectionInfo.CharacterHandle
                && _services.CreatureService is { } creatures)
            {
                await creatures.UnequipItemAsync(this, request);
            }
            else
            {
                await _services.EquipmentService.UnequipAsync(this, request);
            }
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not process unequip for {clientTag}", ClientTag);
        }
    }

    /// <summary>
    /// <c>TM_CS_PUTOFF_CARD</c> (215): the belt slot to empty. The client sends 0xFF for a card it does not find on its
    /// belt; like any slot that holds nothing it changes nothing, and the belt is sent back.
    /// </summary>
    private async Task HandlePutoffCardAsync(byte[] packet)
    {
        if (!GameActionPackets.TryReadPutoffCard(packet, out var position))
        {
            SendResult((ushort)GamePackets.TM_CS_PUTOFF_CARD, (ushort)ResultCode.InvalidArgument);
            return;
        }

        try
        {
            await _services.BeltService.PutOffAsync(this, position);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not take a card off the belt of {clientTag}", ClientTag);
        }
    }

    private async Task HandleUseItemAsync(byte[] packet)
    {
        if (!GameActionPackets.TryReadUseItem(packet, out var request))
        {
            SendResult((ushort)GamePackets.TM_CS_USE_ITEM, (ushort)ResultCode.InvalidArgument);
            return;
        }

        try
        {
            await _services.ItemUseService.UseAsync(this, request);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not process item use for {clientTag}", ClientTag);
        }
    }

    /// <summary>
    /// TM_CS_AUCTION_REGISTER (1309), 32 bytes: the player puts an item up for auction
    /// (<c>AuctionService.RegisterAsync</c>, which judges and answers). Any other length is refused with
    /// <c>InvalidArgument</c>.
    /// </summary>
    private void HandleAuctionRegister(byte[] buffer)
    {
        if (!GameAuctionPackets.TryReadAuctionRegister(buffer, out var itemHandle, out var itemCount,
                out var startPrice, out var instantPurchasePrice, out var durationType))
        {
            SendResult((ushort)GamePackets.TM_CS_AUCTION_REGISTER, (ushort)ResultCode.InvalidArgument);
            return;
        }

        if (_logger.IsEnabled(LogEventLevel.Debug))
        {
            _logger.Debug(
                "TM_CS_AUCTION_REGISTER ({id}) Length: {length} received from {clientTag}: " +
                "item_handle={itemHandle}, item_count={itemCount}, start_price={startPrice}, " +
                "instant_purchase_price={instantPurchasePrice}, duration_type={durationType}",
                (ushort)GamePackets.TM_CS_AUCTION_REGISTER, buffer.Length, ClientTag, itemHandle, itemCount,
                startPrice, instantPurchasePrice, durationType);
        }

        // Three option buttons, index + 1: the client cannot build another value.
        if (durationType is not (1 or 2 or 3) && _logger.IsEnabled(LogEventLevel.Warning))
        {
            _logger.Warning(
                "TM_CS_AUCTION_REGISTER from {clientTag}: duration_type={durationType} is outside the " +
                "measured domain 1..3 of the 7.3 client", ClientTag, durationType);
        }

        // onAuctionRegister: anything but 2 (mid) and 3 (long) runs for the short duration.
        if (_services.AuctionService is { } auctions)
            _ = auctions.RegisterAsync(this, itemHandle, itemCount, startPrice, instantPurchasePrice, durationType);
    }

    /// <summary>TM_CS_ITEM_KEEPING_LIST (1350) / TM_CS_ITEM_KEEPING_TAKE (1352): the auction keeping box (11 bytes each).</summary>
    private void HandleItemKeeping(byte[] buffer, bool take)
    {
        var id = take ? GamePackets.TM_CS_ITEM_KEEPING_TAKE : GamePackets.TM_CS_ITEM_KEEPING_LIST;
        if (!GameAuctionPackets.TryReadItemKeepingRequest(buffer, out var value))
        {
            SendResult((ushort)id, (ushort)ResultCode.InvalidArgument);
            return;
        }

        if (_services.AuctionService is not { } auctions) return;
        _ = take ? auctions.TakeAsync(this, value) : auctions.KeepingListAsync(this, value);
    }

    private async Task HandleBuyItemAsync(byte[] packet)
    {
        if (!GameTradePackets.TryReadBuyItem(packet, out var itemCode, out var buyCount))
        {
            SendResult((ushort)GamePackets.TM_CS_BUY_ITEM, (ushort)ResultCode.InvalidArgument);
            return;
        }

        try
        {
            await _services.MarketTradeService.BuyAsync(this, itemCode, buyCount);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not process item purchase for {clientTag}", ClientTag);
        }
    }

    private async Task HandleDonateItemAsync(byte[] packet)
    {
        if (!GameActionPackets.TryReadDonateItem(packet, out var request))
        {
            SendResult((ushort)GamePackets.TM_CS_DONATE_ITEM, (ushort)ResultCode.InvalidArgument);
            return;
        }

        try
        {
            await _services.ItemDonateService.DonateAsync(this, request);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not process item donation for {clientTag}", ClientTag);
        }
    }

    private async Task HandleBindSkillCardAsync(byte[] packet)
    {
        if (!GameActionPackets.TryReadBindSkillCard(packet, out var request))
        {
            SendResult((ushort)GamePackets.TM_CS_BIND_SKILLCARD, (ushort)ResultCode.InvalidArgument);
            return;
        }

        try
        {
            await _services.SkillCardService.BindAsync(this, request);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not process skill card bind for {clientTag}", ClientTag);
        }
    }

    private async Task HandleUnbindSkillCardAsync(byte[] packet)
    {
        // The 7.3 client builds this request with Length = 15 and writes nothing after offset 14, so a
        // shorter frame is refused rather than partially read.
        if (!GameActionPackets.TryReadUnbindSkillCard(packet, out var request))
        {
            SendResult((ushort)GamePackets.TM_CS_UNBIND_SKILLCARD, (ushort)ResultCode.InvalidArgument);
            return;
        }

        try
        {
            await _services.SkillCardService.UnbindAsync(this, request);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not process skill card unbind for {clientTag}", ClientTag);
        }
    }

    internal void HandleSkill(byte[] packet)
    {
        if (!GameActionPackets.TryReadSkill(packet, out var request))
        {
            return;
        }

        try
        {
            _services.SkillCastService.Cast(this, request);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not process skill {skillId} for {clientTag}", request.SkillId,
                ClientTag);
        }
    }

    private void HandleRemoveState(byte[] packet)
    {
        const ushort requestId = (ushort)GamePackets.TM_CS_REQUEST_REMOVE_STATE;
        if (!GameActionPackets.TryReadRemoveState(packet, out var request))
        {
            // The frame is fixed-size: a 408 of any other length is not a removal request.
            SendResult(requestId, (ushort)ResultCode.InvalidArgument);
            return;
        }

        try
        {
            _services.SkillCastService.RemoveState(this, request);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not process state removal {stateCode} for {clientTag}",
                request.StateCode, ClientTag);
            SendResult(requestId, (ushort)ResultCode.Misc, request.StateCode);
        }
    }

    /// <summary>
    /// TM_CS_HUNTAHOLIC_BEGIN_HUNTING (4011), a bare header: the "start the hunt" button of the instance window. What
    /// follows (4012, 4009, 4007/4006, then 4010) is <c>HuntaholicService.BeginHunting</c>'s; no frame answers the 4011 itself.
    /// </summary>
    private void HandleHuntaholicBeginHunting(byte[] buffer)
    {
        if (!GameHuntaholicPackets.IsBeginHunting(buffer))
        {
            _logger.Warning("Malformed HuntaHolic begin hunting request received from {clientTag} (Length: {length})",
                ClientTag, buffer.Length);
            return;
        }

        _logger.Debug("TM_CS_HUNTAHOLIC_BEGIN_HUNTING ({id}) Length: {length} received from {clientTag}",
            (ushort)GamePackets.TM_CS_HUNTAHOLIC_BEGIN_HUNTING, buffer.Length, ClientTag);
        _services.HuntaholicService?.BeginHunting(this);
    }

    /// <summary>TM_CS_HUNTAHOLIC_LEAVE_LOBBY (4008), header only: out of the lobby.</summary>
    private void HandleHuntaholicLeaveLobby(byte[] buffer)
    {
        if (!GameInstanceGamePackets.HasNoPayload(buffer))
        {
            _logger.Warning("Malformed HuntaHolic leave lobby request received from {clientTag} (Length: {length})",
                ClientTag, buffer.Length);
            return;
        }

        _services.HuntaholicService?.LeaveLobby(this);
    }

    private long CardOfSummon(uint summonHandle)
    {
        lock (ConnectionInfo.SummonLock)
        {
            return ConnectionInfo.CreatureCards.Values.FirstOrDefault(card => card.SummonHandle == summonHandle)?.ItemId ?? 0;
        }
    }

    private async Task HandleLearnSkillAsync(byte[] packet)
    {
        const ushort requestId = (ushort)GamePackets.TM_CS_LEARN_SKILL;
        if (!GameActionPackets.TryReadLearnSkill(packet, out var request))
        {
            SendResult(requestId, (ushort)ResultCode.InvalidArgument);
            return;
        }

        // One at a time, in order: a request sent as soon as the previous one is answered waits for its save to end.
        await _learnSkillLock.WaitAsync();
        try
        {
            // A 402 naming one of this client's summons is the summon's learning (StructSummon::IsLearnableSkill).
            if (_services.CreatureService is not { } creatures || !await creatures.TryLearnSkillAsync(this, request))
            {
                await _services.SkillService.LearnAsync(this, request);
            }
            else if (_services.BeltService is { } belt)
            {
                await belt.RefreshCardAsync(this, CardOfSummon(request.Handle));
            }

        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not process skill learning for {clientTag}", ClientTag);
            SendResult(requestId, (ushort)ResultCode.Misc, request.SkillId);
        }
        finally
        {
            _learnSkillLock.Release();
        }

        if (_services.QuestService is not null) await _services.QuestService.RefreshAsync(this);
    }

    public void SendDisconnectDesription(DisconnectType type)
    {
        var message = new Packet<TS_SC_DISCONNECT_DESC>((ushort)GamePackets.TM_SC_DISCONNECT_DESC, new TS_SC_DISCONNECT_DESC(type));
        SendMessage(message);
    }

    /// <summary>
    /// TM_CS_INSTANCE_GAME_ENTER (4250): the client answers an incoming instance-game message with the
    /// <c>instance_game_type</c> it was handed. The entry shows as a move of the character, not as an answer of its own.
    /// </summary>
    private void HandleInstanceGameEnter(byte[] buffer)
    {
        if (!GameInstanceGamePackets.TryReadEnter(buffer, out var request))
        {
            _logger.Warning("Malformed instance game enter request received from {clientTag} (Length: {length})",
                ClientTag, buffer.Length);
            return;
        }

        _logger.Debug(
            "TM_CS_INSTANCE_GAME_ENTER ({id}) Length: {length} received from {clientTag}: instanceGameType={type}",
            (ushort)GamePackets.TM_CS_INSTANCE_GAME_ENTER, buffer.Length, ClientTag, request.InstanceGameType);
        if (Navislamia.Game.Services.Deathmatch.DeathmatchRules.IsDeathmatchType(request.InstanceGameType)
            && _services.DeathmatchService is { } deathmatch)
        {
            deathmatch.InstanceGameEnter(this, request.InstanceGameType);
            return;
        }

        _services.HuntaholicService?.InstanceGameEnter(this, request.InstanceGameType);
    }

    /// <summary>
    /// TM_CS_INSTANCE_GAME_EXIT (4251) carries no payload and expects no answer: the character is brought back
    /// to the lobby by the server. The frame is only checked for its exact 7-byte form.
    /// </summary>
    private void HandleInstanceGameExit(byte[] buffer)
    {
        if (!GameInstanceGamePackets.HasNoPayload(buffer))
        {
            _logger.Warning("Malformed instance game exit request received from {clientTag} (Length: {length})",
                ClientTag, buffer.Length);
            return;
        }

        _logger.Debug("TM_CS_INSTANCE_GAME_EXIT ({id}) Length: {length} received from {clientTag}",
            (ushort)GamePackets.TM_CS_INSTANCE_GAME_EXIT, buffer.Length, ClientTag);
        if (_services.DeathmatchService is { } deathmatch && deathmatch.IsInDeathmatch(this))
        {
            deathmatch.InstanceGameExit(this);
            return;
        }

        _services.HuntaholicService?.InstanceGameExit(this);
    }

    /// <summary>
    /// TM_CS_HUNTAHOLIC_LEAVE_INSTANCE (4005): the "leave the instance" gesture of the HuntaHolic family,
    /// emitted by the 7.3 client from its instance window and from its scoreboard window. The frame is 7 bytes
    /// — a bare header, no field at all — so there is nothing to read out of it: only the exact length is
    /// checked.
    /// <para>
    /// Nothing is answered and nothing changes state. No reference answers a 4005: the client's own receive
    /// dispatcher routes the id to its "unhandled message" branch, so a server to client 4005 would be logged
    /// by the client as unknown rather than acted upon, and no other packet of the family carries this answer.
    /// The server holds no HuntaHolic lobby or instance state yet, so there is literally nothing to leave —
    /// the same no-op disposition as <see cref="HandleInstanceGameExit"/>. The packet that will eventually
    /// bring the character back (a warp? a location change?) is not established, so none is invented here.
    /// </para>
    /// </summary>
    private void HandleHuntaholicLeaveInstance(byte[] buffer)
    {
        if (!GameHuntaholicPackets.IsLeaveInstance(buffer))
        {
            _logger.Warning("Malformed HuntaHolic leave instance request received from {clientTag} (Length: {length})",
                ClientTag, buffer.Length);
            return;
        }

        _logger.Debug("TM_CS_HUNTAHOLIC_LEAVE_INSTANCE ({id}) Length: {length} received from {clientTag}",
            (ushort)GamePackets.TM_CS_HUNTAHOLIC_LEAVE_INSTANCE, buffer.Length, ClientTag);
        _services.HuntaholicService?.LeaveInstance(this);
    }

    /// <summary>
    /// TM_CS_INSTANCE_GAME_SCORE_REQUEST (4252) is answered by TM_SC_INSTANCE_GAME_SCORE_REQUEST (4253) and by
    /// nothing else: the 4253 is never sent unsolicited. Only <c>holicpoint</c> has a source in 7.3
    /// (CharacterEntity.HuntaholicPoint, the same value the login sequence publishes as the client property
    /// <c>huntaholicpoint</c>). <c>bearroad_ranking</c>, <c>deathmatch_kill_count</c> and
    /// <c>deathmatch_death_count</c> have no source anywhere in 7.3, so they are written as zero — an explicit
    /// placeholder, not a scoring policy.
    /// </summary>
    private async Task HandleInstanceGameScoreRequestAsync(byte[] buffer)
    {
        if (!GameInstanceGamePackets.HasNoPayload(buffer))
        {
            _logger.Warning("Malformed instance game score request received from {clientTag} (Length: {length})",
                ClientTag, buffer.Length);
            return;
        }

        if (ConnectionInfo.CharacterHandle == 0)
        {
            _logger.Warning(
                "Instance game score request received from {clientTag} before the character entered the world",
                ClientTag);
            return;
        }

        // onInstanceGameScoreRequest: the session's points (a purchase or a hunt may have moved them since the last
        // save) and the rank among the online players, the RankingManager this server does not have.
        var holicPoint = GameInstanceGamePackets.ToWireHolicPoint(ConnectionInfo.HuntaholicPoint);
        var ranking = _services.HuntaholicService?.Ranking(this) ?? 0u;
        var kills = (uint)Math.Max(0, ConnectionInfo.DeathmatchKills);
        var deaths = (uint)Math.Max(0, ConnectionInfo.DeathmatchDeaths);
        await Task.CompletedTask;

        Connection.Send(GameInstanceGamePackets.BuildScoreResponse(holicPoint, ranking, kills, deaths));
        _logger.Debug(
            "TM_SC_INSTANCE_GAME_SCORE_REQUEST ({id}) Length: {length} sent to {clientTag}: holicpoint={holicpoint}",
            (ushort)GamePackets.TM_SC_INSTANCE_GAME_SCORE_REQUEST, GameInstanceGamePackets.ScoreResponseLength,
            ClientTag, holicPoint);
    }

    /// <summary>
    /// TM_CS_HUNTAHOLIC_INSTANCE_LIST (4000), 11 bytes: the lobby window asks for a page of its room list, page 1 when it
    /// opens. <c>HuntaholicService.InstanceList</c> answers with the 4001.
    /// </summary>
    private void HandleHuntaholicInstanceList(byte[] buffer)
    {
        if (!GameHuntaholicPackets.TryReadHuntaholicInstanceList(buffer, out var page))
        {
            _logger.Warning("Malformed HuntaHolic instance list request received from {clientTag} (Length: {length})",
                ClientTag, buffer.Length);
            return;
        }

        if (_logger.IsEnabled(LogEventLevel.Debug))
        {
            _logger.Debug(
                "TM_CS_HUNTAHOLIC_INSTANCE_LIST ({id}) Length: {length} page={page} received from {clientTag}",
                (ushort)GamePackets.TM_CS_HUNTAHOLIC_INSTANCE_LIST, buffer.Length, page, ClientTag);
        }

        _services.HuntaholicService?.InstanceList(this, page);
    }

    /// <summary>The last refused walk logged as a warning, and the refusals held back since (per session).</summary>
    private long _lastMoveRefusalWarning = long.MinValue;
    private int _heldBackMoveRefusals;

    /// <summary>A warning every <see cref="MoveRefusalWarningInterval"/> at most, per session.</summary>
    internal static readonly TimeSpan MoveRefusalWarningInterval = TimeSpan.FromSeconds(10);

    /// <summary>
    /// A refused walk is a warning, but at most one per session every ten seconds, with the count of those held back
    /// in between (the others go to Debug). A client sending refused walks in a loop — a cheat, or the load test's
    /// straight-line bots, 2 719 of them in the 500-client run — would otherwise flood the log with one line each.
    /// </summary>
    private void LogMoveRefusal(object verdict, float claimedX, float claimedY, float serverX, float serverY)
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp();
        if (now - _lastMoveRefusalWarning >= (long)(MoveRefusalWarningInterval.TotalSeconds * System.Diagnostics.Stopwatch.Frequency))
        {
            var heldBack = _heldBackMoveRefusals;
            _heldBackMoveRefusals = 0;
            _lastMoveRefusalWarning = now;
            _logger.Warning("{clientTag} move refused ({verdict}): claimed ({x}, {y}), server has ({sx}, {sy}); " +
                            "{heldBack} more refusal(s) since the previous warning",
                ClientTag, verdict, claimedX, claimedY, serverX, serverY, heldBack);
            return;
        }

        _heldBackMoveRefusals++;
        if (_logger.IsEnabled(LogEventLevel.Debug))
        {
            _logger.Debug("{clientTag} move refused ({verdict}): claimed ({x}, {y}), server has ({sx}, {sy})",
                ClientTag, verdict, claimedX, claimedY, serverX, serverY);
        }
    }

    /// <summary>
    /// TM_CS_SECURITY_NO (9005): bounded secret view, forwarded only for a pending 9004 challenge.
    /// Official Game/Message/GameMessage.cpp:5833-5849,11499-11545. The frame is erased in finally.
    /// </summary>
    private void HandleSecurityNo(byte[] buffer)
    {
        try
        {
            if (!GameSecurityPackets.TryReadSecurityNo(buffer, out var mode, out var securityNo))
            {
                _logger.Warning("Malformed security password received from {clientTag} (Length: {length})",
                    ClientTag, buffer.Length);
                return;
            }

            _logger.Debug(
                "TM_CS_SECURITY_NO ({id}) Length: {length} received from {clientTag}: mode={mode} securityNoLength={securityNoLength}",
                (ushort)GamePackets.TM_CS_SECURITY_NO, buffer.Length, ClientTag, mode, securityNo.Length);
            _services.SecurityNoService?.Submit(this, mode, securityNo);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
        }
    }

    /// <summary>
    /// TM_CS_HUNTAHOLIC_JOIN_INSTANCE (4004), 28 bytes: the player picked a room of the lobby list, with a fixed 17-byte
    /// password, all zeroes for a public room. The password is never logged; only its presence is.
    /// </summary>
    private void HandleHuntaholicJoinInstance(byte[] buffer)
    {
        if (!GameHuntaholicPackets.TryReadJoinInstance(buffer, out var request))
        {
            _logger.Warning(
                "Malformed HuntaHolic join instance request received from {clientTag} (Length: {length})",
                ClientTag, buffer.Length);
            return;
        }

        // Five properties: guarded, or the argument array is built before the level check.
        if (_logger.IsEnabled(LogEventLevel.Debug))
        {
            _logger.Debug(
                "TM_CS_HUNTAHOLIC_JOIN_INSTANCE ({id}) Length: {length} received from {clientTag}: " +
                "instanceNo={instanceNo} hasPassword={hasPassword}",
                (ushort)GamePackets.TM_CS_HUNTAHOLIC_JOIN_INSTANCE, buffer.Length, ClientTag, request.InstanceNo,
                request.HasPassword);
        }

        _services.HuntaholicService?.JoinInstance(this, request.InstanceNo,
            GameHuntaholicServerPackets.ReadJoinPassword(buffer));
    }

    /// <summary>
    /// TM_CS_HUNTAHOLIC_CREATE_INSTANCE (4003): the player validated the room creation window. The password is never
    /// logged; only its presence is.
    /// </summary>
    private void HandleHuntaholicCreateInstance(byte[] buffer)
    {
        if (!GameHuntaholicPackets.TryReadCreateInstance(buffer, out var request))
        {
            _logger.Warning("Malformed HuntaHolic create instance request received from {clientTag} (Length: {length})",
                ClientTag, buffer.Length);
            return;
        }

        _logger.Debug(
            "TM_CS_HUNTAHOLIC_CREATE_INSTANCE ({id}) Length: {length} received from {clientTag}: " +
            "name={name} maxMemberCount={maxMemberCount} hasPassword={hasPassword}",
            (ushort)GamePackets.TM_CS_HUNTAHOLIC_CREATE_INSTANCE, buffer.Length, ClientTag, request.Name,
            request.MaxMemberCount, request.HasPassword);
        _services.HuntaholicService?.CreateInstance(this, request.Name, request.MaxMemberCount,
            GameHuntaholicServerPackets.ReadCreatePassword(buffer));
    }
}
