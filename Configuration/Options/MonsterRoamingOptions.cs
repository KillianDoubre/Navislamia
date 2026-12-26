using System.Collections.Generic;

namespace Navislamia.Configuration.Options;

/// <summary>
/// The patrols of the world, <c>monster-roaming.73.json</c>: <c>RoamingResource</c>, <c>RoamingPointResource</c> and the
/// <c>respawn_roaming_mob</c> calls of the Epic 7 Lua (<c>tools/export_monster_roaming.py</c>).
/// </summary>
public class MonsterRoamingOptions
{
    public List<MonsterRoamingGroup> Groups { get; set; } = new();

    /// <summary>The <c>respawn_rare_mob</c> calls of the same script.</summary>
    public List<MonsterWalker> Walkers { get; set; } = new();
}

/// <summary>A monster that follows a route on its own (<c>WAY_POINT_INFO</c>), or stands still when it has none.</summary>
public class MonsterWalker
{
    /// <summary><c>way_point_id</c>, a numbering of its own: patrols and routes share some numbers. 0 = no route.</summary>
    public int Id { get; set; }

    public int MonsterId { get; set; }

    /// <summary>Where it appears, usually the first point of its route.</summary>
    public float X { get; set; }

    public float Y { get; set; }

    public uint RespawnTicks { get; set; }

    /// <summary><c>WAY_POINT_RETURN</c>: from the last point straight to the first. Otherwise it walks its route back.</summary>
    public bool Round { get; set; }

    public List<MonsterRoamingPoint> Points { get; set; } = new();
}

public class MonsterRoamingGroup
{
    public int Id { get; set; }

    /// <summary><c>ROAMING_TYPE_ROUND</c>: after the last point comes the first. Otherwise the patrol walks back.</summary>
    public bool Round { get; set; }

    /// <summary>The speed byte of <c>TS_SC_MOVE</c>: the <c>move_speed</c> of the table ÷ 7, as <c>onRoamingInfo</c> reads it.</summary>
    public byte Speed { get; set; }

    /// <summary><c>HATE_TYPE</c>: 1 each for itself, 2 the first enemy is shared, 4 all the hate is.</summary>
    public int HateType { get; set; }

    /// <summary>The whole group comes back this many ticks after its last death; 0 = each member on its own.</summary>
    public uint RespawnTicks { get; set; }

    /// <summary><c>ATTRIBUTE_HEAL_HP_ON_COMEBACKHOME</c>: the survivors heal when the patrol sets off again.</summary>
    public bool HealsOnReturn { get; set; }

    public List<MonsterRoamingPoint> Points { get; set; } = new();
    public List<MonsterRoamingMember> Members { get; set; } = new();
}

public class MonsterRoamingPoint
{
    public float X { get; set; }
    public float Y { get; set; }
}

public class MonsterRoamingMember
{
    public int MonsterId { get; set; }

    /// <summary>Degrees from the direction the patrol walks in; the member stands behind at 0.</summary>
    public int Angle { get; set; }

    /// <summary>World units from the middle of the patrol.</summary>
    public int Distance { get; set; }

    /// <summary>Its own respawn delay when the group has none; 0 = it never comes back.</summary>
    public uint RespawnTicks { get; set; }
}
