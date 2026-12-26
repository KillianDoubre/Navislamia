using System;
using System.Collections.Generic;
using System.Linq;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Buffs;

namespace Navislamia.Game.Services;

public partial class SkillCastService
{
    public void ProcessBuffs(uint now)
    {
        PeriodicLoop.Step("buffs", () => ProcessPeriodicStates(now));
        ExpirePlayerBuffs(now);
        PeriodicLoop.Step("buffs", () => ExpireMonsterStates(now));
        GameClient[] clients; lock (_lock) clients = _clients.ToArray();
        PeriodicLoop.Each("buffs", clients, client => ProcessAuras(client, now));
    }

    /// <summary>What a player's creatures no longer carry, and the auras of both.</summary>
    private void ProcessAuras(GameClient client, uint now)
    {
        foreach (var summon in client.ConnectionInfo.Summons)
        {
            PulseSummonAuras(client, summon, now);
            var expired = new List<ActiveBuff>();
            lock (summon.BuffLock)
                for (var i = summon.ActiveBuffs.Count - 1; i >= 0; i--)
                {
                    var state = summon.ActiveBuffs[i];
                    if (state.EndTick == uint.MaxValue || unchecked((int)(state.EndTick - now)) > 0
                        || (now == state.EndTick && _stateCatalog.Periodic(state.StateId).Supported)) continue;
                    expired.Add(state); summon.ActiveBuffs.RemoveAt(i);
                }
            foreach (var state in expired) SendToSelfAndWatchers(client,
                GameSkillPackets.BuildStateRemoval(summon.Handle, state.StateHandle, (uint)state.StateId));
            if (expired.Count > 0) RefreshSupportStats(new SupportTarget(client, summon));
        }
        KeyValuePair<int, int>[] auras;
        lock (client.ConnectionInfo.BuffLock) auras = client.ConnectionInfo.ActiveAuras.ToArray();
        foreach (var (group, skillId) in auras)
        {
            if (!TryGetOwn(client.ConnectionInfo, skillId, out var fields)) continue;
            if (PayAura(client, fields, now))
            {
                PulseSupportAura(client, fields, now);
                continue;
            }

            RemoveAura(client, skillId, group);
            SendStatRefresh(client, client.ConnectionInfo);
        }
    }

    /// <summary>The skill as this player casts it: with the enhancement of the card bound to it.</summary>
    private bool TryGetOwn(ConnectionInfo info, int skillId, out CastableBuffFields fields)
    {
        if (!_catalog.TryGet(skillId, out fields)) return false;
        fields = SkillEnhancement.Apply(fields, info.BoundSkillCardEnhance(skillId));
        return true;
    }

    /// <summary>
    /// <c>StructSkill::ProcAura</c>: an aura takes its mana when it is lit and every five seconds after, and goes out when
    /// the caster can no longer pay.
    /// </summary>
    private bool PayAura(GameClient client, CastableBuffFields fields, uint now)
    {
        var info = client.ConnectionInfo;
        if (info.CharacterHp <= 0 || !IsAuraDue(info.BuffLock, info.AuraPaidAt, fields.SkillId, now)) return true;
        var cost = AuraToggle.Upkeep(fields, info.LearnedSkills.GetValueOrDefault(fields.SkillId, (byte)1));
        if (cost <= 0m) return true;
        if (!info.Vitals.TrySpendMp((int)Math.Ceiling(cost))) return false;
        client.SendVitalProperty(GameStatPackets.BuildProperty(info.CharacterHandle, "mp", info.CharacterMp));
        return true;
    }

    private static bool IsAuraDue(System.Threading.Lock gate, Dictionary<int, uint> paidAt, int skillId, uint now)
    {
        lock (gate)
        {
            if (paidAt.TryGetValue(skillId, out var at) && unchecked((int)(now - at)) < AuraToggle.RefreshTicks) return false;
            paidAt[skillId] = now;
            return true;
        }
    }

    private void PulseSupportAura(GameClient caster, CastableBuffFields fields, uint now)
    {
        if (caster.ConnectionInfo.CharacterHp <= 0) { RemoveAuraProjections(caster, fields.SkillId); return; }
        var level = caster.ConnectionInfo.LearnedSkills.TryGetValue(fields.SkillId, out var learned) ? learned : 1;
        var stateLevel = BuffCurve.StateLevel(fields, level);
        var targets = SelectSupportTargets(caster, caster.ConnectionInfo.CharacterHandle, fields, now)
            .Where(t => t.Summon is not null || !ReferenceEquals(t.Owner, caster)).ToArray();
        // Projected aura states carry no countdown timer (end_time = -1); leaving the party/radius removes them immediately.
        RemoveAuraProjections(caster, fields.SkillId, targets.Select(t => t.Handle).ToHashSet());
        foreach (var target in targets)
            ProjectAura(target, fields, stateLevel, caster.ConnectionInfo.CharacterHandle, now);
    }

    /// <summary>
    /// Puts the states of an aura on one target. They carry no countdown timer (<c>end_time = -1</c>): toggling off, death,
    /// dismissal or leaving the range takes them off.
    /// </summary>
    private void ProjectAura(SupportTarget target, CastableBuffFields fields, int stateLevel, uint source, uint now)
    {
        var changed = false;
        foreach (var stateId in AuraToggle.States(fields, target.Summon is not null))
        {
            var states = target.Summon?.ActiveBuffs ?? target.Owner.ConnectionInfo.ActiveBuffs;
            lock (target.Summon?.BuffLock ?? target.Owner.ConnectionInfo.BuffLock)
                if (states.Any(s => s.AuraProjection && s.SourceHandle == source && s.StateId == stateId
                    && s.SkillId == fields.SkillId && s.StateLevel == stateLevel)) continue;
            changed |= ApplySupportState(target, stateId, fields.SkillId, stateLevel, now, NeverExpires, source, projection: true);
        }

        if (changed) RefreshSupportStats(target);
    }

    private void RemoveAllAuraProjections(GameClient caster)
    {
        int[] skills; lock (caster.ConnectionInfo.BuffLock) skills = caster.ConnectionInfo.ActiveAuras.Values.ToArray();
        foreach (var skill in skills) RemoveAuraProjections(caster, skill);
    }

    private void RemoveAuraProjections(GameClient caster, int skill, HashSet<uint> keep = null)
    {
        foreach (var target in SupportUnits(caster))
        {
            if (keep?.Contains(target.Handle) == true) continue;
            var states = target.Summon?.ActiveBuffs ?? target.Owner.ConnectionInfo.ActiveBuffs;
            var expired = new List<ActiveBuff>();
            lock (target.Summon?.BuffLock ?? target.Owner.ConnectionInfo.BuffLock)
                for (var i = states.Count - 1; i >= 0; i--)
                    if (states[i].AuraProjection && states[i].SourceHandle == caster.ConnectionInfo.CharacterHandle
                        && states[i].SkillId == skill) { expired.Add(states[i]); states.RemoveAt(i); }
            foreach (var state in expired) SendToSelfAndWatchers(target.Owner,
                GameSkillPackets.BuildStateRemoval(target.Handle, state.StateHandle, (uint)state.StateId));
            if (expired.Count > 0) RefreshSupportStats(target);
        }
    }
}
