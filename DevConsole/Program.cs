using Navislamia.Game.DataAccess.Maintenance;
using System;
using System.Threading.Tasks;
using System.Linq;
using System.IO;
using DevConsole.Properties;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Navislamia.Configuration.Options;
using Navislamia.Game;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Extensions;
using Navislamia.Game.DataAccess.Repositories;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Services.Buffs;
using Navislamia.Game.Services.Stats;
using Navislamia.Game.Maps;
using Navislamia.Game.Network;
using Navislamia.Game.Network.Interfaces;
using Navislamia.Game.Scripting;
using Navislamia.Game.Services.MonsterSkills;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Interfaces;
using Navislamia.Game.Services.GmCommands;
using Navislamia.Game.Services.Maintenance;
using Navislamia.Game.Services.Props;
using Navislamia.Game.Services.Pets;
using Navislamia.Game.Services.Rates;
using Npgsql.EntityFrameworkCore.PostgreSQL;
using Serilog;
using Serilog.Exceptions;

namespace DevConsole;

public class Program
{
    private const string BackupOption = "--backup";

    public static async Task Main(string[] args)
    {
        // --set-role <character> <player|mod|gm|admin>: the console tool that writes a staff role and exits, the only
        // way to make an ADMIN. Its arguments are not host configuration.
        var setRole = StaffRoles.IsSetRole(args);
        string roleTarget = null;
        var role = StaffRole.Player;
        if (setRole && !StaffRoles.TryReadSetRole(args, out roleTarget, out role))
        {
            System.Console.Error.WriteLine("Usage: --set-role <character> <player|mod|gm|admin>");
            System.Environment.ExitCode = 2;
            return;
        }

        // --backup: saves the databases and exits. It writes nothing in them, not even the pending migrations.
        var backup = args is [BackupOption];

        var host = CreateHostBuilder(setRole || backup ? System.Array.Empty<string>() : args).Build();

        ForgottenTasks.Watch();

        Log.Logger.Information($"\n{Resources.arcadia}");
        Log.Logger.Information("Navislamia starting...");

        if (backup)
        {
            var result = await host.Services.GetRequiredService<IDatabaseBackupService>().RunAsync();
            System.Console.WriteLine(result.Message);
            System.Environment.ExitCode = result.Succeeded ? 0 : 1;
            await Log.CloseAndFlushAsync();
            return;
        }

        if (setRole)
        {
            // A role is one column of a database the server already keeps up to date: no migration, no purge.
            var saved = await host.Services.GetRequiredService<ICharacterService>()
                .SavePermissionAsync(roleTarget, (int)role);
            System.Console.WriteLine(saved ? $"{roleTarget} is now {StaffRoles.Name(role)}." : "Character not found.");
            Log.Logger.Warning("Console set the role of {Character} to {Role}: {Result}", roleTarget, StaffRoles.Name(role),
                saved ? "saved" : "character not found");
            System.Environment.ExitCode = saved ? 0 : 1;
            await Log.CloseAndFlushAsync();
            return;
        }

        var scopeFactory = host.Services.GetRequiredService<IServiceScopeFactory>();
        using (var scope = scopeFactory.CreateScope())
        {
            var arcadia = scope.ServiceProvider.GetRequiredService<ArcadiaContext>();
            var telecaster = scope.ServiceProvider.GetRequiredService<TelecasterContext>();
            // Arcadia is read without retry (ConfigureDataAccess); this first contact with the database keeps it, for one
            // still starting.
            await new NpgsqlRetryingExecutionStrategy(arcadia).ExecuteAsync(() => arcadia.Database.MigrateAsync());
            if (!await arcadia.ItemResources.AnyAsync())
            {
                // The corrections below would find no resource, correct nothing and be recorded as done.
                Log.Logger.Fatal("The resource database {Database} is empty: fill it first (setup, or tools/import_epic7.py)",
                    arcadia.Database.GetDbConnection().Database);
                System.Environment.ExitCode = 1;
                await Log.CloseAndFlushAsync();
                return;
            }

            // Rewriting the items of a populated server outlasts the timeout of a query.
            var timeout = telecaster.Database.GetCommandTimeout();
            telecaster.Database.SetCommandTimeout(System.TimeSpan.FromHours(1));
            await DataBackfills.PrepareAsync(telecaster);
            await telecaster.Database.MigrateAsync();
            await DataBackfills.RunAsync(telecaster, host.Services.GetRequiredService<IItemMatchCatalog>(),
                (done, count) => Log.Logger.Information(done, count));
            telecaster.Database.SetCommandTimeout(timeout);

            // Rows only marked deleted go for good once the retention is over, before the parties are read
            // back below.
            var maintenance = host.Services.GetRequiredService<IOptions<MaintenanceOptions>>().Value;
            if (maintenance.PurgeDeletedAfterDays >= 0)
            {
                var purged = await DeletedRowPurge.RunAsync(telecaster,
                    System.DateTime.UtcNow.AddDays(-maintenance.PurgeDeletedAfterDays),
                    (table, exception) => Log.Logger.Warning(exception, "Could not purge the deleted rows of {Table}", table));
                foreach (var result in purged)
                    Log.Logger.Information("Purged {Rows} rows of {Table} deleted more than {Days} days ago",
                        result.Rows, result.Table, maintenance.PurgeDeletedAfterDays);
            }

            Log.Logger.Verbose("Applied Arcadia migrations: {Migrations}\n", await arcadia.Database.GetAppliedMigrationsAsync());
            Log.Logger.Verbose("Applied Telecaster migrations: {Migrations}\n", await telecaster.Database.GetAppliedMigrationsAsync());
        }

        host.Services.GetRequiredService<IItemUseCatalog>();
        host.Services.GetRequiredService<MonsterMovementService>();
        host.Services.GetRequiredService<MonsterAiService>();
        host.Services.GetRequiredService<ISkillCastService>();
        host.Services.GetRequiredService<RateEventTicker>();
        host.Services.GetRequiredService<StaffRoleWatch>();
        host.Services.GetRequiredService<PetBehaviorService>();
        // PartyManager::Init: the stored parties are back before the network opens.
        var parties = host.Services.GetRequiredService<Navislamia.Game.Services.Party.IPartyService>();
        await parties.LoadAsync();
        // Official Community/PartyLoader.cpp:281-359: guild and linked attack parties return together.
        await host.Services.GetRequiredService<Navislamia.Game.Services.Guilds.IGuildService>().LoadAsync();

        try
        {
            await host.RunAsync();
        }
        catch (Exception exception)
        {
            Log.Logger.Fatal(exception, "Navislamia stopped on an error");
            System.Environment.ExitCode = 1;
        }

        await parties.FlushAsync();
        await Log.CloseAndFlushAsync();
    }

    private static IHostBuilder CreateHostBuilder(string[] args)
    {
        return Host.CreateDefaultBuilder(args)
            .ConfigureAppConfiguration((context, configuration) =>
            {
                var env = context.HostingEnvironment.EnvironmentName;
                configuration.AddJsonFile("appsettings.json", optional: false, reloadOnChange: true);
                configuration.AddJsonFile($"appsettings.{env}.json", optional: true, reloadOnChange: true);
                configuration.AddEnvironmentVariables();
            })
            .ConfigureServices((context, services) =>
            {
                services.AddHostedService<Application>();
                services.Configure<HostOptions>(options => options.ShutdownTimeout = Application.ShutdownTimeout);
                ConfigureOptions(services, context);
                ConfigureServices(services);
                ConfigureDataAccess(services);
            })
            .UseSerilog((context, configuration) =>
            {
                configuration.ReadFrom.Configuration(context.Configuration)
                    .Enrich.With(new SourceContextEnricher(), new LogLineEnricher())
                    .Enrich.WithExceptionDetails();
            });
    }

    private static void ConfigureOptions(IServiceCollection services, HostBuilderContext context)
    {
        services.Configure<DatabaseOptions>(context.Configuration.GetSection("Database"));
        services.Configure<NetworkOptions>(context.Configuration.GetSection("Network"));
        services.Configure<AuthOptions>(context.Configuration.GetSection("Network:Auth"));
        services.Configure<GameOptions>(context.Configuration.GetSection("Network:Game"));
        services.Configure<GameRuleOptions>(context.Configuration.GetSection("GameRules"));
        services.Configure<MaintenanceOptions>(context.Configuration.GetSection("Maintenance"));
        services.Configure<BackupOptions>(context.Configuration.GetSection("Backup"));
        services.PostConfigure<BackupOptions>(options => options.Directory =
            Path.Combine(context.HostingEnvironment.ContentRootPath, options.Directory ?? ""));
        services.Configure<DungeonOptions>(context.Configuration.GetSection("Dungeons"));
        services.Configure<UploadOptions>(context.Configuration.GetSection("Network:Upload"));
        services.Configure<ScriptOptions>(context.Configuration.GetSection("Script"));
        services.Configure<NpcScriptOptions>(context.Configuration.GetSection("NpcScripts"));
        services.Configure<MapOptions>(context.Configuration.GetSection("Map"));
        services.Configure<ServerOptions>(context.Configuration.GetSection("Server"));
        ConfigureRates(services, context);
        Catalogs.Configure(services, context);
    }

    /// <summary>
    /// The <c>Rates</c> section of the environment's settings file, read through <c>IOptionsMonitor</c>: both
    /// settings files are loaded with <c>reloadOnChange</c>, so an edit applies without a restart. The event
    /// state file is resolved against the content root, like the catalogues.
    /// </summary>
    private static void ConfigureRates(IServiceCollection services, HostBuilderContext context)
    {
        var contentRoot = context.HostingEnvironment.ContentRootPath;
        services.Configure<RatesOptions>(context.Configuration.GetSection("Rates"));
        services.Configure<CraftingOptions>(context.Configuration.GetSection("Crafting"));
        services.PostConfigure<RatesOptions>(options =>
        {
            if (!string.IsNullOrWhiteSpace(options.EventStatePath) && !Path.IsPathRooted(options.EventStatePath))
            {
                options.EventStatePath = Path.Combine(contentRoot, options.EventStatePath);
            }
        });
    }

    private static void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<IGameModule, GameModule>();
        services.AddSingleton<ICharacterRepositoryFactory, CharacterRepositoryFactory>();
        services.AddSingleton<CharacterGate>();
        services.AddSingleton<SecurityNoService>();
        services.AddSingleton<IStarterItemsRepository, StarterItemsRepository>();
        services.AddSingleton<IStorageRepository, StorageRepository>();
        services.AddSingleton<IPaidItemRepository, PaidItemRepository>();
        services.AddSingleton<IItemShopRepository, ItemShopRepository>();
        services.AddSingleton<IStatResourceRepository, StatResourceRepository>();
        services.AddSingleton<IJobResourceRepository, JobResourceRepository>();
        services.AddSingleton<IJobLevelBonusRepository, JobLevelBonusRepository>();
        services.AddSingleton<IStatCatalog, StatCatalog>();
        services.AddSingleton<IItemStatCatalog, ItemStatCatalog>();
        services.AddSingleton<ISkillResourceRepository, SkillResourceRepository>();
        services.AddSingleton<ISkillPassiveCatalog, SkillPassiveCatalog>();
        services.AddSingleton<IStateResourceRepository, StateResourceRepository>();
        services.AddSingleton<IStateCatalog, StateCatalog>();
        services.AddSingleton<IBuffCatalog, BuffCatalog>();
        services.AddSingleton<Navislamia.Game.Services.Casting.CastInterrupts>();
        services.AddSingleton<Navislamia.Game.Services.Casting.ICastInterrupts>(provider =>
            provider.GetRequiredService<Navislamia.Game.Services.Casting.CastInterrupts>());
        services.AddSingleton<IItemCostLedger, ItemCostLedger>();
        services.AddSingleton<ISkillCastService, SkillCastService>();
        services.AddSingleton<IBuffPersistence, BuffPersistence>();
        services.AddSingleton<INpcResourceRepository, NpcResourceRepository>();
        services.AddSingleton<INpcSpawnService, NpcSpawnService>();
        services.AddSingleton<Navislamia.Game.Services.Jobs.IJobChangeService,
            Navislamia.Game.Services.Jobs.JobChangeService>();
        services.AddSingleton<Navislamia.Game.Services.Creatures.ICreatureDialogService,
            Navislamia.Game.Services.Creatures.CreatureDialogService>();
        services.AddSingleton<INpcDialogService, NpcDialogService>();
        services.AddSingleton<NpcScriptCatalog>();
        services.AddSingleton<INpcScriptService, NpcScriptService>();
        services.AddSingleton<IEventAreaWorldEffects, EventAreaWorldEffects>();
        services.AddSingleton<IPkModeService, PkModeService>();
        services.AddSingleton<ILogoutService, LogoutService>();
        services.AddSingleton<Navislamia.Game.Services.Chat.IChatLimitService, Navislamia.Game.Services.Chat.ChatLimitService>();
        services.AddSingleton<IMarketCatalog, MarketCatalog>();
        services.AddSingleton<IMarketService, MarketService>();
        services.AddSingleton<IMarketTradeService, MarketTradeService>();
        services.AddSingleton<IMonsterResourceRepository, MonsterResourceRepository>();
        services.AddSingleton<ILevelResourceRepository, LevelResourceRepository>();
        services.AddSingleton<IQuestCatalogueRepository, QuestCatalogueRepository>();
        services.AddSingleton<IWorldLocationRepository, WorldLocationRepository>();
        services.AddSingleton<IWorldLocationService, WorldLocationService>();
        services.AddSingleton<Navislamia.Game.Services.ReturnPoints.IReturnPointService>(provider =>
            new Navislamia.Game.Services.ReturnPoints.ReturnPointService(provider.GetRequiredService<ICharacterService>()));
        services.AddSingleton<ILevelingService, LevelingService>();
        services.AddSingleton<SkillCatalog>();
        services.AddSingleton<ISkillService, SkillService>();
        services.AddSingleton<IEquipmentService, EquipmentService>();
        services.AddSingleton<IItemResourceRepository, ItemResourceRepository>();
        services.AddSingleton<IMixResourceRepository, MixResourceRepository>();
        services.AddSingleton<IEnhanceResourceRepository, EnhanceResourceRepository>();
        services.AddSingleton<IMixResourceCatalog, MixResourceCatalog>();
        services.AddSingleton<IEnhanceResourceCatalog, EnhanceResourceCatalog>();
        services.AddSingleton<IItemMatchCatalog, ItemMatchCatalog>();
        services.AddSingleton<IItemGroupCatalog, ItemGroupCatalog>();
        services.AddSingleton<IItemSortCatalog, ItemSortCatalog>();
        services.AddSingleton<IInventoryService, InventoryService>();
        services.AddSingleton<IStorageService, StorageService>();
        services.AddSingleton<ICommercialStorageService, CommercialStorageService>();
        services.AddSingleton(provider => new Navislamia.Game.Services.ItemShop.ItemShopCatalog(
            provider.GetRequiredService<IOptions<ItemShopOptions>>(), provider.GetRequiredService<IItemSortCatalog>()));
        services.AddSingleton<Navislamia.Game.Services.ItemShop.IItemShopService,
            Navislamia.Game.Services.ItemShop.ItemShopService>();
        services.AddHostedService<ItemShopWebHost>();
        services.AddSingleton<IItemUseCatalog>(provider => new ItemUseCatalog(
            provider.GetRequiredService<IItemResourceRepository>(),
            Path.Combine(System.AppContext.BaseDirectory, "item-use.73.json")));
        services.AddSingleton<ItemRights>();
        services.AddSingleton<IItemWearCatalog, ItemWearCatalog>();
        services.AddSingleton<IItemUseService, ItemUseService>();
        services.AddSingleton<IItemEffectService, ItemEffectService>();
        services.AddSingleton<IRecallFeatherService, RecallFeatherService>();
        services.AddSingleton<Navislamia.Game.Services.Belt.IBeltService, Navislamia.Game.Services.Belt.BeltService>();
        services.AddSingleton<ISkillCardService, SkillCardService>();
        services.AddSingleton<IItemDonateService, ItemDonateService>();
        services.AddSingleton<DonationStore>();
        services.AddSingleton<IDonationRankingService, DonationRankingService>();
        services.AddSingleton<IDonationRewardService, DonationRewardService>();
        services.AddSingleton<IHiddenVillagePassService, HiddenVillagePassService>();
        services.AddSingleton<IItemSellCatalog, ItemSellCatalog>();
        services.AddSingleton<IMarketSellService, MarketSellService>();
        services.AddSingleton<IPetCatalog, PetCatalog>();
        services.AddSingleton<PetWorldService>();
        services.AddSingleton<IPetSummonService, PetSummonService>();
        services.AddSingleton<PetBehaviorService>();
        services.AddSingleton<IQuestService, QuestService>();
        services.AddSingleton<IGmCommandService, GmCommandService>();
        services.AddSingleton<IRateService, RateService>();
        services.AddSingleton<RateEventTicker>();
        services.AddSingleton<StaffRoleWatch>();
        services.AddSingleton(provider => new Navislamia.Game.Services.WorldEvents.WorldEventBook(
            provider.GetRequiredService<IOptions<GameRuleOptions>>()));
        services.AddSingleton<Navislamia.Game.Services.WorldEvents.EventItemNotice>();
        services.AddSingleton<Navislamia.Game.Services.WorldEvents.WorldEventService>();
        services.AddSingleton<Navislamia.Game.Services.WorldEvents.IWorldEventService>(provider =>
            provider.GetRequiredService<Navislamia.Game.Services.WorldEvents.WorldEventService>());
        services.AddSingleton<Navislamia.Game.Services.AntiBot.BotJailService>();
        services.AddSingleton<Navislamia.Game.Services.AntiBot.IBotJailService>(provider =>
            provider.GetRequiredService<Navislamia.Game.Services.AntiBot.BotJailService>());
        services.AddSingleton<IMonsterDropCatalog, MonsterDropCatalog>();
        services.AddSingleton<IGroundItemService, GroundItemService>();
        services.AddSingleton<Navislamia.Game.Services.Creatures.ICreatureCatalog,
            Navislamia.Game.Services.Creatures.CreatureCatalog>();
        services.AddSingleton<Navislamia.Game.Services.Creatures.CreatureEvents>();
        services.AddSingleton<Navislamia.Game.Services.Creatures.ICreatureEvents>(provider =>
            provider.GetRequiredService<Navislamia.Game.Services.Creatures.CreatureEvents>());
        services.AddSingleton<SummonWorldService>();
        services.AddSingleton<Navislamia.Game.Services.Creatures.ICreatureService,
            Navislamia.Game.Services.Creatures.CreatureService>();
        services.AddSingleton<Navislamia.Game.Services.Compete.ICompeteService,
            Navislamia.Game.Services.Compete.CompeteService>();
        services.AddSingleton<Navislamia.Game.Services.Death.IDeathDropService,
            Navislamia.Game.Services.Death.DeathDropService>();
        services.AddSingleton<ICraftingSocleService, CraftingSocleService>();
        services.AddSingleton<IBoothWatchService, BoothWatchService>();
        services.AddSingleton<IPlayerVisibilityService, PlayerVisibilityService>();
        services.AddSingleton<PlayerRegenerationService>();
        services.AddSingleton<PeriodicSaveService>();
        services.AddSingleton<ItemExpiryService>();
        services.AddSingleton<IPostgresTools, PostgresTools>();
        services.AddSingleton<DatabaseBackupService>();
        services.AddSingleton<IDatabaseBackupService>(provider => provider.GetRequiredService<DatabaseBackupService>());
        services.AddSingleton<Navislamia.Game.Services.Weight.IInventoryChangeFeed, Navislamia.Game.Services.Weight.InventoryChangeFeed>();
        services.AddSingleton<Navislamia.Game.Services.Weight.IItemWeightCatalog, Navislamia.Game.Services.Weight.ItemWeightCatalog>();
        services.AddSingleton<Navislamia.Game.Services.Weight.ICarriedWeightService, Navislamia.Game.Services.Weight.CarriedWeightService>();
        services.AddSingleton<Navislamia.Game.Services.Party.IPartyStore, Navislamia.Game.Services.Party.PartyStore>();
        services.AddSingleton<Navislamia.Game.Services.Party.IPartyService, Navislamia.Game.Services.Party.PartyService>();
        services.AddSingleton<Navislamia.Game.Services.Friends.IFriendStore, Navislamia.Game.Services.Friends.FriendStore>();
        services.AddSingleton<Navislamia.Game.Services.Friends.IFriendService, Navislamia.Game.Services.Friends.FriendService>();
        // The creature farm: its own table and its read path (6000 → 6001).
        services.AddSingleton<Navislamia.Game.Services.Creatures.ICreatureFarmStore,
            Navislamia.Game.Services.Creatures.CreatureFarmStore>();
        services.AddSingleton<Navislamia.Game.Services.Creatures.ICreatureFarmService,
            Navislamia.Game.Services.Creatures.CreatureFarmService>();
        // Its write path (6002 → 6003): the ticket cost seam is registered without any row — the table is not
        // loaded yet, so it answers 0 for every key and every deposit is refused instead of being accepted
        // unchecked.
        services.AddSingleton<Navislamia.Game.Services.Creatures.ICreatureFarmItemCatalog,
            Navislamia.Game.Services.Creatures.CreatureFarmItemCatalog>();
        // The deposit's cost table is the socle's creature-farm-costs.73.json (Catalogs).
        services.AddSingleton<Navislamia.Game.Services.Creatures.ICreatureFarmTicketCost>(provider =>
            Navislamia.Game.Services.Creatures.CreatureFarmTicketCost.FromOptions(
                provider.GetRequiredService<Microsoft.Extensions.Options.IOptions<CreatureFarmTicketCostOptions>>().Value));
        services.AddSingleton<Navislamia.Game.Services.Creatures.ICreatureFarmDepositService,
            Navislamia.Game.Services.Creatures.CreatureFarmDepositService>();
        services.AddSingleton<IPlayerLocationService, PlayerLocationService>();
        services.AddSingleton<Navislamia.Game.Services.Combat.StateProcs>(provider =>
            new Navislamia.Game.Services.Combat.StateProcs(provider.GetRequiredService<Navislamia.Game.DataAccess.Repositories.Interfaces.ISkillResourceRepository>()));
        services.AddSingleton<Navislamia.Game.Services.Combat.CooldownProcs>(provider =>
            new Navislamia.Game.Services.Combat.CooldownProcs(provider.GetRequiredService<Navislamia.Game.DataAccess.Repositories.Interfaces.ISkillResourceRepository>()));
        services.AddSingleton<Navislamia.Game.Services.Combat.EnergyProcs>(provider =>
            new Navislamia.Game.Services.Combat.EnergyProcs(provider.GetRequiredService<Navislamia.Game.DataAccess.Repositories.Interfaces.ISkillResourceRepository>()));
        services.AddSingleton<Navislamia.Game.Services.Trade.IPlayerTradeService, Navislamia.Game.Services.Trade.PlayerTradeService>();
        services.AddSingleton<IBoothTradeService, BoothTradeService>();
        services.AddSingleton<ISoulstoneCraftCatalog, SoulstoneCraftCatalog>();
        services.AddSingleton<ISoulstoneCraftService, SoulstoneCraftService>();
        services.AddSingleton<Navislamia.Game.Maps.Collision.IWorldCollision, Navislamia.Game.Maps.Collision.WorldCollision>();
        services.AddSingleton<MonsterWorldState>();
        services.AddSingleton<IMonsterSpawnService, MonsterSpawnService>();
        services.AddSingleton<ICombatService, CombatService>();
        services.AddSingleton<IPkFieldService, PkFieldService>();
        services.AddSingleton<IFieldPropCatalog, FieldPropCatalog>();
        services.AddSingleton<Navislamia.Game.Services.Props.IDynamicFieldProps, Navislamia.Game.Services.Props.DynamicFieldProps>();
        services.AddSingleton<IFieldPropStates, FieldPropStates>();
        services.AddSingleton<IFieldPropUse, FieldPropUse>();
        services.AddSingleton<IFieldPropService, FieldPropService>();
        services.AddSingleton<IWarpService, WarpService>();
        services.AddSingleton<Navislamia.Game.Services.Dungeons.DungeonCatalog>();
        services.AddSingleton<Navislamia.Game.Services.Guilds.GuildRuntime>();
        services.AddSingleton<Navislamia.Game.Services.Guilds.GuildUploadRelay>();
        services.AddSingleton<Navislamia.Game.Services.Guilds.GuildCombatEvents>();
        services.AddSingleton<Navislamia.Game.Services.Guilds.IGuildService, Navislamia.Game.Services.Guilds.GuildService>();
        services.AddSingleton<Navislamia.Game.Services.Dungeons.DungeonRooms>();
        services.AddSingleton<Navislamia.Game.Services.Dungeons.DungeonEvents>();
        services.AddSingleton<Navislamia.Game.Services.Dungeons.IDungeonGuildRepository, Navislamia.Game.Services.Dungeons.DungeonGuildRepository>();
        services.AddSingleton<Navislamia.Game.Services.Dungeons.IDungeonService, Navislamia.Game.Services.Dungeons.DungeonService>();
        services.AddHostedService<DungeonMaintenanceService>();
        services.AddSingleton<IEventAreaService, EventAreaService>();
        services.AddSingleton<EventAreaTransitions>();
        services.AddSingleton<EventAreaCatalog>(provider => new EventAreaCatalog(provider.GetRequiredService<DbContextOptions<ArcadiaContext>>()));
        services.AddSingleton<IResurrectionItemCatalog, ResurrectionItemCatalog>();
        services.AddSingleton<IResurrectionService, ResurrectionService>();
        services.AddSingleton<Navislamia.Game.Services.Huntaholic.IHuntaholicCatalog,
            Navislamia.Game.Services.Huntaholic.HuntaholicCatalog>();
        services.AddSingleton<Navislamia.Game.Services.Huntaholic.HuntaholicEvents>();
        services.AddSingleton<Navislamia.Game.Services.Huntaholic.IHuntaholicEvents>(provider =>
            provider.GetRequiredService<Navislamia.Game.Services.Huntaholic.HuntaholicEvents>());
        services.AddSingleton<Navislamia.Game.Services.Huntaholic.IHuntaholicService,
            Navislamia.Game.Services.Huntaholic.HuntaholicService>();
        // Built by hand: the container prefers their constructor that takes the definitions, and an IEnumerable it knows
        // nothing about resolves to an empty one (no channel, no arena).
        services.AddSingleton<Navislamia.Game.Services.Channels.IChannelManager>(provider =>
            new Navislamia.Game.Services.Channels.ChannelManager(provider.GetService<MonsterWorldState>()));
        services.AddSingleton<Navislamia.Game.Services.Deathmatch.IDeathmatchCatalog>(provider =>
            new Navislamia.Game.Services.Deathmatch.DeathmatchCatalog(provider.GetService<IMapService>(),
                provider.GetService<IWorldLocationService>()));
        services.AddSingleton<Navislamia.Game.Services.Deathmatch.DeathmatchEvents>();
        services.AddSingleton<Navislamia.Game.Services.Deathmatch.IDeathmatchEvents>(provider =>
            provider.GetRequiredService<Navislamia.Game.Services.Deathmatch.DeathmatchEvents>());
        services.AddSingleton<Navislamia.Game.Services.Deathmatch.IDeathmatchService,
            Navislamia.Game.Services.Deathmatch.DeathmatchService>();
        services.AddSingleton<Navislamia.Game.Services.Auction.IAuctionCatalog, Navislamia.Game.Services.Auction.AuctionCatalog>();
        services.AddSingleton<Navislamia.Game.Services.Auction.IAuctionStore, Navislamia.Game.Services.Auction.AuctionStore>();
        services.AddSingleton<Navislamia.Game.Services.Auction.IAuctionService, Navislamia.Game.Services.Auction.AuctionService>();
        services.AddSingleton<IEtherealWear, EtherealWear>();

        services.AddSingleton<IScriptService, ScriptService>();
        services.AddSingleton<SkillEffectScheduler>();
        services.AddSingleton<IMapService, MapService>();
        services.AddSingleton<NetworkService>();
        services.AddSingleton(Navislamia.Game.Network.Clients.GameServices.From);
        services.AddSingleton<INetworkService>(provider => provider.GetRequiredService<NetworkService>());
        services.AddSingleton<MonsterMovementService>();
        services.AddSingleton<IMonsterSkillCatalog, MonsterSkillCatalog>();
        services.AddSingleton<IMonsterSkillService, MonsterSkillService>();
        services.AddSingleton<MonsterAiService>();
        services.AddSingleton<ICharacterService, CharacterService>();
        services.AddSingleton<IBannedWordsRepository, BannedWordsRepository>();
        services.AddSingleton(provider => new Navislamia.Game.Services.Stats.ItemGrowthCatalog(
            provider.GetRequiredService<IItemResourceRepository>()));
        services.AddSingleton<IStatService, StatService>();
        services.AddSingleton<Navislamia.Game.Services.Progression.TitleCatalog>();
        services.AddSingleton<Navislamia.Game.Services.Progression.ITitleService, Navislamia.Game.Services.Progression.TitleService>();
    }

    private static void ConfigureDataAccess(IServiceCollection services)
    {
        services.AddDbContextPool<ArcadiaContext>((serviceProvider, builder) =>
        {
            var config = serviceProvider.GetService<IConfiguration>();
            var dbOptions = config.GetSection("Database").Get<DatabaseOptions>();
            dbOptions.InitialCatalog = dbOptions.ArcadiaCatalog;
            // Read once at startup: nothing there is worth preparing.
            dbOptions.MaxAutoPrepare = 0;

            // No EnableRetryOnFailure: with it EF copies each result whole before giving the first row, seconds of the
            // startup over the catalogues' tens of thousands of rows. Nothing reads Arcadia once the server is up.
            builder.UseNpgsql(dbOptions.ConnectionString());
        });

        services.AddDbContextPool<TelecasterContext>((serviceProvider, builder) =>
        {
            var config = serviceProvider.GetService<IConfiguration>();
            var dbOptions = config.GetSection("Database").Get<DatabaseOptions>();
            dbOptions.InitialCatalog = dbOptions.TelecasterCatalog;

            builder
                .UseNpgsql(dbOptions.ConnectionString(), options => options.EnableRetryOnFailure());
        });
    }
}
