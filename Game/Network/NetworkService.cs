using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Navislamia.Configuration.Options;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Interfaces;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Interfaces;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Interfaces;

namespace Navislamia.Game.Network;

public class NetworkService : INetworkService
{
    private readonly ILogger<NetworkService> _logger;
    public readonly ICharacterService CharacterService;
    public readonly Services.Progression.ITitleService TitleService;
    public readonly IDonationRankingService DonationRankingService;
    public readonly IBannedWordsRepository BannedWordsRepository;
    public readonly IStatService StatService;
    public readonly INpcSpawnService NpcSpawnService;
    public readonly INpcDialogService NpcDialogService;
    public readonly IMonsterSpawnService MonsterSpawnService;
    public readonly ICombatService CombatService;
    public readonly ILevelingService LevelingService;
    public readonly ISkillService SkillService;
    public readonly IEquipmentService EquipmentService;
    public readonly IInventoryService InventoryService;
    public readonly IItemUseService ItemUseService;
    public readonly Navislamia.Game.Services.Belt.IBeltService BeltService;
    public readonly IItemDonateService ItemDonateService;
    public readonly IMarketSellService MarketSellService;
    public readonly IStorageService StorageService;
    public readonly IQuestService QuestService;
    public readonly IGmCommandService GmCommandService;
    public readonly IGroundItemService GroundItemService;
    public readonly ICraftingSocleService CraftingSocleService;
    public readonly IBoothWatchService BoothWatchService;
    public readonly IFieldPropService FieldPropService;
    public readonly ISkillCastService SkillCastService;

    /// <summary>The duel (4500-4506); null in harnesses that do not build it.</summary>
    public readonly Navislamia.Game.Services.Compete.ICompeteService CompeteService;

    /// <summary>Taming, formation and summoning; null in harnesses that do not build it.</summary>
    public readonly Navislamia.Game.Services.Creatures.ICreatureService CreatureService;

    /// <summary>The PK switch and its countdown (800/801).</summary>
    public readonly Navislamia.Game.Services.IPkModeService PkModeService;
    public readonly ISkillCardService SkillCardService;
    public readonly IEventAreaService EventAreaService;
    public readonly IResurrectionService ResurrectionService;
    public readonly IWorldLocationService WorldLocationService;
    public readonly Navislamia.Game.Services.Pets.IPetSummonService PetSummonService;
    public readonly ICommercialStorageService CommercialStorageService;
    public readonly Navislamia.Game.Services.ItemShop.IItemShopService ItemShopService;
    public readonly IPlayerVisibilityService PlayerVisibilityService;
    public readonly IBoothTradeService BoothTradeService;
    public readonly IMarketTradeService MarketTradeService;
    public readonly Navislamia.Game.Services.Party.IPartyService PartyService;
    public readonly Navislamia.Game.Services.Huntaholic.IHuntaholicService HuntaholicService;
    public readonly Navislamia.Game.Services.Deathmatch.IDeathmatchService DeathmatchService;
    public readonly Navislamia.Game.Services.Channels.IChannelManager ChannelManager;
    public readonly Navislamia.Game.Services.Auction.IAuctionService AuctionService;
    public readonly IEtherealWear EtherealWear;
    public readonly Navislamia.Game.Services.Trade.IPlayerTradeService PlayerTradeService;
    public readonly Navislamia.Game.Services.Weight.ICarriedWeightService CarriedWeightService;
    public readonly ISoulstoneCraftService SoulstoneCraftService;
    public readonly NetworkOptions NetworkOptions;
    public readonly ServerOptions ServerOptions;
    public readonly Navislamia.Game.Services.Dungeons.DungeonRooms DungeonRooms;
    public readonly Navislamia.Game.Services.Guilds.IGuildService GuildService;
    public readonly Navislamia.Game.Services.Friends.IFriendService FriendService;
    public readonly IPlayerLocationService PlayerLocationService;

    /// <summary>The creature farm's read path (6000 → 6001); null in harnesses that do not build a farm.</summary>
    public readonly Navislamia.Game.Services.Creatures.ICreatureFarmService CreatureFarmService;

    /// <summary>The creature farm's write path (6002 → 6003); null in harnesses that do not build a farm.</summary>
    public readonly Navislamia.Game.Services.Creatures.ICreatureFarmDepositService CreatureFarmDepositService;

    /// <summary>The world's obstacles, which a player's walk is judged against; null in harnesses that do not build it.</summary>
    public readonly Navislamia.Game.Maps.Collision.IWorldCollision WorldCollision;

    public AuthClient AuthClient { get; set; }
    public readonly SecurityNoService SecurityNoService;

    public UploadClient UploadClient { get; set; }

    public Dictionary<string, GameClient> UnauthorizedGameClients { get; set; } = new();

    public ConcurrentDictionary<string, GameClient> AuthorizedGameClients { get; set; } = new();

    public NetworkService(ILogger<NetworkService> logger, IOptions<NetworkOptions> networkOptions,
        ICharacterService characterService, IBannedWordsRepository bannedWordsRepository,
        IStatService statService, IOptions<ServerOptions> serverOptions,
        INpcSpawnService npcSpawnService, INpcDialogService npcDialogService,
        IMonsterSpawnService monsterSpawnService,
        ICombatService combatService, ILevelingService levelingService, ISkillService skillService,
        IEquipmentService equipmentService, IInventoryService inventoryService,
        IGroundItemService groundItemService, ISkillCastService buffService,
        IFieldPropService fieldPropService, IItemUseService itemUseService,
        IMarketSellService marketSellService,
        IWorldLocationService worldLocationService,
        IResurrectionService resurrectionService,
        IEventAreaService eventAreaService,
        ICraftingSocleService craftingSocleService,
        IStorageService storageService,
        IQuestService questService,
        IGmCommandService gmCommandService,
        Navislamia.Game.Services.Pets.IPetSummonService petSummonService,
        IBoothWatchService boothWatchService,
        ICommercialStorageService commercialStorageService,
        IPlayerVisibilityService playerVisibilityService,
        IBoothTradeService boothTradeService,
        IMarketTradeService marketTradeService,
        ISoulstoneCraftService soulstoneCraftService,
        IItemDonateService itemDonateService,
        ISkillCardService skillCardService,
        Navislamia.Game.Services.Belt.IBeltService beltService,
        Navislamia.Game.Services.Party.IPartyService partyService,
        Navislamia.Game.Services.Trade.IPlayerTradeService playerTradeService,
        Navislamia.Game.Services.Weight.ICarriedWeightService carriedWeightService,
        Navislamia.Game.Services.Compete.ICompeteService competeService = null,
        Navislamia.Game.Services.Creatures.ICreatureService creatureService = null,
        Navislamia.Game.Services.IPkModeService pkModeService = null,
        Navislamia.Game.Services.Dungeons.DungeonRooms dungeonRooms = null,
        Navislamia.Game.Services.Guilds.IGuildService guildService = null,
        Navislamia.Game.Services.Huntaholic.IHuntaholicService huntaholicService = null,
        Navislamia.Game.Services.Auction.IAuctionService auctionService = null, IEtherealWear etherealWear = null,
        Services.Progression.ITitleService titleService = null, IDonationRankingService donationRankingService = null,
        Navislamia.Game.Services.Guilds.GuildUploadRelay guildUploads = null,
        Navislamia.Game.Services.Friends.IFriendService friendService = null,
        IPlayerLocationService playerLocationService = null,
        Navislamia.Game.Maps.Collision.IWorldCollision worldCollision = null,
        Navislamia.Game.Services.Creatures.ICreatureFarmService creatureFarmService = null,
        Navislamia.Game.Services.Creatures.ICreatureFarmDepositService creatureFarmDepositService = null,
        Navislamia.Game.Services.ItemShop.IItemShopService itemShopService = null,
        SecurityNoService securityNoService = null,
        Navislamia.Game.Services.Deathmatch.IDeathmatchService deathmatchService = null,
        Navislamia.Game.Services.Channels.IChannelManager channelManager = null)
    {
        ChannelManager = channelManager;
        DeathmatchService = deathmatchService;
        ItemShopService = itemShopService;
        SecurityNoService = securityNoService;
        if (securityNoService is not null) securityNoService.SendToAuth = frame =>
        {
            if (AuthClient?.Ready != true || AuthClient.Connection?.Connected != true) return false;
            AuthClient.Connection.SendSensitive(frame);
            return true;
        };
        WorldCollision = worldCollision;
        CreatureFarmService = creatureFarmService;
        CreatureFarmDepositService = creatureFarmDepositService;
        FriendService = friendService;
        PlayerLocationService = playerLocationService;
        TitleService = titleService;
        DonationRankingService = donationRankingService;
        if (guildUploads is not null)
        {
            guildUploads.IsReady = () => UploadClient?.Ready == true;
            guildUploads.Send = frame => UploadClient.Connection.Send(frame);
        }
        EtherealWear = etherealWear;
        GuildService = guildService;
        DungeonRooms = dungeonRooms;
        HuntaholicService = huntaholicService;
        AuctionService = auctionService;
        PkModeService = pkModeService;
        CompeteService = competeService;
        CreatureService = creatureService;
        CarriedWeightService = carriedWeightService;
        PartyService = partyService;
        PlayerTradeService = playerTradeService;
        PlayerVisibilityService = playerVisibilityService;
        BoothTradeService = boothTradeService;
        CommercialStorageService = commercialStorageService;
        PetSummonService = petSummonService;
        MarketTradeService = marketTradeService;
        SoulstoneCraftService = soulstoneCraftService;
        _logger = logger;
        CharacterService = characterService;
        BannedWordsRepository = bannedWordsRepository;
        StatService = statService;
        NpcSpawnService = npcSpawnService;
        NpcDialogService = npcDialogService;
        MonsterSpawnService = monsterSpawnService;
        CombatService = combatService;
        LevelingService = levelingService;
        SkillService = skillService;
        EquipmentService = equipmentService;
        InventoryService = inventoryService;
        ItemUseService = itemUseService;
        BeltService = beltService;
        ItemDonateService = itemDonateService;
        StorageService = storageService;
        QuestService = questService;
        GmCommandService = gmCommandService;
        GroundItemService = groundItemService;
        CraftingSocleService = craftingSocleService;
        BoothWatchService = boothWatchService;
        FieldPropService = fieldPropService;
        SkillCastService = buffService;
        SkillCardService = skillCardService;
        EventAreaService = eventAreaService;
        ResurrectionService = resurrectionService;
        WorldLocationService = worldLocationService;
        NetworkOptions = networkOptions.Value;
        ServerOptions = serverOptions.Value;
        MarketSellService = marketSellService;
    }

    public bool IsReady()
    {
        return AuthClient?.Ready == true && UploadClient?.Ready == true;
    }

    public void SendMessageToAuth(IPacket packet)
    {
        AuthClient?.SendMessage(packet);
    }

    public void SendMessageToUpload(IPacket packet)
    {
        UploadClient?.SendMessage(packet);
    }

    public void CreateAuthClient()
    {
        if (AuthClient != null)
        {
            _logger.LogWarning("AuthClient already exists. Skipping creation");
            return;
        }

        AuthClient = new AuthClient(this);
    }

    public void CreateUploadClient()
    {
        if (UploadClient != null)
        {
            _logger.LogWarning("Client already exists. Skipping creation");
            return;
        }

        UploadClient = new UploadClient(this);
    }

    public GameClient CreateGameClient(Socket socket)
    {
        var client = new GameClient(socket, this);

        client.CreateClientConnection();

        return client;
    }

}
