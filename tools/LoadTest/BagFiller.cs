using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories;
using Navislamia.Game.Services;

namespace Navislamia.LoadTest;

/// <summary>
/// The bags of players who keep everything (<c>--bag n</c>): each bot holds <c>n</c> different items on average, half as
/// many for some and half again for others, drawn from every category of the 7.3 client's items — equipment of any rank
/// and enhancement, cards, creature cards, cages, soulstones, cubes, consumables, materials. The same bot always gets the
/// same bag, and two bots hardly share anything. The rows are written before anybody logs in, born as the server makes
/// them (<see cref="ItemBirth"/>), so the server under test starts from the same point with full bags as without.
/// </summary>
public sealed class BagFiller
{
    /// <summary>What a bag may weigh: well under the three quarters of a level 60 that would halve its walk.</summary>
    private const double MaxWeight = 400;

    /// <summary>An item that lasts less would be gone from one run to the next.</summary>
    private const int ShortestPeriod = 7 * 86400;

    private const int AtOnce = 8;

    public readonly record struct Candidate(int Code, double Weight, ItemBaseType Tab, ItemType Class, bool Single, int Rank);

    private readonly ConcurrentDictionary<int, HashSet<int>> _codes = new();

    /// <summary>Whether an item of a bot's bag was put there by the filler: neither its kit nor its loot.</summary>
    public bool Holds(int bot, int code) => _codes.TryGetValue(bot, out var codes) && codes.Contains(code);

    public string Description { get; private set; } = "";

    /// <summary>
    /// A bag: a category drawn first, then an item in it, so that the thousands of weapons do not crowd out the forty
    /// cages. Whatever would leave no weight for the items still to come is drawn again.
    /// </summary>
    public static List<(Candidate Item, int Count)> Compose(int bot, int seed, int average, IReadOnlyList<Candidate[]> categories,
        double maxWeight = MaxWeight)
    {
        var random = new Random(unchecked(seed * 10007 + bot));
        var wanted = average / 2 + random.Next(average + 1);
        var bag = new List<(Candidate, int)>(wanted);
        var taken = new HashSet<int>();
        var weight = 0.0;
        for (var draw = 0; bag.Count < wanted && draw < wanted * 50; draw++)
        {
            var category = categories[random.Next(categories.Count)];
            var item = category[random.Next(category.Length)];
            var left = maxWeight - weight - (wanted - bag.Count - 1);
            if (item.Weight > left || !taken.Add(item.Code)) continue;
            var most = item.Single ? 1 : item.Weight <= 0 ? 50 : (int)Math.Clamp((left - item.Weight) / 20 / item.Weight + 1, 1, 50);
            var count = 1 + random.Next(most);
            bag.Add((item, count));
            weight += item.Weight * count;
        }

        return bag;
    }

    public static async Task<BagFiller> RunAsync(LoadOptions options, CancellationToken stop)
    {
        var clock = Stopwatch.StartNew();
        var arcadia = new DbContextOptionsBuilder<ArcadiaContext>().UseNpgsql(options.ArcadiaDatabase).Options;
        var telecaster = new DbContextOptionsBuilder<TelecasterContext>().UseNpgsql(options.TelecasterDatabase).Options;
        var templates = new ItemMatchCatalog(new ItemResourceRepository(arcadia));
        var categories = await CategoriesAsync(arcadia, stop);

        var filler = new BagFiller();
        long items = 0;
        var different = new ConcurrentDictionary<int, bool>();
        var count = options.Stages.Max();
        await Parallel.ForEachAsync(Enumerable.Range(1, count), new ParallelOptions { MaxDegreeOfParallelism = AtOnce, CancellationToken = stop },
            async (bot, token) =>
            {
                var bag = Compose(bot, options.Seed, options.Bag, categories,
                    // Nobody walks in the loading test: a bag as long as asked, whatever it weighs.
                    options.Reload ? double.PositiveInfinity : MaxWeight);
                filler._codes[bot] = bag.Select(i => i.Item.Code).ToHashSet();
                foreach (var (item, _) in bag) different[item.Code] = true;
                Interlocked.Add(ref items, bag.Count);

                await using var db = new TelecasterContext(telecaster);
                var name = LoadOptions.CharacterName(options.Prefix, bot);
                var character = await db.Characters.AsNoTracking().Where(c => c.CharacterName == name).Select(c => c.Id).FirstAsync(token);
                var held = (await db.Items.Where(i => i.CharacterId == character).Select(i => new { i.ItemResourceId, i.Idx }).ToListAsync(token));
                var codes = held.Select(i => (int)i.ItemResourceId).ToHashSet();
                var place = held.Select(i => i.Idx).DefaultIfEmpty(0).Max();
                var random = new Random(bot);
                foreach (var (item, amount) in bag.Where(i => !codes.Contains(i.Item.Code)))
                {
                    var row = new ItemEntity
                    {
                        CharacterId = character, ItemResourceId = item.Code, Amount = amount, Idx = ++place,
                        WearInfo = ItemWearType.None, GenerateBySource = ItemGenerateSource.Basic
                    };
                    // A ranked piece of equipment has often been worked on.
                    ItemBirth.Apply(row, templates, enhance: item.Rank > 0 && item.Tab == ItemBaseType.Armor && random.Next(2) == 0
                        ? random.Next(1, 11) : ItemBirth.FromResource);
                    db.Items.Add(row);
                }

                await db.SaveChangesAsync(token);
            });

        filler.Description = $"{items / (double)count:0} different items per bag on average ({options.Bag / 2} to {options.Bag / 2 + options.Bag}), " +
                             $"{different.Count} different ones in all, from {categories.Count} categories";
        Console.WriteLine($"Bags: {filler.Description}, in {clock.Elapsed.TotalSeconds:0} s.");
        return filler;
    }

    private static async Task<IReadOnlyList<Candidate[]>> CategoriesAsync(DbContextOptions<ArcadiaContext> options, CancellationToken stop)
    {
        await using var db = new ArcadiaContext(options);
        var kits = Kit.All.SelectMany(k => k.Items).Select(i => i.Code).ToHashSet();
        var rows = await db.ItemResources.AsNoTracking()
            .Where(i => i.Id > 0 && (i.DecreaseType == ItemDecreaseTimeType.Permanent || i.AvailablePeriod >= ShortestPeriod))
            .Select(i => new { i.Id, i.Weight, i.ItemBaseType, i.ItemType, i.Group, i.ItemUseFlag, i.Rank })
            .OrderBy(i => i.Id).ToListAsync(stop);
        return rows.Where(i => !kits.Contains((int)i.Id) && (double)i.Weight <= MaxWeight / 4)
            .GroupBy(i => (i.ItemBaseType, i.ItemType, i.Group))
            .OrderBy(g => g.Key.ItemBaseType).ThenBy(g => g.Key.ItemType).ThenBy(g => g.Key.Group)
            .Select(g => g.Select(i => new Candidate((int)i.Id, (double)i.Weight, i.ItemBaseType, i.ItemType,
                !ItemUseRules.HasFlag((int)i.ItemUseFlag, ItemUseFlag.Join), i.Rank)).ToArray())
            .ToList();
    }
}
