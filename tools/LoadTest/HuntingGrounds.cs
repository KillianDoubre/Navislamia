using System.Globalization;
using System.Text.Json;
using Npgsql;

namespace Navislamia.LoadTest;

/// <summary>
/// The hunting grounds of the combat scenario (<c>--hunt N</c>): the densest monster areas of the server's own spawn
/// catalogue (<c>DevConsole/monster-spawns.73.json</c>, the boxes the server spawns from), kept to the monster levels
/// asked for when Arcadia can be read, spread at least 1 000 units apart. A bot is sent to one with the GM commands a
/// tester would type (<c>/warp</c>), so the test needs the characters' permission for the run only
/// (<see cref="GrantAsync"/>, <see cref="RevokeAsync"/>).
/// </summary>
public sealed class HuntingGrounds
{
    private HuntingGrounds(List<(float X, float Y, int Monsters, double Level)> spots) => Spots = spots;

    public IReadOnlyList<(float X, float Y, int Monsters, double Level)> Spots { get; }

    /// <summary>The spot of a bot: a whole party on the same one, the parties spread over the spots.</summary>
    public (float X, float Y) For(int index, int partySize)
    {
        var group = (index - 1) / Math.Max(1, partySize);
        var spot = Spots[group % Spots.Count];
        return (spot.X, spot.Y);
    }

    public static async Task<HuntingGrounds?> LoadAsync(LoadOptions options)
    {
        var path = options.RepositoryRoot is null ? null
            : Path.Combine(options.RepositoryRoot, "DevConsole", "monster-spawns.73.json");
        if (path is null || !File.Exists(path))
        {
            Console.WriteLine("Chasse : DevConsole/monster-spawns.73.json introuvable.");
            return null;
        }

        var levels = await MonsterLevelsAsync(options.ArcadiaDatabase);
        using var document = JsonDocument.Parse(await File.ReadAllBytesAsync(path));
        var candidates = new List<(float X, float Y, int Monsters, double Level)>();
        foreach (var area in document.RootElement.GetProperty("MonsterSpawnCatalog").GetProperty("Areas").EnumerateArray())
        {
            var count = 0;
            double levelSum = 0;
            var known = 0;
            foreach (var monster in area.GetProperty("Monsters").EnumerateArray())
            {
                var amount = monster.GetProperty("Count").GetInt32();
                count += amount;
                if (levels.TryGetValue(monster.GetProperty("ResourceId").GetInt32(), out var level))
                {
                    levelSum += level * amount;
                    known += amount;
                }
            }

            var average = known > 0 ? levelSum / known : double.NaN;
            if (count < 6) continue;
            if (levels.Count > 0 && (double.IsNaN(average) || average < options.HuntMinLevel || average > options.HuntMaxLevel)) continue;
            var x = (area.GetProperty("Left").GetSingle() + area.GetProperty("Right").GetSingle()) / 2;
            var y = (area.GetProperty("Top").GetSingle() + area.GetProperty("Bottom").GetSingle()) / 2;
            candidates.Add((x, y, count, average));
        }

        var spots = new List<(float X, float Y, int Monsters, double Level)>();
        foreach (var candidate in candidates.OrderByDescending(c => c.Monsters))
        {
            if (spots.Any(s => (s.X - candidate.X) * (s.X - candidate.X) + (s.Y - candidate.Y) * (s.Y - candidate.Y) < 1000 * 1000))
                continue;
            spots.Add(candidate);
            if (spots.Count == options.Hunt) break;
        }

        if (spots.Count == 0)
        {
            Console.WriteLine("Chasse : aucune zone de monstres ne correspond.");
            return null;
        }

        Console.WriteLine($"Chasse : {spots.Count} terrains ({spots.Sum(s => s.Monsters)} monstres" +
                          (levels.Count > 0 ? $", niveau moyen {spots.Average(s => s.Level).ToString("0", CultureInfo.InvariantCulture)})" : ", niveaux inconnus)"));
        return new HuntingGrounds(spots);
    }

    private static async Task<Dictionary<int, int>> MonsterLevelsAsync(string? arcadia)
    {
        var levels = new Dictionary<int, int>();
        if (arcadia is null) return levels;
        try
        {
            await using var connection = new NpgsqlConnection(arcadia);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("""SELECT "Id", "Level" FROM "MonsterResources" """, connection);
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) levels[reader.GetInt32(0)] = reader.GetInt32(1);
        }
        catch (Exception exception)
        {
            Console.WriteLine($"Chasse : Arcadia illisible ({exception.Message}), terrains choisis sans niveau.");
        }

        return levels;
    }

    /// <summary>
    /// Gives the test characters (and only them: the prefix's accounts) the GM permission the hunt needs
    /// (<c>/warp</c>, <c>/immortal</c>, <c>/level</c>), read at world entry. Revoked by <see cref="RevokeAsync"/>.
    /// </summary>
    public static Task<int> GrantAsync(LoadOptions options) => SetPermissionAsync(options, 100);

    public static Task<int> RevokeAsync(LoadOptions options) => SetPermissionAsync(options, 0);

    /// <summary>
    /// Puts the test characters back on one point before the run (<c>--place x,y</c>): a position persists, so the
    /// crowd of the heavy preset needs it after a combat run scattered them over the hunting grounds.
    /// </summary>
    public static async Task<int> PlaceAsync(LoadOptions options, float x, float y)
    {
        if (options.TelecasterDatabase is null) return 0;
        await using var connection = new NpgsqlConnection(options.TelecasterDatabase);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """UPDATE "Characters" SET "Position" = @position, "Layer" = 0 WHERE "AccountName" LIKE @prefix""", connection);
        command.Parameters.AddWithValue("position", new[] { (int)x, (int)y, 0 });
        command.Parameters.AddWithValue("prefix", options.Prefix + "___");
        return await command.ExecuteNonQueryAsync();
    }

    private static async Task<int> SetPermissionAsync(LoadOptions options, int permission)
    {
        if (options.TelecasterDatabase is null) return 0;
        await using var connection = new NpgsqlConnection(options.TelecasterDatabase);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """UPDATE "Characters" SET "Permission" = @permission WHERE "AccountName" LIKE @prefix""", connection);
        command.Parameters.AddWithValue("permission", permission);
        // Three digits after the prefix: load001…, heavy001…, never another account that merely starts the same.
        command.Parameters.AddWithValue("prefix", options.Prefix + "___");
        return await command.ExecuteNonQueryAsync();
    }
}
