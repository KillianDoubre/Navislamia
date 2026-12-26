using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Game;

namespace Navislamia.Game.Services;

public interface ISkillCastService
{
    System.Threading.Tasks.Task RestoreBuffsAsync(GameClient client) => System.Threading.Tasks.Task.CompletedTask;
    System.Threading.Tasks.Task SaveBuffsAsync(GameClient client) => System.Threading.Tasks.Task.CompletedTask;
    void SynchronizeBuffs(GameClient client) { }

    /// <summary>The learned skills with the cool time left on each, for the list (403) of the world entry.</summary>
    System.Collections.Generic.IReadOnlyCollection<SkillListEntry> LearnedSkillEntries(ConnectionInfo info) =>
        System.Array.Empty<SkillListEntry>();

    void Cast(GameClient client, GameActionPackets.SkillRequest request);

    /// <summary>
    /// Whether an active state (stun, root, silence, fear…) takes this action away from the player:
    /// <c>IsMovable</c>, <c>IsSkillCastable</c>, <c>IsMagicCastable</c>, <c>IsItemUseable</c>.
    /// </summary>
    bool Blocks(ConnectionInfo info, Combat.ActionBlock action) => false;

    /// <summary>The opposite of <c>IsActable</c> for a living player: its states leave it no action at all.</summary>
    bool IsHelpless(ConnectionInfo info) => false;

    /// <summary>A hit landed on a unit that lives on: the states it ends (<see cref="Combat.StateWaking"/>).</summary>
    void Struck(Combat.CombatActor victim) { }

    /// <summary>Mounting ends the hiding of the rider (<c>EF_RIDING</c>, <c>StructPlayer::MountSummon</c>).</summary>
    void RevealRider(GameClient client) { }

    /// <summary><c>removeStateByDead</c>: the auras and the states a death takes.</summary>
    void EraseStatesOnDeath(GameClient client) { }

    /// <summary>The same for a summon.</summary>
    void EraseSummonStatesOnDeath(GameClient master, uint summonHandle) { }

    /// <summary>The states once the player is alive again, given back or not with their remaining time.</summary>
    void SettleStatesAfterResurrection(GameClient client, bool restore) { }

    /// <summary>
    /// Cancels one of the player's own states, as requested by the client's state window
    /// (<c>TM_CS_REQUEST_REMOVE_STATE</c>, 408).
    /// </summary>
    void RemoveState(GameClient client, GameActionPackets.RemoveStateRequest request);

    void Register(GameClient client);

    void Unregister(GameClient client);

    /// <summary>
    /// Puts <paramref name="stateId"/> on the caster for <paramref name="durationTicks"/> ar_time ticks,
    /// through the same path a buff cast takes — same state handle rule, same expiry tick, same stat
    /// refresh. Used by the GM command <c>/buff</c>.
    /// </summary>
    void ApplyCombatState(Combat.CombatActor target, Combat.CombatActor source, Combat.StateProc proc) { }

    /// <summary><c>StructCooldownProc</c>: the owner's cooling skills get the proc's seconds, then a 403.</summary>
    void ApplyCooldownProc(Combat.CombatActor owner, Combat.CooldownProc proc) { }

    /// <summary>
    /// Clears every skill cooldown of <paramref name="client"/> and of all their creature cards, and sends
    /// <c>TS_SC_SKILL_LIST</c> (403) updates with zero remaining time so the client unlocks them at once.
    /// </summary>
    (int PlayerSkills, int PetSkills) ResetCooldowns(GameClient client) => (0, 0);

    /// <summary>HP and MP given to or taken from a living summon.</summary>
    void ChangeSummonVitals(Combat.CombatActor summon, int hp, int mp) { }

    void ApplyState(GameClient client, int stateId, int stateLevel, uint durationTicks);

    /// <summary>
    /// <c>AddState(code, owner, level, t, -1, true)</c>: puts a state without end on the player (a ride item's riding
    /// state), <c>end_time = -1</c> on the wire, then refreshes the stats. False when the stacking rule refuses it.
    /// </summary>
    bool ApplyPermanentState(GameClient client, int stateId, int stateLevel) => false;
    void ApplyMonsterState(GameClient client, int stateId, int stateLevel, uint durationTicks, long monsterId) =>
        ApplyState(client, stateId, stateLevel, durationTicks);

    /// <summary>The player's cast under way broken, when it is of the family named (<c>MonsterWorldState.AnyCast</c>…).</summary>
    bool BreakCast(GameClient client, int family) => false;

    /// <summary>MP the player loses, never more than it has: what was really lost.</summary>
    int BurnMana(GameClient client, int amount) => 0;

    /// <summary>A monster's blow pushes the player away: where it stops, null when it stays where it was.</summary>
    (float X, float Y)? PushFromMonster(GameClient client, long monsterId, float distance, uint ticks, uint now) => null;

    /// <summary>Whether an item names a spell this server does not have: its use would do nothing.</summary>
    bool IsUnknownItemSkill(int skillId) => false;

    /// <summary>The level of whoever an item is used on (a player, a summon, a monster in sight), null when it is nobody.</summary>
    int? TargetLevel(GameClient client, uint targetHandle) => null;

    /// <summary>Whether a recovery scroll may be used on <paramref name="targetHandle"/>: a living friend within its reach.</summary>
    Navislamia.Game.Network.Packets.ResultCode CheckRecoveryTarget(GameClient client, uint targetHandle) =>
        Navislamia.Game.Network.Packets.ResultCode.NotActable;

    /// <summary>The HP and MP a recovery scroll gives the player or the summon it was used on.</summary>
    void Recover(GameClient client, uint targetHandle, int hp, int mp) { }

    /// <summary><c>CAST_WORLD_STATE</c>: a state put on a player and on the summons they have out.</summary>
    void ApplyWorldState(GameClient client, int stateId, int stateLevel, uint durationTicks) { }

    /// <summary>Applies a self buff or heal carried by an item effect without a learned-skill gate.</summary>
    bool ApplyItemSkill(GameClient client, int skillId, int skillLevel);

    /// <summary>
    /// <c>pClient-&gt;CastSkill(skill_id, 1, self, …)</c> for an instance game spell (64818/64827): the cast a 4250/4251
    /// starts, with its delay and its interruptions; Success when the cast began.
    /// </summary>
    Navislamia.Game.Network.Packets.ResultCode CastInstanceGameSkill(GameClient client, int skillId) =>
        Navislamia.Game.Network.Packets.ResultCode.NotActable;

    /// <summary>
    /// Takes the active instance of <paramref name="stateId"/> off the caster: <c>TS_SC_STATE</c> removal
    /// and the stat refresh, exactly as the expiry tick does. False when no such state is active.
    /// </summary>
    bool RemoveState(GameClient client, int stateId);

    /// <summary>
    /// <c>StructCreature::RemoveStateIf(StateFlagChecker(flag))</c>: takes off every active state whose
    /// <c>state_time_type</c> carries <paramref name="flag"/>, each as <see cref="RemoveState(GameClient,int)"/> does.
    /// Returns how many were removed.
    /// </summary>
    int RemoveStatesWithTimeFlag(GameClient client, Navislamia.Game.DataAccess.Entities.Enums.StateTimeType flag) => 0;

    /// <summary>
    /// <c>StructCreature::RemoveStateByEnteringDeathmatch</c>: removes every active state that does not carry
    /// <c>NotErasableOnEnterDeathmatch</c> (bit 10) and is not an aura. Nothing gives them back on leaving.
    /// </summary>
    void RemoveStatesForDeathmatchEnter(GameClient client) { }

    /// <summary>
    /// Cancels the cast in progress, if it can be cancelled (<c>StructSkill::Cancel</c>): <c>ST_Cancel</c> goes
    /// to the caster and the players who see them. False when there is none or it cannot be.
    /// </summary>
    bool CancelCast(GameClient client) => false;

    /// <summary>The item casting a spell left the bag before it could be spent: the spell stops, cancellable or not.</summary>
    void AbortItemCast(GameClient client, uint itemHandle) { }

    /// <summary><c>turnOffAuraOnSkillReset</c>: the cast in progress stops and the auras of skills taken away go out.</summary>
    void TurnOffAurasOf(GameClient client, System.Collections.Generic.IReadOnlyCollection<int> skillIds) { }
    bool CancelSummonCast(GameClient client, uint handle, bool force = false) => false;
    void ForgetSummonCaster(GameClient client, uint handle) { }
    void OnSummonCasterDamaged(GameClient client, uint handle, int damage) { }

    /// <summary>A hit taken while casting pushes the fire back or may break the cast (<c>casting_type</c>).</summary>
    void OnCasterDamaged(GameClient client, int damage) { }

    /// <summary>
    /// An item's skill used at <paramref name="targetHandle"/>: the Resurrection Scroll (603002, skill 6001)
    /// brings a dead player back; any other skill behaves as <see cref="ApplyItemSkill(GameClient,int,int)"/>.
    /// </summary>
    bool ApplyItemSkill(GameClient client, int skillId, int skillLevel, uint targetHandle) =>
        ApplyItemSkill(client, skillId, skillLevel);

    /// <summary>
    /// Whether an item's spell is cast for real (its casting bar, then its effect when it fires) rather than applied at
    /// once: the return spells (<see cref="Navislamia.Game.DataAccess.Repositories.Interfaces.SkillCastKind.Return"/>).
    /// </summary>
    bool IsCastItemSkill(int skillId) => false;

    /// <summary><see cref="Navislamia.Game.DataAccess.Repositories.Interfaces.SkillCastKind.StateByItem"/>'s price: var(level)
    /// units of item var0, level 1 to 19 (<c>StructSkill::Cast</c>). False for any other spell.</summary>
    bool TryGetItemCost(int skillId, int skillLevel, out int itemCode, out long count)
    {
        itemCode = 0;
        count = 0;
        return false;
    }

    /// <summary><c>StructSkill::TOWN_PORTAL</c>: to the return point, moved by up to 60 units while it is blocked.</summary>
    void TownPortal(GameClient client) { }

    /// <summary><c>StructSkill::RETURN_BACK_FEATHER</c>: back to the position a Return Back Feather keeps.</summary>
    void ReturnTo(GameClient client, float x, float y, byte layer) { }

    /// <summary>
    /// <c>StructCreature::onItemUseEffect</c>, <c>ITEM_EFFECT_INSTANT::SKILL</c>: <c>CastSkill( var1, var2, hTarget, ...,
    /// pItem-&gt;GetHandle() )</c>. The cast starts (<c>ST_Casting</c>) or the refusal comes back, before the item is
    /// spent; <paramref name="onFire"/> runs when it fires.
    /// </summary>
    Navislamia.Game.Network.Packets.ResultCode CastItemSkill(GameClient client, int skillId, int skillLevel,
        uint targetHandle, uint itemHandle, System.Action<GameClient> onFire) =>
        Navislamia.Game.Network.Packets.ResultCode.NotActable;

    Navislamia.Game.Network.Packets.ResultCode CheckItemSkillTarget(GameClient client, int skillId, uint targetHandle) =>
        Navislamia.Game.Network.Packets.ResultCode.Success;
}
