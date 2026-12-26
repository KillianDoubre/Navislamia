using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Extensions;
using Navislamia.Game.Network.Interfaces;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Auth;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Network.Packets.Interfaces;
using Navislamia.Game.Services;
using Navislamia.Game.Services.ReturnPoints;
using Serilog;

namespace Navislamia.Game.Network.Clients.Actions;

public class GameActions : IActions
{
    private readonly ILogger _logger = Log.ForContext<GameActions>();
    private readonly ICharacterService _characterService;
    private readonly IBannedWordsRepository _bannedWordsRepository;
    private readonly IStatService _statService;
    private readonly INpcSpawnService _npcSpawnService;
    private readonly IMonsterSpawnService _monsterSpawnService;
    private readonly NetworkService _networkService;
    private readonly GameServices _services;

    private readonly Dictionary<ushort, Action<GameClient, IPacket>> _actions = new();

    public GameActions(NetworkService networkService, GameServices services)
    {
        _services = services;
        _networkService = networkService;
        _bannedWordsRepository = services.BannedWordsRepository;
        _characterService = services.CharacterService;
        _statService = services.StatService;
        _npcSpawnService = services.NpcSpawnService;
        _monsterSpawnService = services.MonsterSpawnService;

        _actions.Add((ushort)GamePackets.TM_CS_VERSION, OnVersion);
        _actions.Add((ushort)GamePackets.TM_CS_LOGIN, OnLogin);
        _actions.Add((ushort)GamePackets.TM_CS_REPORT, OnReport);
        _actions.Add((ushort)GamePackets.TM_CS_CHARACTER_LIST, OnCharacterList);
        _actions.Add((ushort)GamePackets.TM_CS_CREATE_CHARACTER, OnCreateCharacter);
        _actions.Add((ushort)GamePackets.TM_CS_DELETE_CHARACTER, OnDeleteCharacter);
        _actions.Add((ushort)GamePackets.TM_CS_CHECK_CHARACTER_NAME, OnCheckCharacterName);
        _actions.Add((ushort)GamePackets.TM_CS_ACCOUNT_WITH_AUTH, OnAccountWithAuth);
    }

    public void Execute(Client client, IPacket packet)
    {
        if (_actions.TryGetValue(packet.Id, out var action))
        {
            action?.Invoke(client as GameClient, packet);
        }
    }

    private void OnVersion(GameClient client, IPacket packet)
    {
    }

    private async Task SaveReturnPointAsync(GameClient client, string characterName, ReturnPoint point)
    {
        try
        {
            await _characterService.SaveReturnPointAsync(characterName, point);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not save the return point of {clientTag}", client.ClientTag);
        }
    }

    /// <summary>
    /// The action table takes <c>void</c> handlers, so each asynchronous one is an <c>async void</c> shell
    /// around a <c>Task</c>: an exception escaping an <c>async void</c> is rethrown on the thread pool and
    /// terminates the whole server, not just this client's request.
    /// </summary>
    private async void OnLogin(GameClient client, IPacket packet)
    {
        if (!client.TryBeginWorldEntry())
        {
            _logger.Warning("{clientTag} asked to enter the world again", client.ClientTag);
            return;
        }

        try
        {
            await OnLoginAsync(client, packet);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "World entry failed for {clientTag}", client.ClientTag);
            client.FailWorldEntry(packet.Id);
        }
        finally
        {
            client.EndWorldEntry();
        }
    }

    private async Task OnLoginAsync(GameClient client, IPacket packet)
    {
        var msg = packet.GetDataStruct<TS_CS_LOGIN>();

        // Only the character entering the world, not every character of the account with all its items.
        var character = await _characterService.GetCharacterForWorldEntryAsync(client.ConnectionInfo.AccountName,
            msg.Name);

        if (character == null)
        {
            _logger.Warning("Enter game failed: character {name} not found for ({account}) {clientTag}", msg.Name,
                client.ConnectionInfo.AccountName, client.ClientTag);
            client.SendResult(packet.Id, (ushort)ResultCode.AccessDenied);
            return;
        }

        // DB_Login::readEquipItemList: every worn item is judged again, and one that no longer qualifies (a lost
        // level, a changed rule, a slot taken twice) is not worn — before anything reads the equipment.
        if (_services.EquipmentService is { } equipment)
        {
            await equipment.RevalidateWornItemsAsync(character);
        }

        // Then the belt's cards, put on one by one: the belt that opens their slots is judged by now.
        if (_services.BeltService is { } belt)
        {
            await belt.RestoreAsync(client.ConnectionInfo, character);
        }

        // on_login: a character without rx/ry gets its race's town as its return point. It is written at
        // once, like the script's set_flag.
        var hasReturnPoint = ReturnPointRules.TryRead(character.FlagList, out var returnPoint);
        if (!hasReturnPoint)
        {
            returnPoint = ReturnPointRules.LoginTown(character.Race, Random.Shared);
            _ = SaveReturnPointAsync(client, character.CharacterName, returnPoint);
        }

        var position = character.Position ?? new[] { 0, 0, 0 };
        var savedInUserLimitChannel = position.Length >= 2 && _services.ChannelManager is { } cm
            && cm.GetChannelId(position[0], position[1]) is var savedCid && savedCid != 0
            && cm.GetChannelType(savedCid) == Navislamia.Game.DataAccess.Entities.Enums.ChannelType.UserLimit;
        // Private layers belong to this process's live rooms. A saved layer after a crash cannot
        // recreate its ownership or monsters; recover at the return point instead (user-limited channels
        // keep their position and pick a live channel layer below).
        if (character.Layer != 0 && !savedInUserLimitChannel)
        {
            character.Layer = 0;
            position = new[] { returnPoint.X, returnPoint.Y, 0 };
        }
        if (position.Length < 3 || (position[0] == 0 && position[1] == 0 && position[2] == 0))
        {
            position = new[] { returnPoint.X, returnPoint.Y, 0 };
        }

        // DB_Login: a character saved inside HuntaHolic comes back on its level's lobby layer, and from the dungeon
        // to the lobby itself (the hunt it left was quit when it logged out).
        var layer = (byte)character.Layer;
        if (_services.HuntaholicService is { } huntaholic)
        {
            var placed = huntaholic.PlaceAtLogin(character.Lv > 0 ? character.Lv : 1, position[0], position[1], layer,
                returnPoint.X, returnPoint.Y);
            position = new[] { (int)placed.X, (int)placed.Y, position[2] };
            layer = placed.Layer;
        }

        // DB_Login (802-810, 2355-2365): a character saved in a Deathmatch leaves it, and the DM-only items are purged.
        if (_services.DeathmatchService is { } deathmatch)
        {
            var placed = await deathmatch.PlaceAtLoginAsync(character, position[0], position[1], layer,
                returnPoint.X, returnPoint.Y);
            position = new[] { (int)placed.X, (int)placed.Y, position[2] };
            layer = placed.Layer;
        }

        // DB_Login (ChannelManager::GetProperLayer): a character logging in inside a user-limited channel
        // (e.g. Trainee Island 1000) takes the lowest layer under capacity.
        if (_services.ChannelManager is { } channels)
        {
            layer = channels.PlaceAtLogin(position[0], position[1], layer);
        }

        var level = character.Lv > 0 ? character.Lv : 1;
        var statResult = _statService.Compute(character);
        var stats = statResult.Total;
        var hp = (int)stats.MaxHp;
        var mp = (int)stats.MaxMp;

        var info = client.ConnectionInfo;
        info.OpenProgress();
        _statService.Seed(info, character);
        _services.CarriedWeightService?.Seed(info, character.Items);
        info.CharacterHandle = (uint)character.Id;
        info.WearFrame = GameCharacterPackets.BuildWearInfo((uint)character.Id, character);
        info.GuildId = character.GuildId;
        info.CharacterName = character.CharacterName;
        info.CharacterHp = hp;
        info.CharacterMaxHp = hp;
        info.CharacterMp = mp;
        info.CharacterLevel = level;
        info.CharacterRace = character.Race;
        info.CharacterJob = (int)character.CurrentJob;
        info.CharacterJobLevel = character.Jlv;
        info.CharacterExp = character.Exp;
        info.CharacterJp = character.Jp;
        info.CharacterTalentPoint = character.TalentPoint;
        info.CharacterGold = character.Gold;
        info.CharacterChaos = character.Chaos;
        info.CharacterStamina = Math.Max(0, character.Stamina);
        info.ArrivedAt = ServerClock.Now;
        info.PkMode = character.PkMode;
        info.ImmoralPoint = character.ImmoralPoint;
        info.PkCount = character.PkCount;
        info.DkCount = character.DkCount;
        info.AutoUsed = character.AutoUsed;
        info.ChatBlockUntil = unchecked(ServerClock.Now + (uint)Math.Clamp((long)character.ChatBlockTime * 100, 0, int.MaxValue));
        info.Layer = layer;
        info.X = position[0];
        info.Y = position[1];
        info.Z = position[2];
        info.DestinationX = info.X;
        info.DestinationY = info.Y;
        info.MoveStartTick = ServerClock.Now;

        // The return point is the rx/ry flags, where TM_CS_RESURRECTION type 0 brings the character back
        // (warp_to_revive_position). The reference revives on layer 0 outside its user-limited channels,
        // which are not modelled.
        info.RespawnX = returnPoint.X;
        info.RespawnY = returnPoint.Y;
        info.RespawnLayer = 0;
        var (dmKills, dmDeaths) = Navislamia.Game.Services.Deathmatch.DeathmatchRules.ReadScores(character.FlagList);
        info.DeathmatchKills = dmKills;
        info.DeathmatchDeaths = dmDeaths;
        info.LearnedSkills.Replace((character.Skills ?? Array.Empty<CharacterSkillEntity>())
            .Select(skill => KeyValuePair.Create(skill.SkillId, skill.Level)));

        // Read again now that /setrole finds this session: a role changed since the row was read would be lost.
        await _characterService.RefreshPermissionAsync(character.CharacterName, permission => info.CharacterPermission = permission);

        await _services.SkillCastService.RestoreBuffsAsync(client);
        _services.DeathmatchService?.PurgeStatesOnLogin(client);
        _statService.Seed(info, character);
        statResult = _statService.Compute(info);
        stats = statResult.Total;
        hp = (int)stats.MaxHp; mp = (int)stats.MaxMp;
        info.CharacterHp = hp; info.CharacterMaxHp = hp; info.CharacterMp = mp;

        var result = new TS_SC_LOGIN_RESULT
        {
            Result = (ushort)ResultCode.Success,
            Handle = (uint)character.Id,
            X = position[0],
            Y = position[1],
            Z = position[2],
            Layer = layer,
            FaceDirection = 0,
            RegionSize = WorldVisibility.RegionSize,
            Hp = hp,
            Mp = mp,
            MaxHp = hp,
            MaxMp = mp,
            Havoc = 0,
            MaxHavoc = 0,
            Sex = character.Sex,
            Race = character.Race,
            SkinColor = (uint)character.SkinColor,
            FaceId = (int)GameCharacterPackets.GetFaceId(character),
            HairId = (int)GameCharacterPackets.GetHairId(character),
            FaceTextureId = character.TextureId,
            Name = character.CharacterName,
            CellSize = 0,
            GuildId = (int)(character.GuildId ?? 0)
        };

        client.Connection.Send(new Packet<TS_SC_LOGIN_RESULT>((ushort)GamePackets.TM_SC_LOGIN_RESULT, result).Data);

        // The visibility socle presents this character to its peers from this snapshot, so a peer reads
        // the very traits this client reads about itself: a session carries no CharacterEntity, and
        // nothing else could build a peer's PLAYER_INFO block.
        info.Appearance = new PlayerAppearance
        {
            Race = (byte)character.Race,
            Sex = (byte)character.Sex,
            SkinColor = (uint)character.SkinColor,
            FaceId = GameCharacterPackets.GetFaceId(character),
            FaceTextureId = (uint)character.TextureId,
            HairId = GameCharacterPackets.GetHairId(character),
            HairColorIndex = (uint)character.HairColorIndex,
            HairColorRgb = (uint)character.HairColorRgb,
            HideEquipFlag = (uint)character.HideEquipFlag,
        };

        var enter = new TS_SC_ENTER_PLAYER
        {
            Type = 0,
            Handle = (uint)character.Id,
            X = result.X,
            Y = result.Y,
            Z = result.Z,
            Layer = layer,
            ObjType = 0,
            Status = ActorStatus.ForPlayer(info),
            FaceDirection = 0,
            Hp = hp,
            MaxHp = hp,
            Mp = mp,
            MaxMp = mp,
            Level = level,
            Race = (byte)character.Race,
            SkinColor = (uint)character.SkinColor,
            IsFirstEnter = 1,
            Energy = info.Energy.Count,
            Sex = (byte)character.Sex,
            FaceId = GameCharacterPackets.GetFaceId(character),
            FaceTextureId = (uint)character.TextureId,
            HairId = GameCharacterPackets.GetHairId(character),
            HairColorIndex = (uint)character.HairColorIndex,
            HairColorRGB = (uint)character.HairColorRgb,
            HideEquipFlag = (uint)character.HideEquipFlag,
            Name = character.CharacterName,
            JobId = (ushort)character.CurrentJob,
            RideHandle = 0,
            GuildId = (uint)(character.GuildId ?? 0)
        };
        client.Connection.Send(new Packet<TS_SC_ENTER_PLAYER>((ushort)GamePackets.TM_SC_ENTER, enter).Data);

        var handle = (uint)character.Id;
        client.Connection.Send(GameStatPackets.BuildStatInfo(handle, stats, StatInfoType.Total));
        client.Connection.Send(GameStatPackets.BuildStatInfo(handle, statResult.ByItem, StatInfoType.ByItem));
        foreach (var inventoryPacket in GameCharacterPackets.BuildInventory(character))
        {
            client.Connection.Send(inventoryPacket);
        }

        _services.SkillCardService?.SendBoundSkillCards(client, handle, character.Items);

        // StructPlayer::Login sends the pet info of every cage: the client registers each pet, and a call only puts it
        // in the world under the same handle.
        if (_services.PetSummonService is { } pets)
        {
            await pets.SendPetInfoAsync(client, character.Items);
        }

        // The formation 303 follows the 301 of every formed summon (SendCharacterInfo), so CreatureService sends it
        // once the cards are loaded: Characters.SummonSlotItemIds holds summon sids, the 303 card handles.
        client.ConnectionInfo.SummonSlots = Array.Empty<long>();
        if (_services.CreatureService is null)
        {
            client.Connection.Send(GameCharacterPackets.BuildEquipSummon(client.ConnectionInfo.SummonSlots));
        }

        client.Connection.Send(info.WearFrame);
        client.Connection.Send(GameCharacterPackets.BuildHideEquipInfo(handle, character.HideEquipFlag));
        client.Connection.Send(GameCharacterPackets.BuildSkinInfo(handle, character.SkinColor));
        client.Connection.Send(GameCharacterPackets.BuildGoldUpdate(character.Gold, character.Chaos));
        client.Connection.Send(GameStatPackets.BuildProperty(handle, "max_chaos", CombatRewards.ChaosCapacity(stats.MaxChaos)));
        client.Connection.Send(GameStatPackets.BuildProperty(handle, "max_stamina", (int)stats.MaxStamina));
        client.Connection.Send(GameStatPackets.BuildProperty(handle, "tp", character.TalentPoint));
        client.Connection.Send(GameStatPackets.BuildProperty(handle, "chaos", character.Chaos));
        client.Connection.Send(GameCharacterPackets.BuildLevelUpdate(handle, character.Lv, character.Jlv));
        client.Connection.Send(GameCharacterPackets.BuildExpUpdate(handle, character.Exp, character.Jp));
        client.Connection.Send(GameStatPackets.BuildProperty(handle, "job", (int)character.CurrentJob));
        client.Connection.Send(GameStatPackets.BuildProperty(handle, "job_level", character.Jlv));

        for (var i = 0; i < 3; i++)
        {
            client.Connection.Send(GameStatPackets.BuildProperty(handle, $"job_{i}", (int)character.PreviousJobs[i]));
            client.Connection.Send(GameStatPackets.BuildProperty(handle, $"jlv_{i}", character.JobLvs[i]));
        }

        if (client.ConnectionInfo.LearnedSkills.Count > 0)
        {
            client.Connection.Send(GameCharacterPackets.BuildSkillList(handle,
                _services.SkillCastService.LearnedSkillEntries(client.ConnectionInfo)));
        }

        client.Connection.Send(GameCharacterPackets.BuildAddedSkillList(handle,
            Navislamia.Game.Services.Belt.BeltRules.ActiveAddedSkills(client.ConnectionInfo)));
        client.Connection.Send(GameCharacterPackets.BuildBeltSlotInfo(character.BeltItemIds));
        _services.SkillCastService.Register(client);
        _services.SkillCastService.SynchronizeBuffs(client);
        _services.WorldEventService?.OnWorldEntry(client);
        _services.BotJailService?.OnWorldEntry(client);
        _ = _services.HiddenVillagePassService?.OnWorldEntryAsync(client);
        client.SendGameTime();
        client.SendTimeSync();

        // DB_Login ends with ChangeLocation: TM_SC_CHANGE_LOCATION (901) and the place's weather (902), resolved from
        // the client map's location polygons.
        if (_services.PlayerLocationService is { } locations)
        {
            locations.Refresh(client);
        }
        else
        {
            client.SendWeatherInfo(0, 0);
        }

        // The client clears its quest container on receive, so the list is emitted whole once per world
        // entry, exactly where the reference does it (NGemity Player::SendLoginProperties,
        // Chihiro/src/Entities/Player/Player.cpp:771).
        await _services.QuestService.SendQuestListAsync(client);
        client.Connection.Send(GameStatPackets.BuildProperty(handle, "hp", hp));
        client.Connection.Send(GameStatPackets.BuildProperty(handle, "mp", mp));
        client.Connection.Send(GameStatPackets.BuildProperty(handle, "max_hp", (int)stats.MaxHp));
        client.Connection.Send(GameStatPackets.BuildProperty(handle, "max_mp", (int)stats.MaxMp));
        client.Connection.Send(GameStatPackets.BuildProperty(handle, "stamina", character.Stamina));
        client.Connection.Send(GameStatPackets.BuildProperty(handle, "max_stamina", (int)stats.MaxStamina));
        client.Connection.Send(GameStatPackets.BuildProperty(handle, "permission", info.CharacterPermission));
        client.Connection.Send(GameStatPackets.BuildProperty(handle, "pk_count", character.PkCount));
        client.Connection.Send(GameStatPackets.BuildProperty(handle, "dk_count", character.DkCount));
        // The daily entries: refilled at login when a 06:00 passed since the logout (DB_Login.cpp:644-711).
        info.HuntaholicPoint = Math.Max(0, character.HuntaholicPoint);
        info.HuntaholicEnterCount = character.HuntaholicEnterCount;
        var localNow = DateTime.Now;
        var owedRefill = Navislamia.Game.Services.Huntaholic.HuntaholicEntryRefill.RefillAfterLogout(
            character.LogoutTime?.ToLocalTime(), localNow);
        if (localNow >= owedRefill)
        {
            info.HuntaholicEnterCount = Navislamia.Game.Services.Huntaholic.HuntaholicEntryRefill.EntriesPerDay;
            info.NextHuntaholicRefill = Navislamia.Game.Services.Huntaholic.HuntaholicEntryRefill.NextRefill(localNow);
        }
        else
        {
            info.NextHuntaholicRefill = owedRefill;
        }

        client.Connection.Send(GameStatPackets.BuildProperty(handle, "huntaholicpoint", info.HuntaholicPoint));
        client.Connection.Send(GameStatPackets.BuildProperty(handle, "huntaholic_ent", info.HuntaholicEnterCount));
        info.EtherealStone = character.EtherealStoneDurability;
        client.Connection.Send(GameStatPackets.BuildProperty(handle, "ethereal_stone", character.EtherealStoneDurability));
        client.Connection.Send(GameStatPackets.BuildProperty(handle, "immoral", MoralityRules.WireValue(info.ImmoralPoint)));
        client.Connection.Send(GameCharacterPackets.BuildStatusChange(handle,
            ActorStatus.ForPlayer(info)));

        await _services.CommercialStorageService.SendContainerAsync(client);

        client.Connection.Send(GameStatPackets.BuildStringProperty(handle, "client_info", character.ClientInfo));

        _logger.Debug("{clientTag} entered game as {name} (lv {lv}) at ({x},{y},{z})", client.ClientTag,
            character.CharacterName, enter.Level, result.X, result.Y, result.Z);

        _services.ChannelManager?.Enter(client, info.X, info.Y, info.Layer);
        _npcSpawnService.Sync(client);
        _monsterSpawnService.Sync(client);

        // The players come last: the new client now knows the world, and every pair exchanges its
        // ENTER through the visibility socle (trigger 1).
        _services.PlayerVisibilityService.EnterWorld(client);

        // Parties live in memory: the member comes back online in the party they left, and
        // ConnectionInfo.PartyId is set from it, never from Characters.PartyId.
        _services.PartyService?.OnWorldEntry(client);
        if (_services.GuildService is { } guilds) await guilds.OnWorldEntryAsync(client);
        // DB_Login reads the lists and SendCharacterInfo sends FLIST, DLIST and the FSTATUS of the players listing this one.
        if (_services.FriendService is { } friends) await friends.OnWorldEntryAsync(client);

        // The creatures: the 301 of each formed summon, the formation 303, and the main summon back beside its
        // master, once the master is in the world.
        if (_services.CreatureService is { } creatures)
        {
            await creatures.OnWorldEntryAsync(client);
        }

        // DB_Login: the formation and the cards held count for the titles once they are loaded.
        if (_services.TitleService is { } titles) await titles.RefreshAsync(client);
        // A portal beside the player is there before the first step.
        _services.FieldPropService?.Sync(client);
        _services.GroundItemService.Sync(client);
        client.Connection.Send(GameCharacterPackets.BuildItemCoolTime(info.ItemCooldowns, ServerClock.Now));
        _services.EventAreaService?.EnterWorld(client);
        if (_services.DonationRewardService is { } donations) await donations.AnnounceAsync(client);
    }

    private void OnReport(GameClient client, IPacket packet)
    {
    }

    private async void OnCharacterList(GameClient client, IPacket packet)
    {
        var message = packet.GetDataStruct<TS_CS_CHARACTER_LIST>();
        try
        {
            // The list is the authenticated account's, never the one the packet names: the field is the client's
            // word, and the names this list records are what a deletion is allowed to touch.
            var account = client.ConnectionInfo.AccountName;
            if (string.IsNullOrEmpty(account))
            {
                _logger.Warning("{clientTag} asked for a character list before its account was verified",
                    client.ClientTag);
                return;
            }

            if (!string.Equals(message.Account, account, StringComparison.Ordinal))
            {
                _logger.Warning("{clientTag} asked for the characters of {requested} while logged in as {account}",
                    client.ClientTag, message.Account, account);
            }

            await SendCharacterListForAccountAsync(client, account);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not load the character list for {clientTag}", client.ClientTag);
        }
    }

    private async Task SendCharacterListForAccountAsync(GameClient client, string accountName)
    {
        var characters = await _characterService.GetCharactersByAccountNameAsync(accountName, true);
        var lobbyCharacters = new List<LobbyCharacterInfo>();

        client.ConnectionInfo.CharacterList.Clear();

        foreach (var character in characters)
        {
            var characterLobbyInfo = new LobbyCharacterInfo
            {
                Level = character.Lv,
                Job = (int)character.CurrentJob,
                JobLevel = character.Jlv,
                ExpPercentage = 0,
                HP = character.Hp,
                MP = character.Mp,
                Permission = character.Permission,
                IsBanned = 0,
                Name = character.CharacterName,
                SkinColor = (uint)character.SkinColor,
                Sex = character.Sex,
                Race = character.Race,
                ModelId = character.Models,
                HairColorIndex = character.HairColorIndex,
                HairColorRGB = (uint)character.HairColorRgb,
                HideEquipFlag = (uint)character.HideEquipFlag,
                TextureID = character.TextureId,
                CreateTime = character.CreatedOn.ToString("yyyy/MM/dd"),
                DeleteTime = character.DeletedOn?.ToString("yyyy/MM/dd") ?? "9999/12/01",
            };

            if (character.Items is not null)
            {
                foreach (var item in character.Items.Where(ItemWearRules.IsWornByPlayer))
                {
                    // LobbyCharacterInfo only carries the 24 visible main slots (0..23); spare weapon slots (24..27)
                    // are not shown in character selection and must be skipped like BuildWearInfo does.
                    var slot = (int)item.WearInfo;
                    if (slot < 0 || slot >= characterLobbyInfo.WearInfo.Length)
                    {
                        continue;
                    }

                    characterLobbyInfo.WearInfo[slot] = (int)item.ItemResourceId;
                    characterLobbyInfo.WearItemEnhanceInfo[slot] = (int)item.Enhance;
                    characterLobbyInfo.WearItemLevelInfo[slot] = (int)item.Level;
                    characterLobbyInfo.WearItemElementalType[slot] = (char)item.ElementalEffectType;
                }
            }

            lobbyCharacters.Add(characterLobbyInfo);

            client.ConnectionInfo.CharacterList.Add(character.CharacterName);
        }

        SendCharacterList(client, lobbyCharacters);
    }

    private void SendCharacterList(GameClient client, List<LobbyCharacterInfo> characterList)
    {
        var charCount = (ushort)characterList.Count;

        var packetStructLength = Marshal.SizeOf<TS_SC_CHARACTER_LIST>();
        var lobbyCharacterStructLength = Marshal.SizeOf<LobbyCharacterInfo>();
        var lobbyCharacterBufferLength = lobbyCharacterStructLength * characterList.Count;

        var data = new TS_SC_CHARACTER_LIST(0, 0, charCount);
        var packet = new Packet<TS_SC_CHARACTER_LIST>(2004, data, packetStructLength + lobbyCharacterBufferLength);

        var charInfoOffset = Marshal.SizeOf<Header>() + packetStructLength;

        foreach (var character in characterList)
        {
            Buffer.BlockCopy(character.StructToByte(), 0, packet.Data, charInfoOffset, lobbyCharacterStructLength);

            charInfoOffset += lobbyCharacterStructLength;
        }

        client.Connection.Send(packet.Data);

    }

    private async void OnCreateCharacter(GameClient client, IPacket packet)
    {
        // One at a time: a burst would count the same characters and pass the limit of the account.
        var gate = client.ConnectionInfo.LobbyLock;
        await gate.WaitAsync();
        try
        {
            await OnCreateCharacterAsync(client, packet);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Character creation failed for {clientTag}", client.ClientTag);
            client.SendResult(packet.Id, (ushort)ResultCode.DBError);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task OnCreateCharacterAsync(GameClient client, IPacket packet)
    {
        if (string.IsNullOrEmpty(client.ConnectionInfo.AccountName))
        {
            client.SendResult(packet.Id, (ushort)ResultCode.AccessDenied);
            return;
        }

        var createMsg = packet.GetDataStruct<TS_CS_CREATE_CHARACTER>();
        // onCreateCharacter judges the name again: 2006 is only what an honest client asks first.
        var verdict = await JudgeNameAsync(createMsg.Info.Name);
        if (verdict != ResultCode.Success)
        {
            client.SendResult(packet.Id, (ushort)verdict);
            return;
        }

        var characterCount = await _characterService.CharacterCountAsync(client.ConnectionInfo.AccountId);

        if (characterCount >= 6)
        {
            _logger.Debug("Character create failed! Limit reached! for ({accountName}) {clientTag} !!!", client.ConnectionInfo.AccountName, client.ClientTag);

            client.SendResult(packet.Id, (ushort)ResultCode.LimitMax);

            return;
        }

        var selectedArmor = createMsg.Info.WearInfo[(int)ItemWearType.Armor];
        var startingStats = _statService.ComputeForNewCharacter(createMsg.Info.Race).Total;

        int defaultArmorId;
        int defaultWeaponId;

        switch ((Race)createMsg.Info.Race)
        {
            case Race.Deva:
                defaultArmorId = selectedArmor == 602 ? 220109 : 220100;
                defaultWeaponId = 106100;
                break;

            case Race.Gaia:
                defaultArmorId = selectedArmor == 602 ? 240109 : 240100;
                defaultWeaponId = 112100;
                break;

            case Race.Asura:
                defaultArmorId = selectedArmor == 602 ? 230109 : 230100;
                defaultWeaponId = 103100;
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(createMsg.Info.Race));
        }

        // on_first_login: each race starts at its own point of the Island of Trainees, and its first return
        // point is that start ±30. Layer 0: the island's user-limited channels (channel 1000) are not
        // modelled.
        var start = ReturnPointRules.Start(createMsg.Info.Race);
        var firstReturnPoint = ReturnPointRules.FirstReturnPoint(start, Random.Shared);

        var character = new CharacterEntity
        {
            AccountId = client.ConnectionInfo.AccountId,
            AccountName = client.ConnectionInfo.AccountName,
            CharacterName = createMsg.Info.Name.FormatName(),
            Slot = characterCount,
            Sex = createMsg.Info.Sex,
            Race = createMsg.Info.Race,
            Lv = 1,
            MaxReachedLv = 1,
            CurrentJob = CharacterDefaults.GetStarterJob(createMsg.Info.Race),
            JobDepth = JobDepth.Base,
            Jlv = 1,
            PreviousJobs = new Job[3],
            JobLvs = new int[3],
            Position = new[] { start.X, start.Y, 0 },
            FlagList = ReturnPointRules.Write(null, firstReturnPoint),
            Hp = (int)startingStats.MaxHp,
            Mp = (int)startingStats.MaxMp,
            Models = createMsg.Info.ModelId,
            HairColorIndex = createMsg.Info.HairColorIndex,
            HairColorRgb = unchecked((int)createMsg.Info.HairColorRGB),
            HideEquipFlag = unchecked((int)createMsg.Info.HideEquipFlag),
            TextureId = createMsg.Info.TextureID,
            SkinColor = (int)createMsg.Info.SkinColor,

            Items = new List<ItemEntity>
            {
                new() { Idx = 0, ItemResourceId = defaultArmorId, Level = 1, Amount = 1, Endurance = 50, WearInfo = ItemWearType.Armor, GenerateBySource = ItemGenerateSource.Basic },
                new() { Idx = 1, ItemResourceId = defaultWeaponId, Level = 1, Amount = 1, Endurance = 50, WearInfo = ItemWearType.Weapon, GenerateBySource = ItemGenerateSource.Basic },

                new() { Idx = 2, ItemResourceId = 490001, Level = 1, Amount = 1, Endurance = 50, WearInfo = ItemWearType.BagSlot, GenerateBySource = ItemGenerateSource.Basic}
            }
        };

        var createdEntity = await _characterService.CreateCharacterAsync(character);

        if (createdEntity == null)
        {
            _logger.Debug("Name {name} was taken meanwhile, refused to {clientTag}", character.CharacterName, client.ClientTag);
            client.SendResult(packet.Id, (ushort)ResultCode.AlreadyExist);
            return;
        }

        _logger.Debug("Character {characterName} successfully created for ({accountName}) {clientTag}", character.CharacterName, client.ConnectionInfo.AccountName, client.ClientTag);

        client.SendResult(packet.Id, (ushort)ResultCode.Success);
    }

    private async void OnDeleteCharacter(GameClient client, IPacket packet)
    {
        try
        {
            await OnDeleteCharacterAsync(client, packet);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Character deletion failed for {clientTag}", client.ClientTag);
            client.SendResult(packet.Id, (ushort)ResultCode.DBError);
        }
    }

    private async Task OnDeleteCharacterAsync(GameClient client, IPacket packet)
    {
        if (client.ConnectionInfo.CharacterList.Count == 0)
        {
            client.SendDisconnectDesription(DisconnectType.AntiHack);

            client.Dispose();

            return;
        }

        var deleteMsg = packet.GetDataStruct<TS_CS_DELETE_CHARACTER>();

        // Only a character of this account's lobby list: the name alone used to delete anyone's character.
        if (!client.ConnectionInfo.CharacterList.Contains(deleteMsg.Name, StringComparer.Ordinal))
        {
            _logger.Warning("{clientTag} tried to delete {name}, which is not a character of {account}",
                client.ClientTag, deleteMsg.Name, client.ConnectionInfo.AccountName);
            client.SendResult(packet.Id, (ushort)ResultCode.AccessDenied);
            return;
        }

        // GameMessage.cpp:5816-5830: retain the selected name and delete only after auth approves.
        if (_services.SecurityNoService?.RequestDelete(client, () => DeleteVerifiedAsync(client, deleteMsg.Name)) == true)
            return;
        await DeleteVerifiedAsync(client, deleteMsg.Name);
    }

    private async Task DeleteVerifiedAsync(GameClient client, string name)
    {
        if (!client.ConnectionInfo.CharacterList.Contains(name, StringComparer.Ordinal))
        { client.SendResult((ushort)GamePackets.TM_CS_DELETE_CHARACTER, (ushort)ResultCode.AccessDenied); return; }
        var deletedId = await _characterService.DeleteCharacterByNameAsync(name);
        client.ConnectionInfo.CharacterList.Remove(name);
        if (deletedId != 0) _services.FriendService?.OnCharacterDeleted(deletedId);

        client.SendResult((ushort)GamePackets.TM_CS_DELETE_CHARACTER, (ushort)ResultCode.Success);
    }

    private async void OnCheckCharacterName(GameClient client, IPacket packet)
    {
        try
        {
            await OnCheckCharacterNameAsync(client, packet);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Character name check failed for {clientTag}", client.ClientTag);
            client.SendResult(packet.Id, (ushort)ResultCode.DBError);
        }
    }

    private async Task OnCheckCharacterNameAsync(GameClient client, IPacket packet)
    {
        var nameMsg = packet.GetDataStruct<TS_CS_CHECK_CHARACTER_NAME>();

        var verdict = await JudgeNameAsync(nameMsg.Name);
        _logger.Debug("Character name {name} for ({accountName}) {clientTag}: {verdict}", nameMsg.Name,
            client.ConnectionInfo.AccountName, client.ClientTag, verdict);
        client.SendResult(packet.Id, (ushort)verdict);
    }

    private async Task<ResultCode> JudgeNameAsync(string name)
    {
        if (string.IsNullOrEmpty(name)) return ResultCode.AccessDenied;
        if (!name.IsValidName(4, 18) || _bannedWordsRepository.ContainsBannedWord(name)) return ResultCode.InvalidText;
        return await _characterService.CharacterExistsAsync(name) ? ResultCode.AlreadyExist : ResultCode.Success;
    }

    private void OnAccountWithAuth(GameClient client, IPacket packet)
    {
        _logger.Debug("{clientTag} verifying with Auth Server", client.ClientTag);

        var msg = packet.GetDataStruct<TM_CS_ACCOUNT_WITH_AUTH>();
        var loginInfo = new Packet<TS_GA_CLIENT_LOGIN>((ushort)AuthPackets.TS_GA_CLIENT_LOGIN,
            new TS_GA_CLIENT_LOGIN(msg.Account, msg.OneTimePassword));

        if (_networkService.AuthorizedGameClients.Count > _networkService.NetworkOptions.MaxConnections)
        {
            client.SendResult(packet.Id, (ushort)ResultCode.LimitMax);
            return;
        }

        // One account per connection, and one key check at a time.
        if (!string.IsNullOrEmpty(client.ConnectionInfo.AccountName) || !KeyChecks.IsAccountName(msg.Account) ||
            !_networkService.KeyChecks.Ask(msg.Account, client, _networkService.AuthClient?.Connection, loginInfo.Data))
        {
            client.SendResult(packet.Id, (ushort)ResultCode.AccessDenied);
        }
    }
}
