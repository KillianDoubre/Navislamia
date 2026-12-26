namespace Navislamia.Game.Services.Stats;

public enum StatTarget
{
    None = 0,
    Strength,
    Vitality,
    Dexterity,
    Agility,
    Intelligence,
    Wisdom,
    Luck,
    AttackPointRight,
    AttackPointLeft,
    MagicPoint,
    Defence,
    MagicDefence,
    BlockDefence,
    BlockChance,
    AccuracyRight,
    AccuracyLeft,
    MagicAccuracy,
    Avoid,
    MagicAvoid,
    Critical,
    CriticalPower,
    AttackSpeed,
    CastingSpeed,
    CoolTimeSpeed,
    MoveSpeed,
    AttackRange,
    MaxWeight,
    ItemChance,
    HpRegenPoint,
    HpRegenPercentage,
    MpRegenPoint,
    MpRegenPercentage,
    MaxHp,
    MaxMp,
    MaxStamina,
    MaxChaos,
    NoneResistance,
    FireResistance,
    WaterResistance,
    WindResistance,
    EarthResistance,
    LightResistance,
    DarkResistance,
    MaxSp,
    PerfectBlock,
    PhysicalDefIgnore,
    PhysicalDefIgnoreRatio,
    MagicalDefIgnore,
    MagicalDefIgnoreRatio,
    PhysicalPenetration,
    PhysicalPenetrationRatio,
    MagicalPenetration,
    MagicalPenetrationRatio,

    /// <summary><c>STATUS_HP_REGEN_STOPPED</c>: above 0, the HP stop regenerating.</summary>
    HpRegenStop,

    /// <summary><c>STATUS_MP_REGEN_STOPPED</c>.</summary>
    MpRegenStop,

    /// <summary><c>STATUS_MOVE_SPEED_FIXED</c>: above 0, the move speed whatever else changes it (a changed form).</summary>
    FixedMoveSpeed,

    /// <summary><c>m_fCreatureCardChance</c>: what is added to the factor on the creature cards of a loot, 0.1 for +10 %.</summary>
    CreatureCardChance
}
