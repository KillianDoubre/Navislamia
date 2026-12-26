using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Buffs;
using Navislamia.Game.Services.Casting;
using Navislamia.Game.Services.Movement;
using Navislamia.Game.Services.Stats;

namespace Navislamia.Game.Services;

/// <summary>
/// What a spell asks of its caster and what paces it (<c>StructSkill::Cast</c>, <c>ProcSkill</c>): the weapon, the HP, the
/// arrows, the item and the state it costs, the casting and cool time speeds, and the common delay before the next one.
/// The client checks all of it too; only the server's own check holds against a modified one.
/// </summary>
public partial class SkillCastService
{
    /// <summary>
    /// <c>need_state_level</c> of the spells that ask for more than the first level of their state, and whether they
    /// spend these levels only (<c>NEED_STATE_EXHAUSE_SPECIFIC</c>) or the whole state, as every other spell does.
    /// </summary>
    private static readonly FrozenDictionary<int, (int Level, bool LevelsOnly)> NeededStates =
        new Dictionary<int, (int, bool)>
        {
            [31108] = (7, false), [41513] = (5, false), [48123] = (1, true), [48124] = (2, true), [48126] = (4, true),
            [48127] = (8, true), [48129] = (4, true), [48130] = (8, true)
        }.ToFrozenDictionary();

    private static (int Level, bool LevelsOnly) NeededState(int skillId) => NeededStates.GetValueOrDefault(skillId, (1, false));

    /// <summary>Whether the caster, player or creature, holds the state a spell asks for, at the level it asks for.</summary>
    private static bool HoldsTheState(Lock gate, List<ActiveBuff> states, CastableBuffFields fields)
    {
        if (fields.Needs is not { StateId: > 0 } needs) return true;
        var wanted = NeededState(fields.SkillId).Level;
        lock (gate) return states.Exists(state => state.StateId == needs.StateId && state.StateLevel >= wanted);
    }

    /// <summary>The state a spell asks for is spent as the cast begins: all of it, or the levels asked for.</summary>
    private void SpendNeededState(GameClient client, SummonPresence summon, CastableBuffFields fields)
    {
        if (fields.Needs is not { StateId: > 0 } needs) return;
        var (level, levelsOnly) = NeededState(fields.SkillId);
        if (levelsOnly && LowerState(client, summon, needs.StateId, level)) return;
        if (summon is null) RemoveState(client, needs.StateId);
        else RemoveSummonStates(client, summon, state => state.StateId == needs.StateId);
    }

    /// <summary><c>DecreaseState</c>: false when nothing of the state would be left, the caller then removes it.</summary>
    private bool LowerState(GameClient client, SummonPresence summon, int stateId, int levels)
    {
        var info = client.ConnectionInfo;
        var states = summon?.ActiveBuffs ?? info.ActiveBuffs;
        ActiveBuff left;
        lock (summon?.BuffLock ?? info.BuffLock)
        {
            var index = states.FindIndex(state => state.StateId == stateId);
            if (index < 0 || states[index].StateLevel <= levels) return false;
            left = states[index] with { StateLevel = states[index].StateLevel - levels };
            states[index] = left;
        }

        SendToSelfAndWatchers(client, GameSkillPackets.BuildState(summon?.Handle ?? info.CharacterHandle, left.StateHandle,
            (uint)stateId, (ushort)left.StateLevel, left.EndTick, left.StartTick, left.Value, left.Text));
        if (summon is null) SendStatRefresh(client, info);
        else RefreshSupportStats(new SupportTarget(client, summon));
        return true;
    }

    /// <summary><c>CalculateMPCost</c> before the states and passives: the flat price and a share of the MP held.</summary>
    private static int MpCost(CastableBuffFields fields, int level, int mp) => (int)Math.Clamp(
        BuffCurve.MpCost(fields, level) + (fields.CostMpPer + fields.CostMpPerSklPer * level) * mp / 100m, 0m, int.MaxValue);

    private static int HpCost(CastableBuffFields fields, int level, long maxHp) => (int)Math.Clamp(
        fields.CostHp + (long)fields.CostHpPerSkl * level + (fields.CostHpPer + fields.CostHpPerSklPer * level) * maxHp / 100m,
        0m, int.MaxValue);

    /// <summary>The caster's HP after the price: a spell never kills the one who casts it.</summary>
    private static int AfterHpCost(int hp, int cost) => Math.Max(Math.Min(hp, 1), hp - cost);

    /// <summary>The arrows a spell shoots (<c>ITEM_CODE_WEARED_BULLET</c>); 0 for any other.</summary>
    private static int ArrowCost(CastableBuffFields fields, int level) =>
        fields.Needs is { CostItem: SkillNeeds.Bullet } needs
            ? Math.Max(0, needs.CostItemCount + needs.CostItemCountPerSkl * level) : 0;

    /// <summary>The spell's price in items of the bag, null when it has none.</summary>
    private static ItemCost BagCost(CastableBuffFields fields, int level)
    {
        if (fields.Needs is not { CostItem: > 0 and not SkillNeeds.Bullet } needs) return null;
        var count = needs.CostItemCount + (long)needs.CostItemCountPerSkl * level;
        return count > 0 ? new ItemCost(needs.CostItem, count) : null;
    }

    /// <summary>The refusals of <c>StructSkill::Cast</c> a learned spell can meet, in its order (weapon, HP, arrows, state).</summary>
    private ResultCode CheckNeeds(ConnectionInfo info, CastableBuffFields fields, int level)
    {
        if (!HoldsTheWeapon(info, fields)) return ResultCode.LimitWeapon;
        if (HpCost(fields, level, info.CharacterMaxHp) is > 0 and var hp && info.CharacterHp - 1 < hp) return ResultCode.NotEnoughHP;
        if (!HasArrowsFor(info, fields, level)) return ResultCode.NotEnoughBullet;
        return HoldsTheState(info.BuffLock, info.ActiveBuffs, fields) ? ResultCode.Success : ResultCode.NotActable;
    }

    private static bool IsAuraOn(ConnectionInfo info, CastableBuffFields fields)
    {
        lock (info.BuffLock) return info.ActiveAuras.GetValueOrDefault(AuraToggle.Group(fields)) == fields.SkillId;
    }

    private static bool HoldsTheWeapon(ConnectionInfo info, CastableBuffFields fields) => fields.Needs is not { } needs
        || SkillWeaponGate.Allows(needs.Weapons, needs.WeaponNotRequired, info.EquippedWeapon, info.WearsShield);

    private static bool HasArrowsFor(ConnectionInfo info, CastableBuffFields fields, int level) =>
        ArrowCost(fields, level) is var arrows
        && (arrows == 0 || Combat.AttackMechanics.HasArrows(info.LeftHand) && info.LeftHand.Amount >= arrows);

    /// <summary>The learned spell's casting delay: <c>delay /= castingSpeed / 100</c>; an item's spell keeps its own.</summary>
    private uint CastDelay(ConnectionInfo info, CastableBuffFields fields, int level, bool fromItem) =>
        CastDelay(BuffCurve.CastDelayTicks(fields, level), fromItem ? 100f : _statService.Compute(info).Total?.CastingSpeed ?? 100f);

    private static uint CastDelay(uint ticks, float castingSpeed) =>
        ticks == 0 || castingSpeed <= 0f ? ticks : (uint)(ticks / (Math.Max(castingSpeed, 1f) / 100f));

    /// <summary><c>GetSkillCoolTime</c>: the cool time, times the cool time speed and what the caster's states make of it.</summary>
    private uint Cooldown(ConnectionInfo info, CastableBuffFields fields, int level) =>
        Cooldown(BuffCurve.CooldownTicks(fields, level), _statService.Compute(info).Total?.CoolTimeSpeed ?? 100f,
            BoostOf(ActiveStatesOf(info), fields).Cooldown);

    private static uint Cooldown(uint ticks, float coolTimeSpeed, float boost) =>
        ticks == 0 || coolTimeSpeed <= 0f ? ticks : (uint)(ticks * (coolTimeSpeed / 100f) * Math.Max(0f, boost));

    /// <summary>Arms the spell's cool time, and that of every learned spell of its group.</summary>
    private void ArmCooldown(ConnectionInfo info, CastableBuffFields fields, int level, uint now)
    {
        var ticks = Cooldown(info, fields, level);
        if (ticks == 0) return;
        var readyAt = unchecked(now + ticks);
        lock (info.CastLock)
        {
            info.SkillCooldowns[fields.SkillId] = readyAt;
            if (fields.CoolTimeGroup == 0) return;
            foreach (var skillId in info.LearnedSkills.Keys)
            {
                if (_catalog.TryGet(skillId, out var other) && other.CoolTimeGroup == fields.CoolTimeGroup)
                {
                    info.SkillCooldowns[skillId] = readyAt;
                }
            }
        }
    }

    /// <summary>
    /// <c>onSkill</c>: a sitting caster stands up, and nothing is cast on the walk. The official refuses a walking caster;
    /// the walk is ended here instead, since the estimate can still be a step behind a client that has arrived.
    /// </summary>
    private void PlantCaster(GameClient client)
    {
        var info = client.ConnectionInfo;
        if (info.IsSitting)
        {
            info.IsSitting = false;
            client.SendActorStatus();
        }

        if (unchecked((int)(info.WalkEndTick - ServerClock.Now)) > 0)
        {
            PlayerMoves.Stop(client, _players);
        }
    }

    /// <summary>
    /// <c>STATUS_COMPLETE</c>: the spell ends, and the next one may start, <c>delay_common</c> after it fired. The client
    /// waits for the <c>ST_Complete</c>; a new cast before it is refused.
    /// </summary>
    private static void Complete(GameClient client, CastableBuffFields fields, Action send)
    {
        var delay = BuffCurve.CommonDelayTicks(fields);
        if (delay == 0)
        {
            send();
            return;
        }

        var info = client.ConnectionInfo;
        lock (info.CastLock)
        {
            info.SkillRecovery = new SkillRecovery(unchecked(ServerClock.Now + delay), info.CharacterHandle, send);
        }
    }

    private static void EndRecovery(GameClient client, uint now)
    {
        var info = client.ConnectionInfo;
        SkillRecovery recovery;
        lock (info.CastLock)
        {
            recovery = info.SkillRecovery;
            if (recovery is null || unchecked((int)(now - recovery.EndTick)) < 0) return;
            info.SkillRecovery = null;
        }

        if (info.CharacterHandle == recovery.Caster) recovery.Complete();
    }

    /// <summary>
    /// <c>ProcSkill</c> erases the item before the effect: a spell whose item left the bag meanwhile does nothing. The
    /// caster stays busy until the bag has answered.
    /// </summary>
    private async Task FirePaidAsync(GameClient client, PendingCast cast)
    {
        var paid = false;
        lock (_lock) _casting.Add(client);
        try
        {
            paid = await _costs.SpendAsync(client, cast.Cost.ItemCode, cast.Cost.Count);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "{clientTag} could not pay for spell {skillId}", client.ClientTag, cast.Request.SkillId);
        }
        finally
        {
            lock (_lock) _casting.Remove(client);
        }

        if (paid) Fire(client, cast.Paid());
        else SendSkill(client, cast.Request, cast.Fields.Kind, cast.TargetInstanceId, SkillPacketType.Cancel, 0, 0);
    }

    /// <summary>The creature's spell paid from its master's bag (<c>pInvenPlayer</c>): judged first, erased when it fires.</summary>
    private async Task CastPaidSummonAsync(GameClient master, GameActionPackets.SkillRequest request, ItemCost cost, Action<ResultCode> fail)
    {
        try
        {
            if (await _costs.CountAsync(master.ConnectionInfo.CharacterName, cost.ItemCode) < cost.Count)
            {
                fail(ResultCode.NotEnoughItem);
                return;
            }

            CastSummon(master, request, cost);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "{clientTag} creature spell {skillId} could not be judged", master.ClientTag, request.SkillId);
            fail(ResultCode.DBError);
        }
    }

    private async Task FirePaidSummonAsync(SummonCast cast, uint now)
    {
        var paid = false;
        try
        {
            paid = await _costs.SpendAsync(cast.Master, cast.Cast.Cost.ItemCode, cast.Cast.Cost.Count);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "{clientTag} could not pay for creature spell {skillId}", cast.Master.ClientTag,
                cast.Cast.Request.SkillId);
        }

        if (paid) FireSummonEffect(cast, now);
        else CancelSummonCast(cast.Master, cast.Actor.Handle, true);
    }
}
