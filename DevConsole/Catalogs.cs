using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Navislamia.Configuration.Options;
using Navislamia.Game.Services;
using Serilog;

namespace DevConsole;

/// <summary>
/// The data files shipped beside the server (<c>*.73.json</c>, written by the exporters of <c>tools/</c>), read once at
/// startup straight with System.Text.Json: through the configuration provider their arrays cost tens of seconds.
/// Every property a file carries reaches the options, so a new list needs no line here.
/// </summary>
internal static class Catalogs
{
    public static void Configure(IServiceCollection services, HostBuilderContext context)
    {
        // What a file leaves out comes from the settings.
        services.Configure<ItemShopOptions>(context.Configuration.GetSection("ItemShop"));
        services.Configure<AuctionCatalogOptions>(context.Configuration.GetSection("AuctionCatalog"));
        services.Configure<MonsterSpawnOptions>(context.Configuration.GetSection("MonsterSpawns"));

        var root = context.HostingEnvironment.ContentRootPath;
        Load<ItemShopOptions>(services, root, "item-shop", "ItemShop", "the shop is empty");
        Load<AuctionCatalogOptions>(services, root, "auction-catalog", "AuctionCatalog",
            "every item is uncategorised and the keyword search finds nothing");
        Load<HuntaholicCatalogOptions>(services, root, "huntaholic-catalog", "HuntaholicCatalog", "there is no HuntaHolic");
        Load<LevelCurveOptions>(services, root, "level-curve", "LevelCurve", "the experience curve is the database's");
        // 64-bit, because the master-class tier overflows the database's integer[].
        Load<JobLevelCostOptions>(services, root, "job-level-costs", "JobLevelCosts", "only the base job tier has costs");
        Load<CreatureCatalogOptions>(services, root, "creature-catalog", "CreatureCatalog",
            "nothing can be tamed nor summoned");
        Load<PetCatalogOptions>(services, root, "pet-catalog", "PetCatalog", "no cage calls a pet");
        // GameContent::GetCreatureFarmTicketCount answers 0 for a key it does not carry, which refuses the deposition.
        Load<CreatureFarmTicketCostOptions>(services, root, "creature-farm-costs", "CreatureFarmTicketCosts",
            "the farm refuses every creature");
        Load<FieldPropOptions>(services, root, "field-props", "FieldPropCatalog", "there is no portal nor prop");
        Load<MonsterDropOptions>(services, root, "monster-drops", "MonsterDropCatalog", "monsters drop nothing");
        Load<MonsterSkillOptions>(services, root, "monster-skills", "MonsterSkillCatalog", "monsters cast nothing");
        Load<MonsterSpawnOptions>(services, root, "monster-spawns", "MonsterSpawnCatalog", "the world has no monster");
        Load<MonsterRoamingOptions>(services, root, "monster-roaming", "MonsterRoamingCatalog", "no monster patrols");
        Load<NpcDialogOptions>(services, root, "npc-dialogs", "NpcDialogCatalog", "no NPC answers");
        Load<MarketCatalogOptions>(services, root, "market-catalog", "MarketCatalog", "every merchant refuses to open");
        Load<SkillCatalogOptions>(services, root, "skill-catalog", "SkillCatalog", "no skill can be learned");

        // The monsters of the events GameRules:Events opens today (Halloween Wonderland).
        services.AddOptions<MonsterSpawnOptions>().PostConfigure<IOptions<GameRuleOptions>>((options, rules) =>
            options.Areas = options.Areas.Concat(EventMonsterSpawns.Open(rules.Value.Events, DateTime.Now)).ToList());
    }

    private static void Load<T>(IServiceCollection services, string root, string file, string section, string without)
        where T : class
    {
        var path = Path.Combine(root, file + ".73.json");
        if (!File.Exists(path))
        {
            services.Configure<T>(_ => Log.Warning("{File} is missing: {Consequence}", path, without));
            return;
        }

        using var stream = File.OpenRead(path);
        using var document = JsonDocument.Parse(stream);
        var values = new List<(PropertyInfo Property, object Value)>();
        foreach (var entry in document.RootElement.GetProperty(section).EnumerateObject())
        {
            var property = typeof(T).GetProperty(entry.Name)
                ?? throw new InvalidDataException($"{path} carries {entry.Name}, which {typeof(T).Name} does not know");
            values.Add((property, entry.Value.Deserialize(property.PropertyType)));
        }

        services.Configure<T>(options =>
        {
            foreach (var (property, value) in values) property.SetValue(options, value);
        });
    }
}
