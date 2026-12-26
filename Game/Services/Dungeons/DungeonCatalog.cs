using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Microsoft.Extensions.Options;
using Navislamia.Configuration.Options;

namespace Navislamia.Game.Services.Dungeons;

public sealed record DungeonDefinition(int Id, int LocalFlag, int Kind, int Level, int X, int Y,
    int SiegeX, int SiegeY, int DefenceX, int DefenceY, int RaidOpen, int RaidClose,
    int SiegeOpen, int SiegeClose, int CellX, int CellY, int Boss1 = 0, int Boss2 = 0,
    int Connector = 0, int ConnectorX = 0, int ConnectorY = 0, int Core = 0, int CoreX = 0, int CoreY = 0,
    int GuildParties = 0, int MercenaryParties = 0, int RaidParties = 0, int CoreName = 0)
{
    /// <summary>The posts its siege is fought for (<c>TacticalPositionResource</c>).</summary>
    public TacticalPosition[] Posts { get; init; } = Array.Empty<TacticalPosition>();

    /// <summary>The monsters holding those posts and the core (<c>guardian_spawn</c> of server_init.lua).</summary>
    public GuardianSpawn[] Guardians { get; init; } = Array.Empty<GuardianSpawn>();
}

public sealed record TacticalPosition(int DungeonId, int Id, int X, int Y, int PropId);

/// <summary>
/// A <c>respawn_guardian</c> or <c>respawn_environmental_guardian</c> line. <see cref="Position"/> 0 is the core; an
/// environmental guardian comes back by itself <see cref="IntervalTicks"/> after its death, the others with their post.
/// </summary>
public sealed record GuardianSpawn(int DungeonId, int Position, int X, int Y, int MonsterId, int Count, uint IntervalTicks,
    bool Environmental);

public sealed record InstanceDefinition(int Id, int LocalFlag, int X, int Y);
public sealed record InstanceType(int DungeonId, int Type, int MinLevel, int MaxLevel, int ItemId, int ItemCount)
{
    public bool Allows(int level) => level >= MinLevel && level < MaxLevel;
}
public sealed record InstanceRespawn(int DungeonId, int Type, int Left, int Top, int Right, int Bottom,
    int MonsterId, int Count, int Period, int Controlled, int Group = 0);

/// <summary>A prop an instance poses on its layer when it is created (<c>InstanceDungeonHealingPropResource</c>).</summary>
public sealed record InstanceProp(int DungeonId, int Type, int PropId, int X, int Y, float ZOffset = 0,
    float RotateX = 0, float RotateY = 0, float RotateZ = 0, float ScaleX = 1, float ScaleY = 1, float ScaleZ = 1);

/// <summary>The <c>FieldPropResource</c> columns of the props instances pose: the skill and the script a double-click runs.</summary>
public sealed record DungeonPropTemplate(int Id, int ActivateSkillId, string Script, int MinLevel, int MaxLevel);

/// <summary>
/// A monster whose <c>script_on_dead</c> is <c>add_field_prop(prop, seconds, #@pos_x@#, #@pos_y@#, #@pos_layer@#, z, …)</c>:
/// a secret dungeon's key monster, whose death opens the portal where it fell.
/// </summary>
public sealed record DeathProp(int MonsterId, int PropId, int Seconds, float ZOffset = 0, float RotateX = 0,
    float RotateY = 0, float RotateZ = 0, float ScaleX = 1, float ScaleY = 1, float ScaleZ = 1);

public sealed record RespawnBox(int Left, int Top, int Right, int Bottom);

/// <summary>
/// A <c>random_respawn.lua</c> entry for a key monster: <see cref="Count"/> kept alive, each brought back
/// <see cref="IntervalTicks"/> after its death in one of the boxes, drawn at random.
/// </summary>
public sealed record KeyMonsterRespawn(int Id, int MonsterId, uint IntervalTicks, int Count, bool Wandering,
    RespawnBox[] Boxes);

/// <summary><c>vulcanus_clear_reward(layer, floor)</c>: what clearing a room of a floor gives, by difficulty.</summary>
public sealed record VulcanusReward(int Difficulty, int Floor, long Exp, long Jp, long Gold);

public sealed class DungeonCatalog
{
    public Dictionary<int, DungeonDefinition> Dungeons { get; }
    public Dictionary<int, InstanceDefinition> Instances { get; }
    public InstanceType[] Types { get; }
    public InstanceRespawn[] Respawns { get; }
    public HashSet<int> Secrets { get; }
    public Dictionary<int, int> NpcDungeons { get; }
    public Dictionary<int, int[]> Exits { get; }
    public InstanceProp[] InstanceProps { get; }
    public Dictionary<int, DungeonPropTemplate> PropTemplates { get; }
    public VulcanusReward[] VulcanusRewards { get; }
    public Dictionary<int, DeathProp> DeathProps { get; }
    public KeyMonsterRespawn[] KeyMonsterRespawns { get; }

    public DungeonCatalog(IOptions<DungeonOptions> options)
    {
        using var stream = typeof(DungeonCatalog).Assembly.GetManifestResourceStream("Navislamia.DungeonResources.json")
            ?? throw new InvalidOperationException("Missing embedded dungeon resources");
        var data = JsonSerializer.Deserialize<CatalogData>(stream);
        var flag = options.Value.LocalFlag;
        Dungeons = data.Dungeons.GroupBy(d => d.Id).ToDictionary(g => g.Key,
            g => g.FirstOrDefault(d => d.LocalFlag == flag)
                ?? g.FirstOrDefault(d => (d.LocalFlag & flag) != 0)
                ?? throw new InvalidOperationException($"No regional dungeon row for {g.Key}, flag {flag}"));
        foreach (var id in Dungeons.Keys.ToArray())
            Dungeons[id] = Dungeons[id] with
            {
                Posts = data.TacticalPositions.Where(p => p.DungeonId == id).ToArray(),
                Guardians = data.Guardians.Where(g => g.DungeonId == id).ToArray()
            };
        foreach (var (id, hours) in options.Value.Schedules)
        {
            if (!Dungeons.TryGetValue(id, out var dungeon))
                throw new InvalidOperationException($"Dungeons:Schedules names dungeon {id}, which does not exist");
            Dungeons[id] = dungeon with
            {
                RaidOpen = hours.RaidOpen ?? dungeon.RaidOpen, RaidClose = hours.RaidClose ?? dungeon.RaidClose,
                SiegeOpen = hours.SiegeOpen ?? dungeon.SiegeOpen, SiegeClose = hours.SiegeClose ?? dungeon.SiegeClose
            };
        }
        // An instance whose map the 7.3 client does not hold (Cubric, 30000) is not entered (ClientLaterContent).
        if (!options.Value.KeepClientLaterInstances)
            data.Instances = data.Instances.Where(i => !ClientLaterContent.Instances.Contains(i.Id)).ToArray();
        Instances = data.Instances.GroupBy(d => d.Id).ToDictionary(g => g.Key,
            g => g.FirstOrDefault(d => d.LocalFlag == flag || d.LocalFlag == 0)
                ?? g.First(d => (d.LocalFlag & flag) != 0));
        Types = data.Types;
        Respawns = data.Respawns;
        Secrets = data.Secrets.ToHashSet();
        NpcDungeons = data.NpcDungeons;
        Exits = data.Exits;
        InstanceProps = data.InstanceProps ?? Array.Empty<InstanceProp>();
        PropTemplates = (data.PropTemplates ?? Array.Empty<DungeonPropTemplate>()).ToDictionary(t => t.Id);
        VulcanusRewards = data.VulcanusRewards ?? Array.Empty<VulcanusReward>();
        DeathProps = (data.DeathProps ?? Array.Empty<DeathProp>()).ToDictionary(p => p.MonsterId);
        KeyMonsterRespawns = data.KeyMonsterRespawns ?? Array.Empty<KeyMonsterRespawn>();
    }

    /// <summary>
    /// <c>GetDungeonID( x, y )</c>, then <c>GetInstanceDungeonID</c>: the dungeon whose map tile holds the position, 0 for none.
    /// </summary>
    public int DungeonAt(float x, float y)
    {
        static (int, int) Tile(float a, float b) => ((int)(a / 16128), (int)(b / 16128));
        var tile = Tile(x, y);
        foreach (var dungeon in Dungeons.Values)
            if (dungeon.X > 0 && Tile(dungeon.X, dungeon.Y) == tile) return dungeon.Id;
        foreach (var instance in Instances.Values)
            if (instance.X > 0 && Tile(instance.X, instance.Y) == tile) return instance.Id;
        return 0;
    }

    private sealed class CatalogData
    {
        public DungeonDefinition[] Dungeons { get; set; }
        public TacticalPosition[] TacticalPositions { get; set; }
        public GuardianSpawn[] Guardians { get; set; }
        public InstanceDefinition[] Instances { get; set; }
        public InstanceType[] Types { get; set; }
        public InstanceRespawn[] Respawns { get; set; }
        public int[] Secrets { get; set; }
        public Dictionary<int, int> NpcDungeons { get; set; }
        public Dictionary<int, int[]> Exits { get; set; }
        public InstanceProp[] InstanceProps { get; set; }
        public DungeonPropTemplate[] PropTemplates { get; set; }
        public VulcanusReward[] VulcanusRewards { get; set; }
        public DeathProp[] DeathProps { get; set; }
        public KeyMonsterRespawn[] KeyMonsterRespawns { get; set; }
    }
}

public static class DungeonRules
{
    // Official schedules count seconds from Monday in server local time.
    public static bool IsOpen(DateTimeOffset instant, TimeZoneInfo zone, int opening, int closing)
    {
        var local = TimeZoneInfo.ConvertTime(instant, zone);
        var seconds = ((int)local.DayOfWeek + 6) % 7 * 86400 + (int)local.TimeOfDay.TotalSeconds;
        return opening <= closing ? seconds >= opening && seconds <= closing
            : seconds >= opening || seconds <= closing;
    }

    public static int SecretForOwner(int dungeon) => dungeon switch
    {
        130300 or 130500 => 70101,
        130800 or 130900 => 120201,
        121000 => 100101,
        122000 => 90101,
        123000 => 80101,
        120700 => 110101,
        _ => 0
    };
    public static int SecretForPortal(int prop) => prop switch
    {
        120291 => 120201, 100191 => 100101, 90191 => 90101,
        80191 => 80101, 110191 => 110101, 70191 => 70101, _ => 0
    };
}
