using System;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Buffs;
using Navislamia.Game.Services.Casting;
using Navislamia.Game.Services.Stats;

namespace Navislamia.Game.Services;

/// <summary>Whether a cast may start: the caster, its costs and its target.</summary>
public partial class SkillCastService
{
    private bool TryValidate(GameClient client, GameActionPackets.SkillRequest request, uint now,
        out CastableBuffFields fields, out long targetInstanceId, out byte skillLevel, out ResultCode error,
        ItemCast item = null, ItemCost cost = null)
    {
        var info = client.ConnectionInfo;
        fields = default;
        targetInstanceId = -1;
        skillLevel = 0;

        if (request.Caster != info.CharacterHandle || request.Caster == 0)
        {
            error = ResultCode.NotOwn;
            return false;
        }

        // IsSkillCastable / IsMagicCastable: nothing is cast from a ride item's mount (onCastSkill, NOT_ACTABLE).
        if (info.CharacterHp <= 0 || Creatures.SummonFall.IsActive(info, now) || Riding.ItemRiding.IsRiding(info))
        {
            error = ResultCode.NotActable;
            return false;
        }

        var casterStates = ActiveStatesOf(info);
        if (Combat.StateCombatModifiers.IsInterrupted(casterStates, request.SkillId))
        {
            error = ResultCode.NotActable;
            return false;
        }

        if (!_catalog.TryGet(request.SkillId, out fields))
        {
            error = ResultCode.AccessDenied;
            return false;
        }

        if (Blocks(info, fields.IsSpellAct ? Combat.ActionBlock.Magic : Combat.ActionBlock.Skill))
        {
            error = ResultCode.NotActable;
            return false;
        }

        if (item is null)
        {
            fields = SkillEnchantCatalog.Apply(SkillEnhancement.Apply(fields, info.BoundSkillCardEnhance(fields.SkillId)),
                info.LearnedSkills);
            var cdDelta = PassiveModifiers.CooldownDeltaSeconds(info.RulePassives);
            if (cdDelta != 0m && fields.DelayCooltime > 0m)
            {
                fields = fields with { DelayCooltime = Math.Max(0m, fields.DelayCooltime + cdDelta) };
            }
        }

        if (fields.StateId > 0 && _deathmatch?.IsInDeathmatch(client) == true
            && Deathmatch.DeathmatchRules.IsStateBlockedInDeathmatch(_stateCatalog.GetRule(fields.StateId).TimeType))
        {
            error = ResultCode.NotActableInDeathmatch;
            return false;
        }

        // A return spell is never learned: only an item casts it (onItemUseEffect), at the item's level; a 400 asking
        // for one is refused like any skill not learned.
        if (fields.Kind == SkillCastKind.Return)
        {
            if (item is null)
            {
                error = ResultCode.AccessDenied;
                return false;
            }

            skillLevel = item.SkillLevel;
        }
        // A prop's activate skill is never learned: the client casts it because the prop advertises
        // it, so the learned list is the wrong gate and the prop itself is the authorisation.
        else if (fields.Kind == SkillCastKind.InstanceGame)
        {
            // Instance-game warp/exit spells (64816/64817 Deathmatch, 64818 HuntaHolic, 64827 exit).
            skillLevel = 1;
            error = CheckInstanceGameSkill(client, request.SkillId);
            if (error != ResultCode.Success)
            {
                return false;
            }
        }
        else if (fields.Kind is SkillCastKind.ActivateProp or SkillCastKind.PropHeal)
        {
            skillLevel = 1;

            if (!TryValidateProp(info, request, fields.Kind, out targetInstanceId, out error))
            {
                return false;
            }
            if (_dungeons is not null && TryGetPropTemplate(targetInstanceId, out var prop)
                && Dungeons.DungeonService.Handles(prop.Action.Kind))
            {
                error = _dungeons.Check(client, prop.Action);
                if (error != ResultCode.Success) return false;
            }
        }
        else
        {
            // An item's spell is cast at the item's level, learned or not (onItemUseEffect: CastSkill( var1, var2 )).
            if (item is not null)
            {
                skillLevel = item.SkillLevel;
            }
            else if (fields.Kind == SkillCastKind.StateByItem && cost is null)
            {
                // Its price is judged on the bag first (CastPaidAsync): a cast that did not go through it is refused.
                error = ResultCode.AccessDenied;
                return false;
            }
            else if ((skillLevel = Belt.BeltRules.EffectiveSkillLevel(info, request.SkillId)) == 0)
            {
                error = ResultCode.AccessDenied;
                return false;
            }

            // onSkill: the asked level when it lies in 1..learned, the learned one otherwise.
            if (item is null && request.SkillLevel >= 1 && request.SkillLevel < skillLevel)
            {
                skillLevel = request.SkillLevel;
            }

            if (item is null)
            {
                var bonusLevel = Combat.StateCombatModifiers.AddedSkillLevel(casterStates, request.SkillId);
                if (bonusLevel > 0)
                {
                    skillLevel = (byte)Math.Clamp(skillLevel + bonusLevel, 1, byte.MaxValue);
                }
            }

            if (SkillCastRangeRules.AppliesTo(fields.EffectType) && request.Layer != info.Layer)
            { error = ResultCode.InvalidArgument; return false; }

            if (fields.Kind is SkillCastKind.PhysicalAttack or SkillCastKind.MagicAttack
                && SkillAreaRules.IsArea(fields.EffectType) && fields.RequiredTarget is 0 or 2)
            {
                if (!float.IsFinite(request.X) || !float.IsFinite(request.Y) || !float.IsFinite(request.Z)
                    || request.Layer != info.Layer)
                { error = ResultCode.InvalidArgument; return false; }
                if (fields.RequiredTarget == 2)
                {
                    var p = SkillCastRangeRules.PlayerPosition(info, now);
                    if (!SkillCastRangeRules.GroundInRange(fields.CastRange, _statService.Compute(info).Total.AttackRange,
                        CombatRange.Distance(p.X, p.Y, request.X, request.Y)))
                    { error = ResultCode.TooFar; return false; }
                }
            }
            else if (fields.Kind is SkillCastKind.Summon or SkillCastKind.Unsummon)
            {
                // The target of 4001/4002 is the creature card (PrepareSummon), not a creature.
                targetInstanceId = request.Target;
                error = fields.Kind == SkillCastKind.Summon && CannotCall(info) ? ResultCode.NotActable
                    : _creatures?.CheckSummon(info, request.Target, fields.Kind == SkillCastKind.Summon)
                      ?? ResultCode.NotActable;
                if (error != ResultCode.Success)
                {
                    return false;
                }
            }
            else if (IsSupport(fields))
            {
                if (!ValidateSupport(client, request, fields, now, out error)) return false;
            }
            else if (!TryValidateTarget(client, request, fields, out targetInstanceId, out error))
            {
                return false;
            }

            if (SkillCastRangeRules.AppliesTo(fields.EffectType) && targetInstanceId >= 0)
            {
                if (!_monsterState.TryGetInstance(targetInstanceId, out var target) || target.Layer != info.Layer)
                { error = ResultCode.NotActable; return false; }
                var p = SkillCastRangeRules.PlayerPosition(info, now);
                var q = _monsterState.GetPosition(targetInstanceId);
                if (!SkillCastRangeRules.InRange(fields.CastRange, _statService.Compute(info).Total.AttackRange,
                    CombatRange.Distance(p.X, p.Y, q.X, q.Y), CombatRange.PlayerUnitSize,
                    CombatRange.UnitSize(target.Size, target.Scale), _monsterState.IsMoving(targetInstanceId)))
                { error = ResultCode.TooFar; return false; }
            }

            error = CheckEffect(new EffectSource(client), fields, skillLevel, TargetOf(targetInstanceId), now);
            if (error != ResultCode.Success) return false;

            // StructSkill's taming checks, in their order and with their own codes (NOT_TAMABLE 90,
            // TARGET_ALREADY_BEING_TAMED 91, NOT_ENOUGH_TARGET_HP 92, NOT_ENOUGH_SUMMON_CARD 93, ALREADY_TAMING 70).
            if (fields.Kind == SkillCastKind.Taming)
            {
                error = _creatures?.CheckTaming(info, targetInstanceId) ?? ResultCode.NotActable;
                if (error != ResultCode.Success)
                {
                    return false;
                }
            }
        }

        uint readyAt;
        bool cooling;
        lock (info.CastLock) cooling = info.SkillCooldowns.TryGetValue(request.SkillId, out readyAt);
        if (item is null && cooling && unchecked((int)(now - readyAt)) < 0)
        {
            error = ResultCode.CoolTime;
            return false;
        }

        if (item is null && fields.Kind is not (SkillCastKind.ActivateProp or SkillCastKind.PropHeal or SkillCastKind.InstanceGame)
            && (error = CheckNeeds(info, fields, skillLevel)) != ResultCode.Success)
        {
            return false;
        }

        if (info.CharacterMp < EffectiveMpCost(info, fields, skillLevel))
        {
            error = ResultCode.NotEnoughMP;
            return false;
        }

        if (info.Energy.Count < EnergyCost(fields, skillLevel))
        { error = ResultCode.NotEnoughEnergy; return false; }
        error = ResultCode.Success;
        return true;
    }

    private int EffectiveMpCost(ConnectionInfo info, CastableBuffFields fields, int skillLevel)
    {
        // Switching an aura off costs nothing.
        if (fields.Kind == SkillCastKind.Aura && IsAuraOn(info, fields)) return 0;
        var baseCost = BoostedCost(MpCost(fields, skillLevel, info.CharacterMp), BoostOf(ActiveStatesOf(info), fields));
        return info.RulePassives.Count == 0 ? baseCost : PassiveModifiers.CostOf(info.RulePassives, fields.SkillId).Mp(baseCost);
    }

    /// <summary><c>EF_MP_COST_INC</c>: the caster's states make its spells dearer, or cheaper but never paid back.</summary>
    private static int BoostedCost(int cost, Combat.SkillBoost boost) =>
        boost.ManaCost == 1f ? cost : (int)Math.Clamp(cost * (double)boost.ManaCost, 0d, int.MaxValue);

    private static int EnergyCost(CastableBuffFields f, int level) => (int)Math.Clamp(f.CostEnergy + f.CostEnergyPerSkl * level, 0m, int.MaxValue);

    /// <summary>
    /// Resolves the cast target for every kind but a prop: a visible, living monster for the kinds
    /// that need one, and the caster for the rest.
    /// </summary>
    private bool TryValidateTarget(GameClient client, GameActionPackets.SkillRequest request,
        CastableBuffFields fields, out long targetInstanceId, out ResultCode error)
    {
        var info = client.ConnectionInfo;
        var kind = fields.Kind;
        targetInstanceId = -1;

        if (kind == SkillCastKind.Resurrection)
        {
            if (fields.UseOnCharacter && TryResolveDeadPlayer(info, request.Target, out targetInstanceId, out error))
            {
                return true;
            }
            if (fields.UseOnSummon && TryResolveDeadSummon(info, request.Target, out _))
            {
                targetInstanceId = -1;
                error = ResultCode.Success;
                return true;
            }
            return TryResolveDeadPlayer(info, request.Target, out targetInstanceId, out error);
        }

        // A friend: the dispels but 402, and the oblivion of 904.
        if (kind == SkillCastKind.RemoveBadState && fields.EffectType != BuffCatalog.RemoveGoodStateEffect
            || kind == SkillCastKind.Hate && fields.EffectType is 901 or 903 or 904)
        {
            if (kind == SkillCastKind.Hate && fields.EffectType == 901 && request.Target != 0
                && info.TryResolveMonster(request.Target, out var taunted) && _monsterState.IsAlive(taunted))
            {
                targetInstanceId = taunted;
                error = ResultCode.Success;
                return true;
            }

            return ValidateSupport(client, request, fields, ServerClock.Now, out error);
        }

        if (kind == SkillCastKind.RemoveBadState)
        {
            if (fields.EffectType == BuffCatalog.RemoveGoodStateEffect)
            {
                if (info.TryResolveMonster(request.Target, out targetInstanceId))
                {
                    if (!_monsterState.IsAlive(targetInstanceId)) { error = ResultCode.NotActable; return false; }
                    error = ResultCode.Success; return true;
                }
                if (TryHostilePlayer(client, request.Target, fields, out var hostile, out error))
                {
                    targetInstanceId = PlayerTargetId(hostile.ConnectionInfo.CharacterHandle);
                    return true;
                }
                return false;
            }
        }

        if (kind is SkillCastKind.Trap or SkillCastKind.UnsummonWithState or SkillCastKind.CreateItem or SkillCastKind.Lotto)
        {
            error = ResultCode.Success;
            return true;
        }

        if (kind == SkillCastKind.Corpse)
        {
            if (!info.TryResolveMonster(request.Target, out targetInstanceId))
            {
                error = ResultCode.NotExist;
                return false;
            }

            error = _monsterState.IsAlive(targetInstanceId) ? ResultCode.NotActable : ResultCode.Success;
            return error == ResultCode.Success;
        }

        if (IsAreaDebuff(fields) && fields.RequiredTarget is 0 or 2)
        {
            if (request.Target != 0 && info.TryResolveMonster(request.Target, out var areaMonster) && _monsterState.IsAlive(areaMonster))
            {
                targetInstanceId = areaMonster;
            }
            error = ResultCode.Success;
            return true;
        }

        if (TargetsAMonster(kind) && !(kind == SkillCastKind.StateByItem && !fields.IsHarmful))
        {
            if (!info.TryResolveMonster(request.Target, out targetInstanceId))
            {
                if (kind is SkillCastKind.PhysicalAttack or SkillCastKind.MagicAttack or SkillCastKind.Debuff
                    or SkillCastKind.CastingCancel or SkillCastKind.StateByItem)
                {
                    if (!TryHostilePlayer(client, request.Target, fields, out var player, out error)) return false;
                    targetInstanceId = PlayerTargetId(player.ConnectionInfo.CharacterHandle);
                    return true;
                }
                error = ResultCode.NotExist;
                return false;
            }

            if (!_monsterState.IsAlive(targetInstanceId)
                || fields.IsHarmful && _combatService.IsUntouchable(new Combat.CombatActor(client, MonsterId: targetInstanceId)))
            {
                error = ResultCode.NotActable;
                return false;
            }
        }
        else if (request.Target != 0 && request.Target != info.CharacterHandle)
        {
            // Summons and other players are not modelled; everything else lands on the caster.
            error = ResultCode.NotExist;
            return false;
        }

        error = ResultCode.Success;
        return true;
    }

    /// <summary>
    /// The target of a resurrection: another player, dead, whom the caster sees. A living target is
    /// <c>NotActable</c>, an unknown or unseen one <c>NotExist</c>.
    /// </summary>
    private bool TryResolveDeadPlayer(ConnectionInfo info, uint handle, out long targetInstanceId,
        out ResultCode error)
    {
        targetInstanceId = -1;
        bool seen;
        lock (info.PlayerVisibilityLock)
        {
            seen = info.SpawnedPlayers.ContainsKey(handle);
        }

        if (handle == 0 || handle == info.CharacterHandle || !seen || _players is null
            || !_players.Registry.TryResolve(handle, out var target))
        {
            error = ResultCode.NotExist;
            return false;
        }

        if (target.ConnectionInfo.CharacterHp > 0)
        {
            error = ResultCode.NotActable;
            return false;
        }

        targetInstanceId = handle;
        error = ResultCode.Success;
        return true;
    }

    public ResultCode CheckItemSkillTarget(GameClient client, int skillId, uint targetHandle)
    {
        if (_catalog.TryGet(skillId, out var support) && IsSupport(support))
        {
            var request = new GameActionPackets.SkillRequest((ushort)skillId, client.ConnectionInfo.CharacterHandle,
                targetHandle, 0, 0, 0, unchecked((sbyte)client.ConnectionInfo.Layer), 1);
            return ValidateSupport(client, request, support, ServerClock.Now, out var refusal)
                ? ResultCode.Success : refusal;
        }
        if (!_catalog.TryGet(skillId, out var fields) || fields.Kind != SkillCastKind.Resurrection)
        {
            return ResultCode.Success;
        }

        if (fields.UseOnCharacter && TryResolveDeadPlayer(client.ConnectionInfo, targetHandle, out _, out var error))
        {
            return ResultCode.Success;
        }

        // The creature's scroll (6013): a dead summon of the player's.
        if (fields.UseOnSummon && TryResolveDeadSummon(client.ConnectionInfo, targetHandle, out _))
        {
            return ResultCode.Success;
        }

        return TryResolveDeadPlayer(client.ConnectionInfo, targetHandle, out _, out error) ? ResultCode.NotActable : error;
    }

    /// <summary>
    /// The kinds whose target is a monster rather than the caster. Taming is one of them since step 0 of
    /// the socle: the creature spell 4003 is cast at a monster, so an unresolvable handle must answer
    /// <c>NotExist</c> rather than land on the caster.
    /// </summary>
    private static bool TargetsAMonster(SkillCastKind kind)
    {
        return kind is SkillCastKind.Debuff or SkillCastKind.PhysicalAttack or SkillCastKind.MagicAttack
            or SkillCastKind.Taming or SkillCastKind.CastingCancel or SkillCastKind.StateByItem or SkillCastKind.Hate;
    }

    /// <summary>The area and multi-hit damage families, which <see cref="CastDamageSequence"/> resolves.</summary>
    private static bool IsDamageSequence(CastableBuffFields fields) =>
        fields.Kind is SkillCastKind.PhysicalAttack or SkillCastKind.MagicAttack
        && fields.EffectType is not (0 or 125 or 231 or 30001 or 30003);
}
