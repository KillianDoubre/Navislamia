using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.Services.Buffs;
using Navislamia.Game.Services.Combat;

namespace Navislamia.Game.Services;

/// <summary>What the states of a monster keep it from doing, and which states a monster refuses.</summary>
public partial class MonsterWorldState
{
    private readonly Stats.IStateCatalog _stateCatalog;

    public ActionBlock BlockedActions(long instanceId)
    {
        lock (_stateLock) return BlockedActionsLocked(instanceId);
    }

    private ActionBlock BlockedActionsLocked(long instanceId)
    {
        if (!_states.TryGetValue(instanceId, out var states) || states.Count == 0) return ActionBlock.None;
        var blocked = Restraint.Of(_stateCatalog, states, ServerClock.Now);

        // StructMonster::IsSkillCastable: mute silences every skill of a monster, spells or not.
        return (blocked & ActionBlock.Magic) != 0 && states.Exists(state => state.StateId == MuteState)
            ? blocked | ActionBlock.Skill
            : blocked;
    }

    private const int MuteState = 6013;

    public bool TryGetFear(long instanceId, out ActiveBuff fear, out float extraSpeed)
    {
        lock (_stateLock)
        {
            if (_states.TryGetValue(instanceId, out var states))
            {
                return Restraint.TryGetFear(_stateCatalog, states, ServerClock.Now, out fear, out extraSpeed);
            }
        }

        fear = default;
        extraSpeed = 0f;
        return false;
    }

    /// <summary>A leg of a flight, or null when an obstacle or the edge of the map stands in the way.</summary>
    public MoveOrder? BeginFlight(long instanceId, float destX, float destY, byte speed)
    {
        lock (_stateLock)
        {
            var (x, y) = CurrentPosition(instanceId);
            return CanFlee(x, y, destX, destY) ? BeginMoveLocked(instanceId, destX, destY, speed) : null;
        }
    }

    public bool CanFlee(float x, float y, float destX, float destY) =>
        Navislamia.Game.Services.Movement.PlayerMoveRules.InMap(destX, destY)
        && (_collision.IsEmpty || !_collision.IsBlocked(destX, destY) && !_collision.IsWalkBlocked(x, y, destX, destY));

    /// <summary>
    /// <c>StructCreature::AddState</c>, <c>RESULT_LIMIT_TARGET</c>: a boss takes none of the states that say so, a runaway
    /// none at all, and neither a dungeon connector nor an auto trap can be frightened.
    /// </summary>
    public static bool Refuses(MonsterInstance monster, Casting.StateRule rule, int stateId) =>
        (rule.TimeType & StateTimeType.NotActableToBoss) != 0 && IsBoss(monster)
        || monster.FightType == MonsterFightType.Runaway
        || stateId == Restraint.FearState
        && monster.FightType is MonsterFightType.DungeonConnector or MonsterFightType.AutoTrap;
}
