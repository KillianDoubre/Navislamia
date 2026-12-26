using System;

namespace Navislamia.Game.Services;

public enum MonsterAiAction
{
    Idle,
    Acquire,
    Chase,
    Attack,
    Drop
}

/// <summary>
/// The pure decisions behind monster AI, ported from the reference server's
/// <c>Monster::AI_processAttack</c> and simplified to a single enemy. This is the tested core;
/// <c>MonsterAiService</c> is the I/O shell that reads world state and sends packets around it.
/// </summary>
public static class MonsterAiRules
{
    /// <summary>The reference multiplies chase and cast ranges by 12 to reach world units.</summary>
    public const int RangeScale = 12;

    public static int ScaledChaseRange(int chaseRange) => RangeScale * Math.Max(0, chaseRange);

    public static int ScaledVisibleRange(int visibleRange) => RangeScale * Math.Max(0, visibleRange);

    /// <summary>
    /// Damage lands on the player's hit points with a floor of <b>zero</b>: a character at 0 HP is a
    /// legal state. The client learns it is dead from that value — the killing swing's
    /// <c>target_hp</c> and the <c>hp</c> property — because this version has no death packet.
    /// </summary>
    public static int PlayerHpAfterDamage(int playerHp, int damage) => Math.Max(0, playerHp - damage);

    /// <summary>
    /// Whether a character is a valid target: a dead one is neither acquired nor hit, so a monster
    /// never swings at a corpse.
    /// </summary>
    public static bool IsAlive(int characterHp) => characterHp > 0;

    public static float Distance(float ax, float ay, float bx, float by) =>
        CombatRange.Distance(ax, ay, bx, by);

    /// <param name="hasTarget">Whether the monster already holds an aggro target.</param>
    /// <param name="isAggressive">The monster's <c>FirstAttack</c> flag.</param>
    /// <param name="streamedToPlayer">Whether the target player currently sees the monster; a monster
    /// may never act on a player it is not streamed to.</param>
    /// <param name="cooldownElapsed">Whether the attack cooldown has passed.</param>
    /// <param name="attackReach">The real per-monster melee reach from <see cref="CombatRange"/>.</param>
    /// <summary>
    /// The official group aggro (<c>StructMonster::processFirstAttack</c>, 2012-11 <c>0x140160c90</c>): when a
    /// monster carrying <c>f_group_first_attack</c> takes a target on sight, every monster of the same
    /// <c>monster_group</c> within its first-attack range takes it too. The range is taken as the sight range
    /// the acquisition itself uses.
    /// </summary>
    public static bool JoinsGroupAttack(MonsterInstance leader, float leaderX, float leaderY,
        MonsterInstance member, float memberX, float memberY)
        => leader.GroupFirstAttack && leader.MonsterGroup != 0
           && member.InstanceId != leader.InstanceId && member.MonsterGroup == leader.MonsterGroup
           && Distance(leaderX, leaderY, memberX, memberY) <= ScaledVisibleRange(leader.VisibleRange);

    /// <summary>
    /// <c>StructMonster::AddHate</c>, <c>IsGroupRevenger</c>: a monster that is struck calls the others of its group within
    /// four fifths of its sight.
    /// </summary>
    public static bool AnswersTheCall(MonsterInstance struck, float struckX, float struckY,
        MonsterInstance member, float memberX, float memberY)
        => struck.CallsItsKin && struck.MonsterGroup != 0 && member.Layer == struck.Layer
           && member.InstanceId != struck.InstanceId && member.MonsterGroup == struck.MonsterGroup
           && MonsterFightType.CanAttack(member.FightType)
           && Distance(struckX, struckY, memberX, memberY) <= ScaledVisibleRange(struck.VisibleRange) * 0.8f;

    public static MonsterAiAction Decide(
        bool hasTarget,
        bool isAggressive,
        bool streamedToPlayer,
        bool cooldownElapsed,
        float monsterX, float monsterY,
        float homeX, float homeY,
        float playerX, float playerY,
        int visibleRange,
        int chaseRange,
        float attackReach)
    {
        if (!hasTarget)
        {
            if (isAggressive && streamedToPlayer
                && Distance(monsterX, monsterY, playerX, playerY) <= ScaledVisibleRange(visibleRange))
            {
                return MonsterAiAction.Acquire;
            }

            return MonsterAiAction.Idle;
        }

        if (!streamedToPlayer
            || Distance(homeX, homeY, monsterX, monsterY) > ScaledChaseRange(chaseRange))
        {
            return MonsterAiAction.Drop;
        }

        if (Distance(monsterX, monsterY, playerX, playerY) <= attackReach)
        {
            return cooldownElapsed ? MonsterAiAction.Attack : MonsterAiAction.Idle;
        }

        return MonsterAiAction.Chase;
    }

    /// <summary>
    /// A step toward the player that stops short of stacking on them, mirroring the reference's habit
    /// of walking to just inside attack range rather than onto the target.
    /// </summary>
    public static (float X, float Y) ChaseStep(float monsterX, float monsterY, float playerX,
        float playerY, float attackReach)
    {
        var distance = Distance(monsterX, monsterY, playerX, playerY);
        var stop = attackReach * 0.8f;
        if (distance <= stop)
        {
            return (monsterX, monsterY);
        }

        var travel = (distance - stop) / distance;
        return (
            monsterX + (playerX - monsterX) * travel,
            monsterY + (playerY - monsterY) * travel);
    }
}
