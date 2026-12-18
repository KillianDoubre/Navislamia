using Navislamia.Game.DataAccess.Maintenance;
﻿using System.Threading.Tasks;
using System.Linq;
using System.IO;
using System.Text.Json;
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
using Navislamia.Game.Services.Props;
using Navislamia.Game.Services.Pets;
using Navislamia.Game.Services.Rates;
using Serilog;
using Serilog.Exceptions;

namespace DevConsole;

public class Program
{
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

        var host = CreateHostBuilder(setRole ? System.Array.Empty<string>() : args).Build();

        Log.Logger.Information($"\n{Resources.arcadia}");
        Log.Logger.Information("Navislamia starting...");

        var scopeFactory = host.Services.GetRequiredService<IServiceScopeFactory>();
        using (var scope = scopeFactory.CreateScope())
        {
            var arcadia = scope.ServiceProvider.GetRequiredService<ArcadiaContext>();
            var telecaster = scope.ServiceProvider.GetRequiredService<TelecasterContext>();
            await arcadia.Database.MigrateAsync();
            var backfillEthereal = (await telecaster.Database.GetPendingMigrationsAsync())
                .Contains(EtherealDurabilityBackfill.Migration);
            await telecaster.Database.MigrateAsync();
            if (backfillEthereal)
            {
                var filled = await EtherealDurabilityBackfill.RunAsync(telecaster,
                    host.Services.GetRequiredService<IItemMatchCatalog>());
                Log.Logger.Information("Filled the ethereal durability of {Count} items made before the wear", filled);
            }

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

        if (setRole)
        {
            var saved = await host.Services.GetRequiredService<ICharacterService>()
                .SavePermissionAsync(roleTarget, (int)role);
            System.Console.WriteLine(saved ? $"{roleTarget} is now {StaffRoles.Name(role)}." : "Character not found.");
            Log.Logger.Warning("Console set the role of {Character} to {Role}: {Result}", roleTarget, StaffRoles.Name(role),
                saved ? "saved" : "character not found");
            System.Environment.ExitCode = saved ? 0 : 1;
            await Log.CloseAndFlushAsync();
            return;
        }

        host.Services.GetRequiredService<MonsterMovementService>();
        host.Services.GetRequiredService<MonsterAiService>();
        host.Services.GetRequiredService<ISkillCastService>();
        host.Services.GetRequiredService<RateEventTicker>();
        host.Services.GetRequiredService<PetBehaviorService>();
        // PartyManager::Init: the stored parties are back before the network opens.
        var parties = host.Services.GetRequiredService<Navislamia.Game.Services.Party.IPartyService>();
        await parties.LoadAsync();
        // Official Community/PartyLoader.cpp:281-359: guild and linked attack parties return together.
        await host.Services.GetRequiredService<Navislamia.Game.Services.Guilds.IGuildService>().LoadAsync();

        await host.RunAsync();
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
                ConfigureOptions(services, context);
                ConfigureServices(services);
                ConfigureDataAccess(services);
            })
            .UseSerilog((context, configuration) =>
            {
                configuration.ReadFrom.Configuration(context.Configuration)
                    .Enrich.With(new SourceContextEnricher())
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
        services.Configure<DungeonOptions>(context.Configuration.GetSection("Dungeons"));
        services.Configure<UploadOptions>(context.Configuration.GetSection("Network:Upload"));
        services.Configure<ScriptOptions>(context.Configuration.GetSection("Script"));
        services.Configure<NpcScriptOptions>(context.Configuration.GetSection("NpcScripts"));
        services.Configure<MapOptions>(context.Configuration.GetSection("Map"));
        services.Configure<ServerOptions>(context.Configuration.GetSection("Server"));
        ConfigureRates(services, context);
        ConfigureMonsterSpawns(services, context);
        ConfigureNpcDialogs(services, context);
        ConfigureSkillCatalog(services, context);
        ConfigureMonsterDrops(services, context);
        ConfigureMonsterSkills(services, context);
        ConfigureFieldProps(services, context);
        ConfigureMarketCatalog(services, context);
        ConfigurePetCatalog(services, context);
        ConfigureCreatureFarmTicketCosts(services, context);
        ConfigureJobLevelCosts(services, context);
        ConfigureLevelCurve(services, context);
        ConfigureCreatureCatalog(services, context);
        ConfigureHuntaholicCatalog(services, context);
        ConfigureAuctionCatalog(services, context);
        ConfigureItemShop(services, context);
    }

    /// <summary>
    /// The item shop: the <c>ItemShop</c> section of appsettings, and its articles from <c>item-shop.73.json</c>.
    /// Without the file the shop opens empty.
    /// </summary>
    private static void ConfigureItemShop(IServiceCollection services, HostBuilderContext context)
    {
        services.Configure<ItemShopOptions>(context.Configuration.GetSection("ItemShop"));
        var catalogPath = Path.Combine(context.HostingEnvironment.ContentRootPath, "item-shop.73.json");
        if (!File.Exists(catalogPath))
        {
            return;
        }

        using var stream = File.OpenRead(catalogPath);
        using var document = JsonDocument.Parse(stream);
        var catalog = document.RootElement.GetProperty("ItemShop")
            .Deserialize<ItemShopOptions>() ?? new ItemShopOptions();
        services.PostConfigure<ItemShopOptions>(options => options.Entries = catalog.Entries);
    }

    /// <summary>
    /// The auction catalogue (<c>auction-catalog.73.json</c>, <c>tools/export_auction_catalog.py</c>): categories and
    /// item names for the search. Without it every item is uncategorised and the keyword search finds nothing.
    /// </summary>
    private static void ConfigureAuctionCatalog(IServiceCollection services, HostBuilderContext context)
    {
        var catalogPath = Path.Combine(context.HostingEnvironment.ContentRootPath, "auction-catalog.73.json");
        if (!File.Exists(catalogPath))
        {
            services.Configure<AuctionCatalogOptions>(_ => { });
            return;
        }

        using var stream = File.OpenRead(catalogPath);
        using var document = JsonDocument.Parse(stream);
        var catalog = document.RootElement.GetProperty("AuctionCatalog")
            .Deserialize<AuctionCatalogOptions>() ?? new AuctionCatalogOptions();
        services.Configure<AuctionCatalogOptions>(options =>
        {
            options.Categories = catalog.Categories;
            options.Items = catalog.Items;
            options.AutomaticAuctions = catalog.AutomaticAuctions;
            options.LocalFlag = context.Configuration.GetValue("AuctionCatalog:LocalFlag", catalog.LocalFlag);
            options.TimeZone = context.Configuration.GetValue("AuctionCatalog:TimeZone", catalog.TimeZone);
        });
    }

    /// <summary>
    /// The HuntaHolic catalogue (<c>huntaholic-catalog.73.json</c>, <c>tools/export_huntaholic_catalog.py</c>): Bear
    /// Road's lobby, dungeon, tiers and respawns. Without it there is no HuntaHolic.
    /// </summary>
    private static void ConfigureHuntaholicCatalog(IServiceCollection services, HostBuilderContext context)
    {
        var catalogPath = Path.Combine(context.HostingEnvironment.ContentRootPath, "huntaholic-catalog.73.json");
        if (!File.Exists(catalogPath))
        {
            services.Configure<HuntaholicCatalogOptions>(_ => { });
            return;
        }

        using var stream = File.OpenRead(catalogPath);
        using var document = JsonDocument.Parse(stream);
        var catalog = document.RootElement.GetProperty("HuntaholicCatalog")
            .Deserialize<HuntaholicCatalogOptions>() ?? new HuntaholicCatalogOptions();
        services.Configure<HuntaholicCatalogOptions>(options => options.Huntaholics = catalog.Huntaholics);
    }

    /// <summary>
    /// The pets the 7.3 client knows (<c>tools/export_pet_catalog.py</c> from its <c>db_pet.rdb</c>). Without
    /// the file, no cage calls a pet and using one is only acknowledged.
    /// </summary>
    /// <summary>
    /// The JP cost of a job level at each job depth (<c>job-level-costs.73.json</c>, 64-bit because the
    /// master-class tier overflows the database's <c>integer[]</c>). Without the file only the base tier works,
    /// from the database.
    /// </summary>
    /// <summary>The 7.3 client's experience curve (<c>level-curve.73.json</c>); without it the database curve.</summary>
    private static void ConfigureLevelCurve(IServiceCollection services, HostBuilderContext context)
    {
        var catalogPath = Path.Combine(context.HostingEnvironment.ContentRootPath, "level-curve.73.json");
        if (!File.Exists(catalogPath))
        {
            services.Configure<LevelCurveOptions>(_ => { });
            return;
        }

        using var stream = File.OpenRead(catalogPath);
        using var document = JsonDocument.Parse(stream);
        var curve = document.RootElement.GetProperty("LevelCurve").Deserialize<LevelCurveOptions>() ?? new LevelCurveOptions();
        services.Configure<LevelCurveOptions>(options => options.Exp = curve.Exp);
    }

    private static void ConfigureJobLevelCosts(IServiceCollection services, HostBuilderContext context)
    {
        var catalogPath = Path.Combine(context.HostingEnvironment.ContentRootPath, "job-level-costs.73.json");
        if (!File.Exists(catalogPath))
        {
            services.Configure<JobLevelCostOptions>(_ => { });
            return;
        }

        using var stream = File.OpenRead(catalogPath);
        using var document = JsonDocument.Parse(stream);
        var catalog = document.RootElement.GetProperty("JobLevelCosts")
            .Deserialize<JobLevelCostOptions>() ?? new JobLevelCostOptions();

        services.Configure<JobLevelCostOptions>(options => options.Depths = catalog.Depths);
    }

    /// <summary>
    /// The creature catalogue (<c>creature-catalog.73.json</c>, <c>tools/export_creature_catalog.py</c>): summons with
    /// their stats, name parts, tamable monster names. Without it nothing can be tamed nor summoned.
    /// </summary>
    private static void ConfigureCreatureCatalog(IServiceCollection services, HostBuilderContext context)
    {
        var catalogPath = Path.Combine(context.HostingEnvironment.ContentRootPath, "creature-catalog.73.json");
        if (!File.Exists(catalogPath))
        {
            services.Configure<CreatureCatalogOptions>(_ => { });
            return;
        }

        using var stream = File.OpenRead(catalogPath);
        using var document = JsonDocument.Parse(stream);
        var catalog = document.RootElement.GetProperty("CreatureCatalog")
            .Deserialize<CreatureCatalogOptions>() ?? new CreatureCatalogOptions();

        services.Configure<CreatureCatalogOptions>(options =>
        {
            options.Summons = catalog.Summons;
            options.NamePrefixes = catalog.NamePrefixes;
            options.NamePostfixes = catalog.NamePostfixes;
            options.TamableMonsterNames = catalog.TamableMonsterNames;
            options.SummonExp = catalog.SummonExp;
            options.Enhance = catalog.Enhance;
        });
    }

    private static void ConfigurePetCatalog(IServiceCollection services, HostBuilderContext context)
    {
        var catalogPath = Path.Combine(context.HostingEnvironment.ContentRootPath, "pet-catalog.73.json");
        if (!File.Exists(catalogPath))
        {
            services.Configure<PetCatalogOptions>(_ => { });
            return;
        }

        using var stream = File.OpenRead(catalogPath);
        using var document = JsonDocument.Parse(stream);
        var catalog = document.RootElement.GetProperty("PetCatalog")
            .Deserialize<PetCatalogOptions>() ?? new PetCatalogOptions();

        services.Configure<PetCatalogOptions>(options => options.Pets = catalog.Pets);
    }

    /// <summary>
    /// The creature-farm ticket-cost table (<c>creature-farm-costs.73.json</c>,
    /// <c>tools/export_creature_farm_costs.py</c>): the line <c>(rate, form, enhance_level)</c> of a deposited
    /// card, which no frame carries. Without it every key answers 0 — the answer the official
    /// <c>GameContent::GetCreatureFarmTicketCount</c> gives for a key it does not carry — so every deposition is
    /// refused, never accepted unpriced.
    /// </summary>
    private static void ConfigureCreatureFarmTicketCosts(IServiceCollection services, HostBuilderContext context)
    {
        var catalogPath = Path.Combine(context.HostingEnvironment.ContentRootPath, "creature-farm-costs.73.json");
        if (!File.Exists(catalogPath))
        {
            services.Configure<CreatureFarmTicketCostOptions>(_ => { });
            return;
        }

        using var stream = File.OpenRead(catalogPath);
        using var document = JsonDocument.Parse(stream);
        var catalog = document.RootElement.GetProperty("CreatureFarmTicketCosts")
            .Deserialize<CreatureFarmTicketCostOptions>() ?? new CreatureFarmTicketCostOptions();

        services.Configure<CreatureFarmTicketCostOptions>(options => options.Rows = catalog.Rows);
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

    /// <summary>
    /// Read directly with System.Text.Json like the spawn and drop catalogs: flattening these arrays
    /// through the configuration provider costs tens of seconds at startup.
    /// </summary>
    private static void ConfigureFieldProps(IServiceCollection services, HostBuilderContext context)
    {
        var catalogPath = Path.Combine(context.HostingEnvironment.ContentRootPath, "field-props.73.json");
        if (!File.Exists(catalogPath))
        {
            services.Configure<FieldPropOptions>(_ => { });
            return;
        }

        using var stream = File.OpenRead(catalogPath);
        using var document = JsonDocument.Parse(stream);
        var catalog = document.RootElement.GetProperty("FieldPropCatalog")
            .Deserialize<FieldPropOptions>() ?? new FieldPropOptions();

        services.Configure<FieldPropOptions>(options =>
        {
            options.Templates = catalog.Templates;
            options.Spawns = catalog.Spawns;
            options.Dungeons = catalog.Dungeons;
        });
    }

    private static void ConfigureMonsterDrops(IServiceCollection services, HostBuilderContext context)
    {
        var catalogPath = Path.Combine(context.HostingEnvironment.ContentRootPath, "monster-drops.73.json");
        if (!File.Exists(catalogPath))
        {
            services.Configure<MonsterDropOptions>(_ => { });
            return;
        }

        using var stream = File.OpenRead(catalogPath);
        using var document = JsonDocument.Parse(stream);
        var catalog = document.RootElement.GetProperty("MonsterDropCatalog")
            .Deserialize<MonsterDropOptions>() ?? new MonsterDropOptions();

        services.Configure<MonsterDropOptions>(options =>
        {
            options.Tables = catalog.Tables;
            options.Groups = catalog.Groups;
            options.Monsters = catalog.Monsters;
        });
    }

    private static void ConfigureMonsterSkills(IServiceCollection services, HostBuilderContext context)
    {
        var catalogPath = Path.Combine(context.HostingEnvironment.ContentRootPath, "monster-skills.73.json");
        if (!File.Exists(catalogPath))
        {
            services.Configure<MonsterSkillOptions>(_ => { });
            return;
        }

        using var stream = File.OpenRead(catalogPath);
        using var document = JsonDocument.Parse(stream);
        var catalog = document.RootElement.GetProperty("MonsterSkillCatalog")
            .Deserialize<MonsterSkillOptions>() ?? new MonsterSkillOptions();

        services.Configure<MonsterSkillOptions>(options => options.Links = catalog.Links);
    }

    private static void ConfigureMonsterSpawns(IServiceCollection services, HostBuilderContext context)
    {
        services.Configure<MonsterSpawnOptions>(context.Configuration.GetSection("MonsterSpawns"));
        var catalogPath = Path.Combine(context.HostingEnvironment.ContentRootPath, "monster-spawns.73.json");

        if (!File.Exists(catalogPath))
        {
            return;
        }

        using var stream = File.OpenRead(catalogPath);
        using var document = JsonDocument.Parse(stream);
        var catalog = document.RootElement.GetProperty("MonsterSpawnCatalog")
            .Deserialize<MonsterSpawnOptions>() ?? new MonsterSpawnOptions();

        services.Configure<MonsterSpawnOptions>(options =>
        {
            options.Spawns = catalog.Spawns;
            options.Areas = catalog.Areas;
        });
    }

    private static void ConfigureNpcDialogs(IServiceCollection services, HostBuilderContext context)
    {
        var catalogPath = Path.Combine(context.HostingEnvironment.ContentRootPath, "npc-dialogs.73.json");
        if (!File.Exists(catalogPath))
        {
            services.Configure<NpcDialogOptions>(_ => { });
            return;
        }

        using var stream = File.OpenRead(catalogPath);
        using var document = JsonDocument.Parse(stream);
        var catalog = document.RootElement.GetProperty("NpcDialogCatalog")
            .Deserialize<NpcDialogOptions>() ?? new NpcDialogOptions();

        services.Configure<NpcDialogOptions>(options =>
        {
            options.Npcs = catalog.Npcs;
            options.Dialogs = catalog.Dialogs;
        });
    }

    /// <summary>
    /// The merchant catalogue. Like the dialog catalogue it is a versioned JSON export rather than the
    /// reference's SQL Server MarketResource table; the file may legitimately hold no row (no export
    /// available yet), in which case every merchant refuses to open instead of showing an empty window.
    /// </summary>
    private static void ConfigureMarketCatalog(IServiceCollection services, HostBuilderContext context)
    {
        var catalogPath = Path.Combine(context.HostingEnvironment.ContentRootPath, "market-catalog.73.json");
        if (!File.Exists(catalogPath))
        {
            services.Configure<MarketCatalogOptions>(_ => { });
            return;
        }

        using var stream = File.OpenRead(catalogPath);
        using var document = JsonDocument.Parse(stream);
        var catalog = document.RootElement.GetProperty("MarketCatalog")
            .Deserialize<MarketCatalogOptions>() ?? new MarketCatalogOptions();

        services.Configure<MarketCatalogOptions>(options => options.Markets = catalog.Markets);
    }

    private static void ConfigureSkillCatalog(IServiceCollection services, HostBuilderContext context)
    {
        var catalogPath = Path.Combine(context.HostingEnvironment.ContentRootPath, "skill-catalog.73.json");
        if (!File.Exists(catalogPath))
        {
            services.Configure<SkillCatalogOptions>(_ => { });
            return;
        }

        using var stream = File.OpenRead(catalogPath);
        using var document = JsonDocument.Parse(stream);
        var catalog = document.RootElement.GetProperty("SkillCatalog")
            .Deserialize<SkillCatalogOptions>() ?? new SkillCatalogOptions();

        services.Configure<SkillCatalogOptions>(options => options.Jobs = catalog.Jobs);
    }

    private static void ConfigureServices(IServiceCollection services)
    {
        services.AddSingleton<IGameModule, GameModule>();
        services.AddSingleton<IWorldRepository, WorldRepository>();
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
        services.AddSingleton<IMarketCatalog, MarketCatalog>();
        services.AddSingleton<IMarketService, MarketService>();
        services.AddSingleton<IMarketTradeService, MarketTradeService>();
        services.AddSingleton<IMonsterResourceRepository, MonsterResourceRepository>();
        services.AddSingleton<ILevelResourceRepository, LevelResourceRepository>();
        services.AddSingleton<IAuctionCateryResourceRepository, AuctionCateryResourceRepository>();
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
        services.AddSingleton<IItemWearCatalog, ItemWearCatalog>();
        services.AddSingleton<IEtherealSacrificeCatalog, EtherealSacrificeCatalog>();
        services.AddSingleton<IItemUseService, ItemUseService>();
        services.AddSingleton<IRecallFeatherService, RecallFeatherService>();
        services.AddSingleton<Navislamia.Game.Services.Belt.IBeltService, Navislamia.Game.Services.Belt.BeltService>();
        services.AddSingleton<ISkillCardService, SkillCardService>();
        services.AddSingleton<IItemDonateService, ItemDonateService>();
        services.AddSingleton<DonationStore>();
        services.AddSingleton<IDonationRankingService, DonationRankingService>();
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
        // The deposit's cost table is the socle's creature-farm-costs.73.json (ConfigureCreatureFarmTicketCosts).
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
        services.AddSingleton<Navislamia.Game.Services.Channels.IChannelManager,
            Navislamia.Game.Services.Channels.ChannelManager>();
        services.AddSingleton<Navislamia.Game.Services.Deathmatch.IDeathmatchCatalog,
            Navislamia.Game.Services.Deathmatch.DeathmatchCatalog>();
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
        services.AddSingleton<INetworkService>(provider => provider.GetRequiredService<NetworkService>());
        services.AddSingleton<MonsterMovementService>();
        services.AddSingleton<IMonsterSkillCatalog, MonsterSkillCatalog>();
        services.AddSingleton<IMonsterSkillService, MonsterSkillService>();
        services.AddSingleton<MonsterAiService>();
        services.AddSingleton<ICharacterService, CharacterService>();
        services.AddSingleton<IBannedWordsRepository, BannedWordsRepository>();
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

            builder
                .UseNpgsql(dbOptions.ConnectionString(), options => options.EnableRetryOnFailure());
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
