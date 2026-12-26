using System;
using Microsoft.Extensions.DependencyInjection;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Maps.Collision;
using Navislamia.Game.Services;
using Navislamia.Game.Services.AntiBot;
using Navislamia.Game.Services.Auction;
using Navislamia.Game.Services.Belt;
using Navislamia.Game.Services.Channels;
using Navislamia.Game.Services.Chat;
using Navislamia.Game.Services.Compete;
using Navislamia.Game.Services.Creatures;
using Navislamia.Game.Services.Deathmatch;
using Navislamia.Game.Services.Dungeons;
using Navislamia.Game.Services.Friends;
using Navislamia.Game.Services.Guilds;
using Navislamia.Game.Services.Huntaholic;
using Navislamia.Game.Services.Interfaces;
using Navislamia.Game.Services.ItemShop;
using Navislamia.Game.Services.Party;
using Navislamia.Game.Services.Pets;
using Navislamia.Game.Services.Progression;
using Navislamia.Game.Services.Trade;
using Navislamia.Game.Services.Weight;
using Navislamia.Game.Services.WorldEvents;

namespace Navislamia.Game.Network.Clients;

/// <summary>
/// What the requests of a client call. It stands apart from <see cref="NetworkService"/>, which knows none of these: a service
/// may take <see cref="NetworkService"/> to reach the clients without closing a circle. Only <see cref="GameModule"/>, which
/// accepts the clients, takes this one.
/// </summary>
public sealed class GameServices
{
    public IAuctionService AuctionService { get; init; }
    public IBannedWordsRepository BannedWordsRepository { get; init; }
    public IBeltService BeltService { get; init; }
    public IBoothTradeService BoothTradeService { get; init; }
    public IBoothWatchService BoothWatchService { get; init; }
    public IBotJailService BotJailService { get; init; }
    public ICarriedWeightService CarriedWeightService { get; init; }
    public IChannelManager ChannelManager { get; init; }
    public ICharacterService CharacterService { get; init; }
    public IChatLimitService ChatLimitService { get; init; }
    public ICombatService CombatService { get; init; }
    public ICommercialStorageService CommercialStorageService { get; init; }
    public ICompeteService CompeteService { get; init; }
    public ICraftingSocleService CraftingSocleService { get; init; }
    public ICreatureFarmDepositService CreatureFarmDepositService { get; init; }
    public ICreatureFarmService CreatureFarmService { get; init; }
    public ICreatureService CreatureService { get; init; }
    public IDeathmatchService DeathmatchService { get; init; }
    public IDonationRankingService DonationRankingService { get; init; }
    public IDonationRewardService DonationRewardService { get; init; }
    public DungeonRooms DungeonRooms { get; init; }
    public IEquipmentService EquipmentService { get; init; }
    public IEtherealWear EtherealWear { get; init; }
    public IEventAreaService EventAreaService { get; init; }
    public IFieldPropService FieldPropService { get; init; }
    public IFriendService FriendService { get; init; }
    public IGmCommandService GmCommandService { get; init; }
    public IGroundItemService GroundItemService { get; init; }
    public IGuildService GuildService { get; init; }
    public IHiddenVillagePassService HiddenVillagePassService { get; init; }
    public IHuntaholicService HuntaholicService { get; init; }
    public IInventoryService InventoryService { get; init; }
    public IItemDonateService ItemDonateService { get; init; }
    public IItemShopService ItemShopService { get; init; }
    public IItemUseService ItemUseService { get; init; }
    public ILevelingService LevelingService { get; init; }
    public ILogoutService LogoutService { get; init; }
    public IMarketSellService MarketSellService { get; init; }
    public IMarketTradeService MarketTradeService { get; init; }
    public IMonsterSpawnService MonsterSpawnService { get; init; }
    public INpcDialogService NpcDialogService { get; init; }
    public INpcSpawnService NpcSpawnService { get; init; }
    public IPartyService PartyService { get; init; }
    public IPetSummonService PetSummonService { get; init; }
    public IPkModeService PkModeService { get; init; }
    public IPlayerLocationService PlayerLocationService { get; init; }
    public IPlayerTradeService PlayerTradeService { get; init; }
    public IPlayerVisibilityService PlayerVisibilityService { get; init; }
    public IQuestService QuestService { get; init; }
    public IResurrectionService ResurrectionService { get; init; }
    public SecurityNoService SecurityNoService { get; init; }
    public ISkillCardService SkillCardService { get; init; }
    public ISkillCastService SkillCastService { get; init; }
    public ISkillService SkillService { get; init; }
    public ISoulstoneCraftService SoulstoneCraftService { get; init; }
    public IStatService StatService { get; init; }
    public IStorageService StorageService { get; init; }
    public ITitleService TitleService { get; init; }
    public IWorldCollision WorldCollision { get; init; }
    public IWorldEventService WorldEventService { get; init; }
    public IWorldLocationService WorldLocationService { get; init; }

    /// <summary>Every property from the container, which refuses to start when it does not know one of them.</summary>
    public static GameServices From(IServiceProvider provider)
    {
        var services = new GameServices();
        foreach (var property in typeof(GameServices).GetProperties())
            property.SetValue(services, provider.GetRequiredService(property.PropertyType));
        return services;
    }
}
