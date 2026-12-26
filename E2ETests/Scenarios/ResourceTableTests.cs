using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;

namespace Navislamia.E2ETests.Scenarios;

/// <summary>What the catalogues and the tables name must stand in the real database: a hole there gives nothing, silently.</summary>
public sealed class ResourceTableTests : Scenario
{
    private const int GeneratesAnItem = 94;

    /// <summary>
    /// Bags whose content the 7.3 client does not know, which stay closed and kept, and the cage of a pet no one sells.
    /// </summary>
    private static readonly int[] Closed = { 2011720, 2011740, 2012557, 2012609, 2012660, 2012661, 2012764, 2012765, 2012766, 3600083, 3600084, 3600085 };
    private const int NoCage = 700000;

    [Test]
    [Tests.NeedsOfficialScripts]
    public async Task Every_item_given_sold_or_dropped_exists()
    {
        await using var arcadia = GameWorld.Arcadia();
        var known = (await arcadia.ItemResources.AsNoTracking().Select(i => (int)i.Id).ToListAsync()).ToHashSet();
        using var drops = Catalogue("monster-drops");
        var groups = drops.RootElement.GetProperty("MonsterDropCatalog").GetProperty("Groups").EnumerateObject()
            .ToDictionary(g => int.Parse(g.Name), g => g.Value.EnumerateArray().Select(m => Int(m, "ItemId")).ToArray());
        var named = new List<(string Where, int Item)>();
        void Add(string where, IEnumerable<int> items) => named.AddRange(items.Where(i => i != 0).Select(i => (where, i)));

        foreach (var table in drops.RootElement.GetProperty("MonsterDropCatalog").GetProperty("Tables").EnumerateObject())
            Add($"monster {table.Name}", table.Value.EnumerateArray().Select(e => Int(e, "ItemId")));
        // A group naming a missing one gives nothing: those are empty in the official table.
        foreach (var (id, members) in groups) Add($"group {id}", members.Where(m => m > 0));
        using (var market = Catalogue("market-catalog"))
            foreach (var row in market.RootElement.GetProperty("MarketCatalog").GetProperty("Markets").EnumerateArray())
                Add("market " + row.GetProperty("Name").GetString(), new[] { Int(row, "Code") });
        using (var shop = Catalogue("item-shop"))
            Add("item shop", shop.RootElement.GetProperty("ItemShop").GetProperty("Entries").EnumerateArray().Select(e => Int(e, "Code")));
        using (var pets = Catalogue("pet-catalog"))
            Add("pet", pets.RootElement.GetProperty("PetCatalog").GetProperty("Pets").EnumerateArray()
                .Select(e => Int(e, "CageId")).Where(cage => cage != NoCage));
        using (var creatures = Catalogue("creature-catalog"))
            Add("creature", creatures.RootElement.GetProperty("CreatureCatalog").GetProperty("Summons").EnumerateArray().Select(e => Int(e, "CardId")));
        using (var uses = Catalogue("item-use"))
            foreach (var item in uses.RootElement.EnumerateArray())
                if (!Closed.Contains(Int(item, "Id"))) Add($"bag {Int(item, "Id")}", Contents(item));
        foreach (var quest in await arcadia.QuestResources.AsNoTracking().ToListAsync())
            Add($"quest {quest.Id}", new[] { quest.DefaultRewardId, quest.OptionalRewardId1, quest.OptionalRewardId2, quest.OptionalRewardId3,
                quest.OptionalRewardId4, quest.OptionalRewardId5, quest.OptionalRewardId6 });
        await using (var telecaster = GameWorld.Telecaster())
            Add("newcomer", (await telecaster.StarterItems.AsNoTracking().Select(s => s.ItemId).ToListAsync()).Select(id => (int)id));
        Add("script", Regex.Matches(await File.ReadAllTextAsync(Path.Combine(GameWorld.Repository(), "Game", "Scripting", "Scripts", "npc_dialogs.json")),
            @"insert_item\(\s*(\d+)\s*,").Select(m => int.Parse(m.Groups[1].Value)));

        Nothing(named.Where(n => n.Item > 0 ? !known.Contains(n.Item) : !groups.ContainsKey(n.Item))
            .Select(n => $"{n.Item} ({n.Where})").Distinct());
    }

    [Test]
    [Tests.NeedsOfficialScripts]
    public async Task Every_monster_placed_or_called_exists()
    {
        await using var arcadia = GameWorld.Arcadia();
        var known = (await arcadia.MonsterResources.AsNoTracking().Select(m => (int)m.Id).ToListAsync()).ToHashSet();
        using var spawns = Catalogue("monster-spawns");
        var catalog = spawns.RootElement.GetProperty("MonsterSpawnCatalog");
        var named = catalog.GetProperty("Spawns").EnumerateArray().Select(s => ("spawn", Int(s, "MonsterId")))
            .Concat(catalog.GetProperty("Areas").EnumerateArray().SelectMany(a => a.GetProperty("Monsters").EnumerateArray()
                .Select(m => ($"area {Int(a, "SpawnGroupId")}", Int(m, "ResourceId")))))
            .Concat(Regex.Matches(await File.ReadAllTextAsync(Path.Combine(GameWorld.Repository(), "Game", "Scripting", "Scripts", "monster_triggers.lua")),
                @"respawn_near_monster\(\s*[^,()]+,\s*(\d+)\s*,").Select(m => ("trigger", int.Parse(m.Groups[1].Value))));

        Nothing(named.Where(n => !known.Contains(n.Item2)).Select(n => $"{n.Item2} ({n.Item1})").Distinct());
    }

    [Test]
    public async Task Every_state_put_by_a_skill_or_an_item_exists()
    {
        await using var arcadia = GameWorld.Arcadia();
        var known = (await arcadia.StateResources.AsNoTracking().Select(s => (int)s.Id).ToListAsync()).ToHashSet();
        var named = SkillTableTests.Castable().Select(f => ($"skill {f.SkillId}", f.StateId)).ToList();
        using (var uses = Catalogue("item-use"))
            named.AddRange(uses.RootElement.EnumerateArray().Select(i => ($"item {Int(i, "Id")}", Int(i, "StateId"))));

        Nothing(named.Where(n => n.Item2 > 0 && !known.Contains(n.Item2)).Select(n => $"{n.Item2} ({n.Item1})"));
    }

    /// <summary>Every hole, not the first ones only.</summary>
    internal static void Nothing(IEnumerable<string> found)
    {
        var all = found.ToList();
        if (all.Count > 0) Assert.Fail($"{all.Count}: {string.Join(", ", all.Take(200))}");
    }

    private static IEnumerable<int> Contents(JsonElement item)
    {
        foreach (var kind in new[] { "Base", "Opt" })
        {
            var types = item.GetProperty(kind + "Types").EnumerateArray().ToArray();
            for (var i = 0; i < types.Length; i++)
                if ((int)types[i].GetDouble() == GeneratesAnItem) yield return (int)item.GetProperty(kind + "Var1")[i].GetDouble();
        }
    }

    internal static JsonDocument Catalogue(string name) =>
        JsonDocument.Parse(File.ReadAllBytes(Path.Combine(GameWorld.Repository(), "DevConsole", name + ".73.json")));

    private static int Int(JsonElement element, string name) => element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number ? (int)value.GetDouble() : 0;
}
