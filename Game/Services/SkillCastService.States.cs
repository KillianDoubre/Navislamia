using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Buffs;
using Navislamia.Game.Services.Casting;

namespace Navislamia.Game.Services;

/// <summary>The states a cast, an item or a command puts on somebody, and what ends them.</summary>
public partial class SkillCastService
{
    /// <summary>
    /// Cancels one of the player's own states on the client's request. The notification is the same
    /// <c>TM_SC_STATE</c> removal the expiry tick already sends, and an aura is switched off as an aura:
    /// the toggle group is dropped and <c>TM_SC_AURA</c> goes out at <c>false</c>.
    /// </summary>
    /// <remarks>
    /// Refusals answer a <c>TS_SC_RESULT</c> tagged 408 and change nothing: no packet pairs with this
    /// request, and nothing establishes how the client 7.3 renders such a result.
    /// </remarks>
    public void RemoveState(GameClient client, GameActionPackets.RemoveStateRequest request)
    {
        const ushort requestId = (ushort)GamePackets.TM_CS_REQUEST_REMOVE_STATE;
        var info = client.ConnectionInfo;
        var handle = info.CharacterHandle;

        if (request.Target != 0 && request.Target != handle)
        {
            var summon = Array.Find(info.Summons, s => s.Handle == request.Target);
            if (summon is not null)
            {
                RemoveSummonState(client, summon, request.StateCode);
                return;
            }
        }

        ActiveBuff removed;
        int? toggleGroup;
        ResultCode error;

        // Resolve and mutate under one lock: the expiry tick walks the same list, and the index is only
        // valid while it is held.
        lock (info.BuffLock)
        {
            if (!StateRemoval.TryResolve(request.Target, handle, request.StateCode, info.ActiveBuffs,
                    info.ActiveAuras, _stateCatalog.IsEraseOnRequest(request.StateCode), out var plan,
                    out error))
            {
                removed = default;
                toggleGroup = null;
            }
            else
            {
                removed = plan.Buff;
                toggleGroup = plan.ToggleGroup;
                info.ActiveBuffs.RemoveAt(plan.Index);

                // One aura per group: cancelling an aura-based state must undo the toggle, not only the icon.
                if (toggleGroup is { } group)
                {
                    info.ActiveAuras.Remove(group);
                }
            }
        }

        if (error != ResultCode.Success)
        {
            _logger.Debug("{clientTag} could not cancel state {stateCode}: {error}", client.ClientTag,
                request.StateCode, error);
            client.SendResult(requestId, (ushort)error);
            return;
        }

        if (toggleGroup is not null)
        {
            RemoveAuraProjections(client, removed.SkillId);
            SendToSelfAndWatchers(client, GameSkillPackets.BuildAura(handle, (ushort)removed.SkillId, false));
        }

        if (removed.AuraProjection && removed.SourceHandle != 0 && removed.SkillId != 0)
        {
            var sourceSummon = Array.Find(info.Summons, s => s.Handle == removed.SourceHandle);
            if (sourceSummon is not null)
            {
                TurnOffSummonAuraBySkill(client, sourceSummon, removed.SkillId);
            }
        }

        SendToSelfAndWatchers(client, GameSkillPackets.BuildStateRemoval(handle, removed.StateHandle,
            (uint)removed.StateId));
        SendStatRefresh(client, info);
        client.SendResult(requestId, (ushort)ResultCode.Success);
        AfterPlayerStatesRemoved(client, new[] { removed });

        _logger.Debug("{clientTag} cancelled state {stateCode} through the state window", client.ClientTag,
            request.StateCode);
    }

    private void RemoveSummonState(GameClient client, SummonPresence summon, int stateCode)
    {
        const ushort requestId = (ushort)GamePackets.TM_CS_REQUEST_REMOVE_STATE;
        ActiveBuff removed;
        int? toggleGroup;
        ResultCode error;

        lock (summon.BuffLock)
        {
            if (!StateRemoval.TryResolve(summon.Handle, summon.Handle, stateCode, summon.ActiveBuffs,
                    summon.ActiveAuras, _stateCatalog.IsEraseOnRequest(stateCode), out var plan, out error))
            {
                removed = default;
                toggleGroup = null;
            }
            else
            {
                removed = plan.Buff;
                toggleGroup = plan.ToggleGroup;
                summon.ActiveBuffs.RemoveAt(plan.Index);
                if (toggleGroup is { } group)
                {
                    summon.ActiveAuras.Remove(group);
                }
            }
        }

        if (error != ResultCode.Success)
        {
            _logger.Debug("{clientTag} could not cancel summon state {stateCode}: {error}", client.ClientTag,
                stateCode, error);
            client.SendResult(requestId, (ushort)error);
            return;
        }

        if (toggleGroup is not null && removed.SkillId != 0)
        {
            RemoveSummonAuraProjections(client, summon.Handle, removed.SkillId);
            SendToSelfAndWatchers(client, GameSkillPackets.BuildAura(summon.Handle, (ushort)removed.SkillId, false));
        }

        SendToSelfAndWatchers(client, GameSkillPackets.BuildStateRemoval(summon.Handle, removed.StateHandle,
            (uint)removed.StateId));
        RefreshSupportStats(new SupportTarget(client, summon));
        client.SendResult(requestId, (ushort)ResultCode.Success);
    }

    public void ApplyState(GameClient client, int stateId, int stateLevel, uint durationTicks)
    {
        var now = ServerClock.Now;
        ApplyState(client, stateId, 0, stateLevel, now, unchecked(now + durationTicks));
        SendStatRefresh(client, client.ConnectionInfo);
    }

    public bool ApplyPermanentState(GameClient client, int stateId, int stateLevel)
    {
        if (!ApplyState(client, stateId, 0, stateLevel, ServerClock.Now, NeverExpires))
        {
            return false;
        }

        SendStatRefresh(client, client.ConnectionInfo);
        return true;
    }

    public bool RemoveState(GameClient client, int stateId)
    {
        var info = client.ConnectionInfo;
        ActiveBuff removed;
        lock (info.BuffLock)
        {
            var index = info.ActiveBuffs.FindIndex(buff => buff.StateId == stateId);
            if (index < 0)
            {
                return false;
            }

            removed = info.ActiveBuffs[index];
            info.ActiveBuffs.RemoveAt(index);
        }

        SendToSelfAndWatchers(client, GameSkillPackets.BuildStateRemoval(info.CharacterHandle, removed.StateHandle,
            (uint)removed.StateId));
        SendStatRefresh(client, info);
        AfterPlayerStatesRemoved(client, new[] { removed });
        return true;
    }

    /// <summary>
    /// <c>StructPlayer::onAfterRemoveState</c> for the one effect a removal triggers here:
    /// <c>EF_AUTO_RESURRECTION_AFTER_REMOVE_STATE</c> (3321). A dead player whose such state ends — 314085, put by the
    /// death trigger 314084 — comes back where it fell (<c>Resurrect(CRT_STATE, …, GetLastDecreasedEXP(), true)</c>):
    /// HP and MP from <see cref="ResurrectionRules.VitalsByAutoResurrection"/>, all the experience the death took.
    /// A living player is left alone (<c>Resurrect</c> refuses one who is not dead).
    /// </summary>
    private void AfterPlayerStatesRemoved(GameClient client, IEnumerable<ActiveBuff> removed)
    {
        foreach (var buff in removed)
        {
            var rule = _stateCatalog.GetRule(buff.StateId);
            if (rule.EffectType != (int)Navislamia.Game.DataAccess.Entities.Enums.EffectTrigger.AutoResurrectionAfterRemoveState)
            {
                continue;
            }

            var info = client.ConnectionInfo;
            if (info.CharacterHp > 0 || Interlocked.CompareExchange(ref info.ResurrectionInProgress, 1, 0) != 0)
            {
                continue;
            }

            try
            {
                var maxHp = _statService.Compute(info).Total.MaxHp;
                if (!info.Vitals.TryRevive(left => ResurrectionRules.VitalsByAutoResurrection(rule.Values, buff.StateLevel,
                        left, maxHp)))
                {
                    continue;
                }

                var (hp, mp) = (info.CharacterHp, info.CharacterMp);
                SettleStatesAfterResurrection(client, restore: true);
                client.SendVitalProperty(GameStatPackets.BuildProperty(info.CharacterHandle, "hp", hp));
                client.SendVitalProperty(GameStatPackets.BuildProperty(info.CharacterHandle, "mp", mp));
                var exp = _leveling?.RestoreDeathExperience(client, 1m) ?? 0;
                _logger.Debug("{clientTag} came back by state {stateId} with {hp} hp, {mp} mp and {exp} exp",
                    client.ClientTag, buff.StateId, hp, mp, exp);
            }
            finally
            {
                Volatile.Write(ref info.ResurrectionInProgress, 0);
            }
        }
    }

    public int RemoveStatesWithTimeFlag(GameClient client, Navislamia.Game.DataAccess.Entities.Enums.StateTimeType flag)
    {
        var info = client.ConnectionInfo;
        int[] matching;
        lock (info.BuffLock)
        {
            matching = info.ActiveBuffs
                .Where(buff => (_stateCatalog.GetRule(buff.StateId).TimeType & flag) != 0)
                .Select(buff => buff.StateId)
                .Distinct()
                .ToArray();
        }

        var removed = 0;
        foreach (var stateId in matching)
        {
            if (RemoveState(client, stateId)) removed++;
        }

        foreach (var summon in info.Summons)
        {
            removed += RemoveSummonStates(client, summon,
                buff => (_stateCatalog.GetRule(buff.StateId).TimeType & flag) != 0);
        }

        return removed;
    }

    /// <summary>
    /// The states half of <c>StructCreature::onDead</c>: <c>RemoveAllAura</c>, then <c>removeStateByDead</c> takes every
    /// <c>ERASE_ON_DEAD</c> state off. They are kept aside: the death triggers are read from them, and
    /// <see cref="SettleStatesAfterResurrection"/> may give them back.
    /// </summary>
    public void EraseStatesOnDeath(GameClient client)
    {
        var info = client.ConnectionInfo;
        KeyValuePair<int, int>[] auras;
        ActiveBuff[] lost;
        lock (info.BuffLock)
        {
            auras = info.ActiveAuras.ToArray();
            var auraSkills = info.ActiveAuras.Values.ToHashSet();
            lost = info.ActiveBuffs.Where(buff => buff.SkillId != 0 && auraSkills.Contains(buff.SkillId)
                || (_stateCatalog.GetRule(buff.StateId).TimeType & DataAccess.Entities.Enums.StateTimeType.EraseOnDead) != 0).ToArray();
            info.StatesLostAtDeath = lost;
            info.DiedAt = ServerClock.Now;
        }

        foreach (var (group, skillId) in auras) RemoveAura(client, skillId, group);
        foreach (var state in lost)
        {
            lock (info.BuffLock)
            {
                if (!info.ActiveBuffs.Remove(state)) continue;
            }

            SendToSelfAndWatchers(client,
                GameSkillPackets.BuildStateRemoval(info.CharacterHandle, state.StateHandle, (uint)state.StateId));
        }

        if (lost.Length > 0 || auras.Length > 0) SendStatRefresh(client, info);
    }

    public void EraseSummonStatesOnDeath(GameClient master, uint summonHandle)
    {
        var summon = Array.Find(master.ConnectionInfo.Summons, s => s.Handle == summonHandle);
        if (summon is not null)
        {
            RemoveSummonStates(master, summon,
                buff => (_stateCatalog.GetRule(buff.StateId).TimeType & DataAccess.Entities.Enums.StateTimeType.EraseOnDead) != 0);
        }
    }

    /// <summary>
    /// What <c>StructCreature::Resurrect</c> does to the states: the <c>ERASE_ON_RESURRECT</c> ones go, and the ones the
    /// death took come back with the time they had left when <paramref name="restore"/> is set (a resurrection potion, a
    /// resurrection of its own), or are lost for good. The official also gives the state of an aura back without its
    /// aura: nothing could turn it off, and another aura of its group could be added to it. It stays off here.
    /// </summary>
    public void SettleStatesAfterResurrection(GameClient client, bool restore)
    {
        var info = client.ConnectionInfo;
        ActiveBuff[] lost;
        int[] ended;
        uint diedAt;
        lock (info.BuffLock)
        {
            lost = info.StatesLostAtDeath;
            info.StatesLostAtDeath = Array.Empty<ActiveBuff>();
            diedAt = info.DiedAt;
            ended = info.ActiveBuffs.Select(buff => buff.StateId).Distinct()
                .Where(id => (_stateCatalog.GetRule(id).TimeType & DataAccess.Entities.Enums.StateTimeType.EraseOnResurrect) != 0).ToArray();
        }

        foreach (var stateId in ended) RemoveState(client, stateId);
        if (!restore) return;

        var now = ServerClock.Now;
        var restored = false;
        foreach (var state in lost)
        {
            var rule = _stateCatalog.GetRule(state.StateId);
            var left = unchecked((int)(state.EndTick - diedAt));
            if (state.EndTick == NeverExpires || state.AuraProjection || left <= 0 || rule.IsHarmful
                || (rule.TimeType & DataAccess.Entities.Enums.StateTimeType.EraseOnResurrect) != 0)
            {
                continue;
            }

            lock (info.BuffLock)
            {
                if (info.ActiveBuffs.Any(buff => buff.StateId == state.StateId)) continue;
            }

            restored |= ApplyState(client, state.StateId, state.SkillId, state.StateLevel, now,
                unchecked(now + (uint)left), state.SourceHandle);
        }

        if (restored) SendStatRefresh(client, info);
    }

    public void RemoveStatesForDeathmatchEnter(GameClient client)
    {
        var info = client.ConnectionInfo;
        int[] removed;
        lock (info.BuffLock)
        {
            removed = info.ActiveBuffs
                .Where(buff => !buff.AuraProjection
                    && !(buff.SkillId != 0 && info.ActiveAuras.ContainsValue(buff.SkillId))
                    && !Deathmatch.DeathmatchRules.IsKeptOnEnter(_stateCatalog.GetRule(buff.StateId).TimeType))
                .Select(buff => buff.StateId)
                .Distinct()
                .ToArray();
        }

        foreach (var stateId in removed)
        {
            RemoveState(client, stateId);
        }

        foreach (var summon in info.Summons)
        {
            RemoveSummonStates(client, summon,
                buff => !buff.AuraProjection
                    && !(buff.SkillId != 0 && summon.ActiveAuras.ContainsValue(buff.SkillId))
                    && !Deathmatch.DeathmatchRules.IsKeptOnEnter(_stateCatalog.GetRule(buff.StateId).TimeType));
        }
    }

    private int RemoveSummonStates(GameClient client, SummonPresence summon, Func<ActiveBuff, bool> predicate)
    {
        List<ActiveBuff> removed = null;
        lock (summon.BuffLock)
        {
            for (var i = summon.ActiveBuffs.Count - 1; i >= 0; i--)
            {
                if (!predicate(summon.ActiveBuffs[i])) continue;
                removed ??= new List<ActiveBuff>();
                removed.Add(summon.ActiveBuffs[i]);
                summon.ActiveBuffs.RemoveAt(i);
            }
        }

        if (removed is null) return 0;

        foreach (var state in removed)
        {
            SendToSelfAndWatchers(client,
                GameSkillPackets.BuildStateRemoval(summon.Handle, state.StateHandle, (uint)state.StateId));
        }

        RefreshSupportStats(new SupportTarget(client, summon));
        return removed.Count;
    }

    private void ApplyBuff(GameClient client, CastableBuffFields fields, int skillLevel, uint now)
    {
        var duration = BuffCurve.DurationTicks(fields, skillLevel);
        var stateLevel = BuffCurve.StateLevel(fields, skillLevel);
        ApplyState(client, fields.StateId, fields.SkillId, stateLevel, now, unchecked(now + duration));
    }

    private bool ToggleAura(GameClient client, CastableBuffFields fields, int skillLevel, uint now)
    {
        var info = client.ConnectionInfo;
        int activeSkillId;
        lock (info.BuffLock)
        {
            info.ActiveAuras.TryGetValue(AuraToggle.Group(fields), out activeSkillId);
        }

        var action = AuraToggle.Resolve(activeSkillId, fields.SkillId);
        if (action is AuraAction.TurnOff or AuraAction.Swap)
        {
            RemoveAura(client, activeSkillId, AuraToggle.Group(fields));
        }

        if (action == AuraAction.TurnOff)
        {
            return false;
        }

        var stateLevel = BuffCurve.StateLevel(fields, skillLevel);
        lock (info.BuffLock)
        {
            info.ActiveAuras[AuraToggle.Group(fields)] = fields.SkillId;
            info.AuraPaidAt.Remove(fields.SkillId);
        }

        SendToSelfAndWatchers(client, GameSkillPackets.BuildAura(info.CharacterHandle, (ushort)fields.SkillId,
            true));
        if (SelectSupportTargets(client, info.CharacterHandle, fields, now)
            .Any(t => t.Summon is null && ReferenceEquals(t.Owner, client)))
        {
            foreach (var stateId in AuraToggle.States(fields, false))
                ApplyState(client, stateId, fields.SkillId, stateLevel, now, NeverExpires);
        }

        PulseSupportAura(client, fields, now);
        return true;
    }

    public void TurnOffAurasOf(GameClient client, IReadOnlyCollection<int> skillIds)
    {
        // RemoveSkill cancels the skill in use before the list changes.
        CancelCast(client);
        KeyValuePair<int, int>[] auras;
        lock (client.ConnectionInfo.BuffLock)
        {
            auras = client.ConnectionInfo.ActiveAuras.Where(aura => skillIds.Contains(aura.Value)).ToArray();
        }

        foreach (var (group, skillId) in auras)
        {
            RemoveAura(client, skillId, group);
        }
    }

    private void RemoveAura(GameClient client, int skillId, int toggleGroup)
    {
        RemoveAuraProjections(client, skillId);
        var info = client.ConnectionInfo;
        ActiveBuff[] states;

        lock (info.BuffLock)
        {
            info.ActiveAuras.Remove(toggleGroup);
            info.AuraPaidAt.Remove(skillId);
            states = info.ActiveBuffs.Where(buff => buff.SkillId == skillId).ToArray();
            info.ActiveBuffs.RemoveAll(buff => buff.SkillId == skillId);
        }

        SendToSelfAndWatchers(client, GameSkillPackets.BuildAura(info.CharacterHandle, (ushort)skillId, false));
        foreach (var state in states)
        {
            SendToSelfAndWatchers(client, GameSkillPackets.BuildStateRemoval(info.CharacterHandle,
                state.StateHandle, (uint)state.StateId));
        }
    }

    /// <summary>
    /// Puts a state on the player under the official stacking rule (<see cref="StateStacking"/>, result 9
    /// on a refusal): the states it displaces are taken off on the wire, the same state is refreshed in place,
    /// and a stun-like state breaks the cast in progress (<see cref="CastRules.InterruptsCasting"/>).
    /// </summary>
    private bool ApplyState(GameClient client, int stateId, int skillId, int stateLevel, uint now,
        uint endTick, uint sourceHandle = 0, bool projection = false, StatePulse suppliedPulse = null, int value = 0,
        string text = null)
    {
        var info = client.ConnectionInfo;
        var rule = _stateCatalog.GetRule(stateId);
        if (Deathmatch.DeathmatchRules.IsStateBlockedInDeathmatch(rule.TimeType) && _deathmatch?.IsInDeathmatch(client) == true)
        {
            return false;
        }

        if (IsOutOfPlace(info, rule, asked: true) || Resists(new SupportTarget(client), stateId))
        {
            return false;
        }

        var pulse = suppliedPulse ?? NewStatePulse(stateId, now, sourceHandle, client);
        ushort stateHandle;
        int level;
        var displaced = new List<ActiveBuff>();
        lock (info.BuffLock)
        {
            var decision = StateStacking.Decide(info.ActiveBuffs, stateId, rule, stateLevel, endTick,
                _stateCatalog.GetRule, force: endTick == NeverExpires);
            if (decision.Refused)
            {
                return false;
            }

            level = decision.Level;
            stateHandle = decision.RefreshIndex >= 0
                ? info.ActiveBuffs[decision.RefreshIndex].StateHandle
                : ++info.NextStateHandle;

            var indices = new List<int>(decision.Removed);
            if (decision.RefreshIndex >= 0)
            {
                indices.Add(decision.RefreshIndex);
            }

            indices.Sort();
            for (var i = indices.Count - 1; i >= 0; i--)
            {
                if (indices[i] != decision.RefreshIndex)
                {
                    displaced.Add(info.ActiveBuffs[indices[i]]);
                }

                info.ActiveBuffs.RemoveAt(indices[i]);
            }

            info.ActiveBuffs.Add(new ActiveBuff(stateHandle, stateId, skillId, level, now, endTick, sourceHandle, projection, pulse,
                value, text));
        }

        foreach (var state in displaced)
        {
            SendToSelfAndWatchers(client, GameSkillPackets.BuildStateRemoval(info.CharacterHandle, state.StateHandle,
                (uint)state.StateId));
        }

        // An aura has no deadline: the wire wants -1, which is what uint.MaxValue writes.
        SendToSelfAndWatchers(client, GameSkillPackets.BuildState(info.CharacterHandle, stateHandle,
            (uint)stateId, (ushort)level, endTick, now, value, text));

        if (CastRules.InterruptsCasting(stateId, rule.EffectType, rule.Values))
        {
            CancelCast(client);
            // Whoever put it there also throws a rider off its mount, or finds a sitting player off guard.
            if (stateId != Creatures.SummonFall.StateId && sourceHandle != 0 && sourceHandle != info.CharacterHandle
                && KnockOff(client) && ApplyState(client, CarelessnessState, 0, 1, now, unchecked(now + CarelessnessTicks), sourceHandle))
            {
                SendStatRefresh(client, info);
            }
        }

        return true;
    }

    /// <summary>
    /// <c>onStandUp</c> and the start of a duel: the states a standing player or a duellist may neither get nor keep. The
    /// tick takes them off, whatever made the player stand.
    /// </summary>
    private static bool IsOutOfPlace(ConnectionInfo info, StateRule rule, bool asked = false)
    {
        const DataAccess.Entities.Enums.StateTimeType duel = DataAccess.Entities.Enums.StateTimeType.EraseOnCompeteStart;
        const DataAccess.Entities.Enums.StateTimeType refused = DataAccess.Entities.Enums.StateTimeType.NotActableInCompete;
        return (!info.IsSitting && (rule.TimeType & DataAccess.Entities.Enums.StateTimeType.EraseOnStandUp) != 0)
            || (info.IsCompeting && (rule.TimeType & (asked ? refused : duel)) != 0);
    }

    private void ExpirePlayerBuffs(uint now)
    {
        GameClient[] clients;
        lock (_lock)
        {
            if (_clients.Count == 0)
            {
                return;
            }

            clients = _clients.ToArray();
        }

        PeriodicLoop.Each("buffs", clients, client => ExpirePlayerBuffs(client, now));
    }

    private void ExpirePlayerBuffs(GameClient client, uint now)
    {
        var info = client.ConnectionInfo;
        RunFrightened(client, now);
        List<ActiveBuff> expired = null;

        lock (info.BuffLock)
        {
            for (var i = info.ActiveBuffs.Count - 1; i >= 0; i--)
            {
                var buff = info.ActiveBuffs[i];
                if (!IsOutOfPlace(info, _stateCatalog.GetRule(buff.StateId))
                    && (buff.EndTick == NeverExpires || unchecked((int)(now - buff.EndTick)) < 0
                        || (now == buff.EndTick && _stateCatalog.Periodic(buff.StateId).Supported)))
                {
                    continue;
                }

                expired ??= new List<ActiveBuff>();
                expired.Add(buff);
                info.ActiveBuffs.RemoveAt(i);
            }
        }

        if (expired is null)
        {
            return;
        }

        foreach (var buff in expired)
        {
            SendToSelfAndWatchers(client, GameSkillPackets.BuildStateRemoval(info.CharacterHandle,
                buff.StateHandle, (uint)buff.StateId));
        }

        SendStatRefresh(client, info);
        AfterPlayerStatesRemoved(client, expired);
    }

    internal void ExpireMonsterStates(uint now)
    {
        var expired = _monsterState.RemoveExpiredStates(now, id => _stateCatalog.Periodic(id).Supported);
        if (expired.Count == 0)
        {
            return;
        }

        GameClient[] clients;
        lock (_lock)
        {
            clients = _clients.ToArray();
        }

        foreach (var (instanceId, state) in expired)
        {
            foreach (var client in clients)
            {
                var handle = client.ConnectionInfo.GetMonsterHandle(instanceId);
                if (handle != 0)
                {
                    // To this client alone: the handle is theirs, and every other client gets a frame of its own.
                    client.Connection.Send(GameSkillPackets.BuildStateRemoval(handle, state.StateHandle, (uint)state.StateId));
                }
            }
        }
    }
}
