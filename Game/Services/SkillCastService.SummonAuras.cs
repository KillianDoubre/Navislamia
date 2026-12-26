using System;
using System.Collections.Generic;
using System.Linq;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Buffs;
using Navislamia.Game.Services.Casting;
using Navislamia.Game.Services.Creatures;

namespace Navislamia.Game.Services;

public partial class SkillCastService
{
    private bool ToggleSummonAura(SummonCast cast, uint now)
    {
        var actor = cast.Actor; var fields = cast.Cast.Fields;
        int previous;
        lock (actor.BuffLock) previous = actor.ActiveAuras.GetValueOrDefault(AuraToggle.Group(fields));
        if (previous != 0)
        {
            lock (actor.BuffLock) actor.ActiveAuras.Remove(AuraToggle.Group(fields));
            RemoveSummonAuraProjections(cast.Master, actor.Handle, previous);
            SendToSelfAndWatchers(cast.Master, GameSkillPackets.BuildAura(actor.Handle, (ushort)previous, false));
        }
        if (previous == fields.SkillId) return false;
        lock (actor.BuffLock)
        {
            actor.ActiveAuras[AuraToggle.Group(fields)] = fields.SkillId;
            actor.AuraPaidAt.Remove(fields.SkillId);
        }

        SendToSelfAndWatchers(cast.Master, GameSkillPackets.BuildAura(actor.Handle, (ushort)fields.SkillId, true));
        PulseSummonAura(cast, now);
        return true;
    }

    private void TurnOffSummonAuraBySkill(GameClient master, SummonPresence actor, int skillId)
    {
        int? group = null;
        lock (actor.BuffLock)
        {
            foreach (var pair in actor.ActiveAuras)
            {
                if (pair.Value == skillId && (group is null || pair.Key < group))
                {
                    group = pair.Key;
                }
            }

            if (group is { } matched)
            {
                actor.ActiveAuras.Remove(matched);
            }
        }

        if (group is null) return;
        RemoveSummonAuraProjections(master, actor.Handle, skillId);
        SendToSelfAndWatchers(master, GameSkillPackets.BuildAura(actor.Handle, (ushort)skillId, false));
    }

    private void PulseSummonAuras(GameClient master, SummonPresence actor, uint now)
    {
        int[] skills;
        lock (actor.BuffLock) skills = actor.ActiveAuras.Values.ToArray();
        if (actor.Hp <= 0 || master.ConnectionInfo.CharacterHp <= 0)
        {
            RemoveSummonAuraProjections(master, actor.Handle);
            return;
        }
        foreach (var skill in skills)
        {
            if (!_catalog.TryGet(skill, out var fields)) continue;
            CreatureCard card;
            lock (master.ConnectionInfo.SummonLock)
                card = master.ConnectionInfo.CreatureCards.Values.FirstOrDefault(c => c.SummonHandle == actor.Handle);
            var level = card?.Skills.GetValueOrDefault(skill) ?? 0;
            if (level == 0) continue;
            if (!PaySummonAura(master, actor, card, AuraToggle.Upkeep(fields, level), skill, now))
            {
                TurnOffSummonAuraBySkill(master, actor, skill);
                continue;
            }

            var request = new GameActionPackets.SkillRequest((ushort)skill, actor.Handle, actor.Handle,
                0, 0, 0, (sbyte)actor.Layer, level);
            PulseSummonAura(new SummonCast
            {
                Master = master,
                Actor = actor,
                Cast = new PendingCast(request, fields, level, -1, now, now)
            }, now);
        }
    }

    private void PulseSummonAura(SummonCast cast, uint now)
    {
        var f = cast.Cast.Fields;
        var stateLevel = BuffCurve.StateLevel(f, cast.Cast.SkillLevel);
        var targets = SummonSupportTargets(cast, now);
        RemoveSummonAuraProjections(cast.Master, cast.Actor.Handle, f.SkillId, targets.Select(t => t.Handle).ToHashSet());
        foreach (var target in targets) ProjectAura(target, f, stateLevel, cast.Actor.Handle, now);
    }

    /// <summary>The creature's half of <see cref="PayAura"/>.</summary>
    private bool PaySummonAura(GameClient master, SummonPresence actor, CreatureCard card, decimal cost, int skillId, uint now)
    {
        if (cost <= 0m || !IsAuraDue(actor.BuffLock, actor.AuraPaidAt, skillId, now)) return true;
        if (!actor.Vitals.TrySpendMp((int)Math.Ceiling(cost))) return false;
        SendSupportProperty(new SupportTarget(master, actor), "mp", actor.Mp);
        _creatures?.ShowSummonVitals(master, card);
        return true;
    }

    private void RemoveSummonAuraProjections(GameClient master, uint source, int? skill = null, HashSet<uint> keep = null)
    {
        foreach (var target in SupportUnits(master))
        {
            if (keep?.Contains(target.Handle) == true) continue;
            var states = target.Summon?.ActiveBuffs ?? target.Owner.ConnectionInfo.ActiveBuffs;
            var removed = new List<ActiveBuff>();
            lock (target.Summon?.BuffLock ?? target.Owner.ConnectionInfo.BuffLock)
                for (var i = states.Count - 1; i >= 0; i--)
                    if (states[i].AuraProjection && states[i].SourceHandle == source
                        && (!skill.HasValue || states[i].SkillId == skill.Value))
                    { removed.Add(states[i]); states.RemoveAt(i); }
            foreach (var state in removed) SendToSelfAndWatchers(target.Owner,
                GameSkillPackets.BuildStateRemoval(target.Handle, state.StateHandle, (uint)state.StateId));
            if (removed.Count > 0) RefreshSupportStats(target);
        }
    }

    public void ForgetSummonCaster(GameClient master, uint handle)
    {
        CancelSummonCast(master, handle, true);
        var actor = Array.Find(master.ConnectionInfo.Summons, s => s.Handle == handle);
        int[] auras = Array.Empty<int>();
        if (actor is not null)
            lock (actor.BuffLock) { auras = actor.ActiveAuras.Values.ToArray(); actor.ActiveAuras.Clear(); }
        foreach (var skill in auras) SendToSelfAndWatchers(master, GameSkillPackets.BuildAura(handle, (ushort)skill, false));
        RemoveSummonAuraProjections(master, handle);
    }
}
