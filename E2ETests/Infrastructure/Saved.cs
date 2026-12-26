using Microsoft.EntityFrameworkCore;
using Navislamia.Game.DataAccess.Entities.Enums;

namespace Navislamia.E2ETests.Infrastructure;

/// <summary>What the database holds of a character once its session is over: the only truth a cheat could have changed.</summary>
public sealed record Saved(long Gold, long StoredGold, long Jp, int Level, IReadOnlyDictionary<int, long> Bag, IReadOnlyDictionary<int, long> Storage)
{
    /// <summary>The codes worn, by the player or one of its creatures.</summary>
    public IReadOnlyList<int> Worn { get; init; } = Array.Empty<int>();

    public long InBag(int code) => Bag.GetValueOrDefault(code);
    public long InStorage(int code) => Storage.GetValueOrDefault(code);

    public static async Task<Saved> OfAsync(Player player)
    {
        await using var db = GameWorld.Telecaster();
        var character = await db.Characters.AsNoTracking().Include(c => c.Items).SingleAsync(c => c.CharacterName == player.Name);
        var stored = await db.Items.AsNoTracking()
            .Where(i => i.AccountId == character.AccountId && i.CharacterId == null && i.AuctionId == null).ToListAsync();
        var gold = await db.AccountStorageGolds.AsNoTracking().Where(g => g.AccountId == character.AccountId).SumAsync(g => g.Gold);
        return new Saved(character.Gold, gold, character.Jp, character.Lv, Sum(character.Items!), Sum(stored))
        {
            Worn = character.Items!.Where(i => i.WearInfo != ItemWearType.None).Select(i => (int)i.ItemResourceId).ToArray()
        };

        static Dictionary<int, long> Sum(IEnumerable<Navislamia.Game.DataAccess.Entities.Telecaster.ItemEntity> items) =>
            items.GroupBy(i => (int)i.ItemResourceId).ToDictionary(g => g.Key, g => g.Sum(i => i.Amount));
    }
}
