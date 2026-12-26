using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories;
using Navislamia.Game.Services;

namespace Navislamia.LoadTest;

/// <summary>
/// The characters of the loading test (<c>entry-bare</c>, <c>entry-worn</c>, <c>entry-heavy</c>): level 60 of a second
/// job with its spells and a past of quests, the same for the three, and then either a handful of consumables, or
/// a full set of worked equipment with it, or that and <c>--bag</c> different items. The rows are written while nobody plays them,
/// so what is measured is only their reading.
/// </summary>
public sealed class LoadedCharacters
{
    private const int FinishedQuests = 100;
    private const int AtOnce = 8;

    public string Description { get; private init; } = "";

    /// <summary>The places the client draws or counts, one item each; two rings, and the spare pair of weapons.</summary>
    private static readonly (ItemWearType Place, ItemWearType Kind)[] Places =
        Enumerable.Range((int)ItemWearType.Weapon, (int)ItemWearType.SpareShield + 1)
            .Select(place => (ItemWearType)place)
            .Where(place => place is not (ItemWearType.Face or ItemWearType.Hair))
            .Select(place => (place, place switch
            {
                ItemWearType.SecondRing => ItemWearType.Ring,
                ItemWearType.SpareWeapon => ItemWearType.Weapon,
                ItemWearType.SpareShield => ItemWearType.Shield,
                _ => place
            })).ToArray();

    public static async Task<LoadedCharacters> PrepareAsync(LoadOptions options, CharacterTemplates templates, CancellationToken stop)
    {
        var clock = Stopwatch.StartNew();
        var count = options.Stages.Max();
        var metrics = new RunMetrics();
        var missing = Enumerable.Range(1, count).Except(await Outfitter.ExistingAsync(options)).ToList();
        await Parallel.ForEachAsync(missing, new ParallelOptions { MaxDegreeOfParallelism = AtOnce, CancellationToken = stop },
            async (index, _) => await new Bot(index, options, templates, metrics).CreateAsync(stop));
        if (!metrics.Problems.IsEmpty)
            throw new InvalidOperationException("Characters not created: " + string.Join(", ", metrics.Problems.Keys));

        var telecaster = new DbContextOptionsBuilder<TelecasterContext>().UseNpgsql(options.TelecasterDatabase).Options;
        var arcadia = new DbContextOptionsBuilder<ArcadiaContext>().UseNpgsql(options.ArcadiaDatabase).Options;
        var births = new ItemMatchCatalog(new ItemResourceRepository(arcadia));
        Dictionary<ItemWearType, Piece[]> wardrobe;
        long[] stones;
        int[] quests;
        await using (var db = new ArcadiaContext(arcadia))
        {
            var kinds = Places.Select(p => p.Kind).Distinct().ToArray();
            wardrobe = (await db.ItemResources.AsNoTracking()
                    .Where(i => i.Id > 0 && kinds.Contains(i.WearType) && i.DecreaseType == ItemDecreaseTimeType.Permanent && i.Rank <= 4)
                    .Select(i => new { i.Id, i.WearType, i.SocketCount }).OrderBy(i => i.Id).ToListAsync(stop))
                .GroupBy(i => i.WearType).ToDictionary(g => g.Key, g => g.Select(i => new Piece(i.Id, i.SocketCount)).ToArray());
            stones = await db.ItemResources.AsNoTracking().Where(i => i.Id > 0 && i.ItemType == ItemType.Soulstone)
                .OrderBy(i => i.Id).Select(i => i.Id).ToArrayAsync(stop);
            quests = (await db.QuestResources.AsNoTracking().OrderBy(q => q.Id).Select(q => q.Id).Take(FinishedQuests)
                .ToArrayAsync(stop)).Select(id => (int)id).ToArray();
        }

        // What the last run left goes, for good: soft-deleted rows would pile up from one run to the next.
        await using (var db = new TelecasterContext(telecaster))
        {
            var named = options.Prefix + "___";
            await db.Database.ExecuteSqlAsync($"""
                DELETE FROM "Items" WHERE "CharacterId" IN (SELECT "Id" FROM "Characters" WHERE "AccountName" LIKE {named})
                """, stop);
        }

        long worn = 0;
        await Parallel.ForEachAsync(Enumerable.Range(1, count), new ParallelOptions { MaxDegreeOfParallelism = AtOnce, CancellationToken = stop },
            async (index, token) =>
            {
                await using var db = new TelecasterContext(telecaster);
                var name = LoadOptions.CharacterName(options.Prefix, index);
                var character = await db.Characters.Include(c => c.Skills).SingleAsync(c => c.CharacterName == name, token);
                var kit = Kit.For(character.Race, index);
                character.Lv = character.MaxReachedLv = Kit.Level;
                character.Jlv = Kit.JobLevel;
                character.CurrentJob = (Job)kit.Job;
                foreach (var spell in kit.Spells.Where(s => character.Skills.All(known => known.SkillId != s.Id)))
                    db.CharacterSkills.Add(new CharacterSkillEntity { CharacterId = character.Id, SkillId = spell.Id, Level = 1 });
                var done = await db.CharacterQuestCompletions.Where(q => q.CharacterId == character.Id).Select(q => q.Code).ToListAsync(token);
                foreach (var code in quests.Except(done))
                    db.CharacterQuestCompletions.Add(new CharacterQuestCompletionEntity
                        { CharacterId = character.Id, Code = code, CompletedAt = DateTime.UtcNow });

                var place = 0;
                ItemEntity Add(long code, long amount, ItemWearType wear, int enhance)
                {
                    var row = new ItemEntity
                    {
                        CharacterId = character.Id, ItemResourceId = code, Amount = amount, Idx = ++place, WearInfo = wear,
                        GenerateBySource = ItemGenerateSource.Basic
                    };
                    ItemBirth.Apply(row, births, enhance: enhance);
                    db.Items.Add(row);
                    return row;
                }

                var random = new Random(unchecked(options.Seed * 31 + index));
                if (options.Worn)
                {
                    foreach (var (wear, kind) in Places)
                    {
                        if (!wardrobe.TryGetValue(kind, out var pieces)) continue;
                        var piece = pieces[random.Next(pieces.Length)];
                        var row = Add(piece.Code, 1, wear, kind <= ItemWearType.Ear ? random.Next(5, 11) : ItemBirth.FromResource);
                        Interlocked.Increment(ref worn);
                        if (piece.Sockets == 0 || stones.Length == 0) continue;
                        row.SocketItemIds = new long[4];
                        for (var socket = 0; socket < Math.Min(4, piece.Sockets); socket++) row.SocketItemIds[socket] = stones[random.Next(stones.Length)];
                        row.Endurance = 1000;
                    }
                }

                foreach (var (code, amount) in new[] { (Kit.Token, 200), (Kit.HpPotion, 100), (Kit.MpPotion, 100) })
                    Add(code, amount, ItemWearType.None, ItemBirth.FromResource);
                await db.SaveChangesAsync(token);
            });

        if (options.Bag > 0) options.Bags = await BagFiller.RunAsync(options, stop);
        // The planner of a table just rewritten, as it would be the day after.
        await using (var db = new TelecasterContext(telecaster))
            await db.Database.ExecuteSqlRawAsync("""VACUUM (ANALYZE) "Items" """, stop);

        var description = $"level {Kit.Level}, {quests.Length} finished quests, " +
                          (options.Worn ? $"{worn / (double)count:0} worn items" : "nothing worn") + ", " +
                          (options.Bags is { } bags ? bags.Description : "three piles of consumables");
        Console.WriteLine($"Characters: {count} ready in {clock.Elapsed.TotalSeconds:0} s ({description}).");
        return new LoadedCharacters { Description = description };
    }

    private readonly record struct Piece(long Code, int Sockets);
}

public sealed partial class Bot
{
    /// <summary>
    /// The loading loop: the list of the lobby, the entry in the world until its last frame, back to the lobby, again. One
    /// connection throughout, so neither the password nor the socket weighs in the figures.
    /// </summary>
    private async Task ReloadAsync(Action entered, CancellationToken stop)
    {
        var game = _game!;
        while (!stop.IsCancellationRequested)
        {
            var asked = Stopwatch.GetTimestamp();
            var characters = await CharacterListAsync(game, stop);
            _metrics.Lobby.Record(Stopwatch.GetElapsedTime(asked).TotalMilliseconds);
            if (characters.Count == 0) throw new BotFailure("game: no character to load");

            lock (_state) _bag.Clear();
            asked = Stopwatch.GetTimestamp();
            await EnterWorldAsync(characters[0].Name, characters[0].Race, stop);
            // The cool times of the items close the entry: the bag, the skills, the quests, the creatures came before.
            await game.WaitForAsync(Frames.ItemCoolTime, LoginTimeout, stop, other: Handle);
            _metrics.FullEntry.Record(Stopwatch.GetElapsedTime(asked).TotalMilliseconds);
            lock (_state) _metrics.ItemsLoaded.Add(_bag.Count);
            _metrics.Loads.Increment();
            entered();

            asked = Stopwatch.GetTimestamp();
            game.Send(Frames.Build(Frames.ReturnLobby, 0));
            var (_, left) = Frames.ResultOf(await game.WaitForAsync(Frames.Result, LoginTimeout, stop,
                f => Frames.ResultOf(f).Request == Frames.ReturnLobby, Handle));
            if (left != 0) throw new BotFailure($"game: return to the lobby refused (code {left})");
            _metrics.BackToLobby.Record(Stopwatch.GetElapsedTime(asked).TotalMilliseconds);
        }
    }
}
