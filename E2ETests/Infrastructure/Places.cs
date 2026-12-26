using System.Text.Json;
using Navislamia.Game.Maps.Collision;

namespace Navislamia.E2ETests.Infrastructure;

/// <summary>Where the scenarios play. Each hunting scenario gets a ground of its own: a kill never disturbs another.</summary>
public static class Places
{
    /// <summary>
    /// Fields (location type 2) where duels and PK are allowed; one per scenario that fights another player.
    /// No monster area within 700 units: a bite would end a duel (<c>Interfered</c>).
    /// </summary>
    private static readonly (int X, int Y)[] Fields =
    {
        (89100, 121007), (111052, 118416), (99916, 69235), (132668, 76652), (138720, 143580), (103229, 57300),
        (128338, 76433), (102620, 81025), (146743, 157420), (128774, 83822), (123679, 156585), (98248, 141837),
        (155007, 146856), (92117, 137022), (142148, 70634), (135291, 127888), (132413, 85130), (134443, 104069),
        (126864, 50043), (94500, 94225), (155909, 89307), (142906, 147883), (126576, 59551), (168304, 120289),
    };

    public static readonly (int X, int Y) DevaTown = (7405, 6340);

    /// <summary>The dungeons the suite's server keeps open all week: to raids, to sieges, and to the siege of an ownerless one.</summary>
    public const int RaidDungeon = 130600, SiegeDungeon = 130700, EmptyDungeon = 130400;

    /// <summary>Monsters of levels 1 to 8 that neither attack on sight nor are traps or dummies.</summary>
    private static readonly Lazy<(int X, int Y)[]> Grounds = new(() => Load(MonstersOfLevels(1, 8), 2));
    private static readonly Lazy<(int X, int Y)[]> TameableGrounds = new(() => Load(MonstersOfLevels(1, 8), 2, Tameable()).Take(12).ToArray());
    private static readonly Lazy<(int X, int Y)[]> DangerousGrounds = new(() => Load(MonstersOfLevels(12, 18), 8));
    private static readonly Lazy<(int X, int Y)[]> ToughGrounds = new(() => Load(MonstersOfLevels(45, 65), 6));
    private static readonly Lazy<(int X, int Y)[]> QuietPlaces = new(LoadQuiet);
    private static int _quiet = -1, _tameable = -1, _field = -1, _ground = -1, _dangerous = -1, _tough = -1;

    public static (int X, int Y) Field() => Next(Fields, ref _field);

    /// <summary>A place without monsters, for whoever needs peace and not the rules of a field.</summary>
    public static (int X, int Y) Quiet() => Next(QuietPlaces.Value, ref _quiet);

    public static (int X, int Y) Ground() => Next(Grounds.Value.Except(TameableGrounds.Value).ToArray(), ref _ground);

    /// <summary>One of these grounds where a creature can be tamed: kept for who needs it.</summary>
    public static (int X, int Y) TameableGround() => Next(TameableGrounds.Value, ref _tameable);

    /// <summary>Monsters of levels 12 to 18 that only answer blows: they wound a beginner without killing it at once.</summary>
    public static (int X, int Y) DangerousGround() => Next(DangerousGrounds.Value, ref _dangerous);

    /// <summary>Monsters of levels 45 to 65 that only answer blows: they outlive a spell of several hits.</summary>
    public static (int X, int Y) ToughGround() => Next(ToughGrounds.Value, ref _tough);

    /// <summary>The fullest area of the monsters of one group (<c>grp</c>).</summary>
    public static (int X, int Y) GroundOfGroup(int group)
    {
        return Load(MonstersOfGroup(group), 3)[0];
    }

    /// <summary>Monsters that never strike first but call their kin (<c>f_response_race</c>), and their <c>monster_group</c>.</summary>
    public static ((int X, int Y) Ground, IReadOnlyDictionary<int, int> Groups) KinGround()
    {
        using var arcadia = GameWorld.Arcadia();
        var groups = arcadia.MonsterResources.Where(m => m.ResponseRace == 1 && m.FirstAttack == 0 && m.FightType == 0 && m.MonsterGroup != 0
                && m.Level <= 60 && m.Hp < 100_000)
            .Select(m => new { m.Id, m.MonsterGroup }).ToDictionary(m => (int)m.Id, m => m.MonsterGroup);
        return (Load(groups.Keys.ToHashSet(), 5, dense: true)[0], groups);
    }

    public static HashSet<int> MonstersOfGroup(int group)
    {
        using var arcadia = GameWorld.Arcadia();
        return arcadia.MonsterResources.Where(m => m.Grp == group && m.FightType == 0 && m.Hp < 100_000).Select(m => (int)m.Id).ToHashSet();
    }

    /// <summary>What a player sees around it: a circle of 540 units.</summary>
    private const double ViewArea = Math.PI * 540 * 540;

    /// <summary>Two scenarios on one ground steal each other's monsters: better to say it than to fail at random.</summary>
    private static (int X, int Y) Next((int X, int Y)[] places, ref int taken) =>
        Interlocked.Increment(ref taken) is var index && index < places.Length
            ? places[index] : throw new InvalidOperationException($"Every one of the {places.Length} hunting grounds is taken: open more in Places.");

    /// <summary>The monsters that fight back (fight_type 0): not the scenery, which takes the blows and strolls on.</summary>
    private static readonly Lazy<HashSet<int>> Fighters = new(() =>
    {
        using var arcadia = GameWorld.Arcadia();
        return arcadia.MonsterResources.Where(m => m.FightType == 0).Select(m => (int)m.Id).ToHashSet();
    });

    public static bool FightsBack(int monster) => Fighters.Value.Contains(monster);

    /// <summary>The ground of the first hunting quest: its scenarios kill everything in view.</summary>
    private static bool NearTheTrainer(int x, int y) => Math.Abs(x - 165000) < 2000 && Math.Abs(y - 52500) < 2000;

    private static HashSet<int> MonstersOfLevels(int low, int high)
    {
        using var arcadia = GameWorld.Arcadia();
        return arcadia.MonsterResources.Where(m => m.Level >= low && m.Level <= high && m.FirstAttack == 0 && m.FightType == 0 && m.Hp < 100_000)
            .Select(m => (int)m.Id).ToHashSet();
    }

    /// <summary>The monsters that some empty card can hold.</summary>
    private static HashSet<int> Tameable()
    {
        using var arcadia = GameWorld.Arcadia();
        var summons = arcadia.SummonResources.Where(s => s.CardId > 0).Select(s => (long)s.Id).ToHashSet();
        return arcadia.MonsterResources.Where(m => m.TamingId > 0 && m.FightType == 0).Select(m => new { m.Id, m.TamingId }).AsEnumerable()
            .Where(m => summons.Contains(m.TamingId)).Select(m => (int)m.Id).ToHashSet();
    }

    /// <summary>
    /// The centres of the areas holding at least <paramref name="count"/> of these monsters, 1 200 units apart: all of
    /// them, or those that also hold one of <paramref name="among"/>. The fullest first, or the most crowded; with
    /// <paramref name="among"/>, those that show the most of them from their centre: the places are drawn at each start of
    /// the server, and a wide area may leave its few tameable monsters all out of view.
    /// </summary>
    public static (int X, int Y)[] Load(IReadOnlySet<int> monsters, int count, IReadOnlySet<int>? among = null, bool dense = false)
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(
            Path.Combine(GameWorld.Repository(), "DevConsole", "monster-spawns.73.json")));
        var areas = document.RootElement.GetProperty("MonsterSpawnCatalog").GetProperty("Areas").EnumerateArray()
            .Select(a => (X: (a.GetProperty("Left").GetInt32() + a.GetProperty("Right").GetInt32()) / 2,
                Y: (a.GetProperty("Top").GetInt32() + a.GetProperty("Bottom").GetInt32()) / 2,
                Chosen: among is null ? 0 : a.GetProperty("Monsters").EnumerateArray().Where(m => among.Contains(m.GetProperty("ResourceId").GetInt32()))
                    .Sum(m => m.GetProperty("Count").GetInt32()),
                Count: a.GetProperty("Monsters").EnumerateArray().Where(m => monsters.Contains(m.GetProperty("ResourceId").GetInt32()))
                    .Sum(m => m.GetProperty("Count").GetInt32()),
                Size: Math.Max(1.0, Math.Abs((double)(a.GetProperty("Right").GetInt32() - a.GetProperty("Left").GetInt32())
                    * (a.GetProperty("Bottom").GetInt32() - a.GetProperty("Top").GetInt32())))))
            .Where(a => a.Count >= count)
            .OrderByDescending(a => among is not null ? a.Chosen * Math.Min(1, ViewArea / a.Size) : dense ? a.Count / a.Size : a.Count);
        var kept = new List<(int X, int Y)>();
        var chosen = new List<(int X, int Y)>();
        foreach (var (x, y, inside, _, _) in areas)
            if (kept.All(k => Math.Abs(k.X - x) > 1200 || Math.Abs(k.Y - y) > 1200) && !NearTheTrainer(x, y) && IsOpen(x, y))
            {
                kept.Add((x, y));
                if (among is null || inside > 0) chosen.Add((x, y));
            }

        return chosen.ToArray();
    }

    /// <summary>Around the fields, 1 200 units from them and from each other, and 700 from any monster area.</summary>
    private static (int X, int Y)[] LoadQuiet()
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(
            Path.Combine(GameWorld.Repository(), "DevConsole", "monster-spawns.73.json")));
        var areas = document.RootElement.GetProperty("MonsterSpawnCatalog").GetProperty("Areas").EnumerateArray()
            .Select(a => (Left: a.GetProperty("Left").GetInt32() - 700, Right: a.GetProperty("Right").GetInt32() + 700,
                Top: a.GetProperty("Top").GetInt32() - 700, Bottom: a.GetProperty("Bottom").GetInt32() + 700)).ToArray();
        var kept = new List<(int X, int Y)>();
        // The nearest rings first.
        var steps = Enumerable.Range(-6, 13).OrderBy(Math.Abs).ToArray();
        foreach (var (x, y) in steps.SelectMany(dx => steps.SelectMany(dy => Fields.Select(f => (X: f.X + dx * 1300, Y: f.Y + dy * 1300)))))
            if (Fields.Concat(kept).All(k => Math.Abs(k.X - x) > 1200 || Math.Abs(k.Y - y) > 1200) && IsOpen(x, y)
                && !Array.Exists(areas, a => x > a.Left && x < a.Right && y > Math.Min(a.Top, a.Bottom) && y < Math.Max(a.Top, a.Bottom))) kept.Add((x, y));
        return kept.ToArray();
    }

    private static readonly Lazy<CollisionMap> Obstacles = new(() =>
        CollisionMap.Load(Path.Combine(GameWorld.Repository(), "DevConsole", "Maps")));

    private static readonly Lazy<((float X, float Y) From, (float X, float Y) To)[]> PatrolLegs = new(() =>
    {
        using var document = JsonDocument.Parse(File.ReadAllBytes(
            Path.Combine(GameWorld.Repository(), "DevConsole", "monster-roaming.73.json")));
        var catalog = document.RootElement.GetProperty("MonsterRoamingCatalog");
        return catalog.GetProperty("Groups").EnumerateArray().Concat(catalog.GetProperty("Walkers").EnumerateArray()).SelectMany(g =>
        {
            var points = g.GetProperty("Points").EnumerateArray()
                .Select(p => (p.GetProperty("X").GetSingle(), p.GetProperty("Y").GetSingle())).ToArray();
            if (points.Length == 0) points = new[] { (g.GetProperty("X").GetSingle(), g.GetProperty("Y").GetSingle()) };
            return points.Zip(points.Skip(1).Append(points[0]));
        }).ToArray();
    });

    /// <summary>A patrol that passes by would join any fight: none comes within sight of the spot.</summary>
    private static bool IsOffPatrols(int x, int y) => Array.TrueForAll(PatrolLegs.Value, leg =>
    {
        var (dx, dy) = (leg.To.X - leg.From.X, leg.To.Y - leg.From.Y);
        var length = dx * dx + dy * dy;
        var along = length == 0 ? 0 : Math.Clamp(((x - leg.From.X) * dx + (y - leg.From.Y) * dy) / length, 0, 1);
        return MathF.Sqrt(MathF.Pow(x - leg.From.X - along * dx, 2) + MathF.Pow(y - leg.From.Y - along * dy, 2)) > 900;
    });

    /// <summary>No patrol nearby, and no obstacle on the spot nor a hundred units around it: a player put inside one cannot walk.</summary>
    private static bool IsOpen(int x, int y) => IsOffPatrols(x, y) && Enumerable.Range(-1, 3).All(dx => Enumerable.Range(-1, 3)
        .All(dy => !Obstacles.Value.IsBlocked(x + dx * 100, y + dy * 100)));
}
