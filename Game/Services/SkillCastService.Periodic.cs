using System;
using System.Collections.Generic;
using System.Linq;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Buffs;
using Navislamia.Game.Services.Stats;

namespace Navislamia.Game.Services;

public partial class SkillCastService
{
    private readonly System.Threading.Lock _periodicGate = new();

    private SupportTarget StateCaster(GameClient owner, uint handle) => handle == 0
        ? new SupportTarget(owner) : SupportUnits(owner).FirstOrDefault(t => t.Handle == handle);

    private StatePulse NewStatePulse(int stateId, uint now, uint source, GameClient owner)
    {
        var rule = _stateCatalog.Periodic(stateId);
        if (!rule.Supported) return null;
        var caster = StateCaster(owner, source);
        var stats = caster?.Summon?.Stats ?? (caster is null ? null : _statService.Compute(caster.Owner.ConnectionInfo).Total);
        return new StatePulse(now, rule.SnapshotDamage(stats));
    }

    public void ApplyMonsterState(GameClient client, int stateId, int stateLevel, uint durationTicks, long monsterId)
    {
        var now = ServerClock.Now;
        var pulse = new StatePulse(now, _stateCatalog.Periodic(stateId).SnapshotDamage(_combatService.GetMonsterStats(monsterId)))
        { MonsterId = monsterId, MonsterLife = _monsterState.LifeVersion(monsterId) };
        if (ApplyState(client, stateId, 0, stateLevel, now, unchecked(now + durationTicks),
                client.ConnectionInfo.GetMonsterHandle(monsterId), suppliedPulse: pulse))
        {
            SendStatRefresh(client, client.ConnectionInfo);
        }
    }

    /// <summary>Called before expiry: the last fire may be at end_time. A late scheduler processes one fire per update.</summary>
    public void ProcessPeriodicStates(uint now)
    {
        lock (_periodicGate)
        {
            GameClient[] clients; lock (_lock) clients = _clients.ToArray();
            PeriodicLoop.Each("casts", clients, client =>
            {
                if (client.ConnectionInfo.CharacterHandle == 0) return;
                var retention = EnergyRetention(client.ConnectionInfo, now);
                if (client.ConnectionInfo.Energy.Expire(now, () => retention > 0 && _random.Next(100) < retention)) EnergyCounter.Publish(client);
                ProcessUnitStates(new SupportTarget(client), now);
                foreach (var summon in client.ConnectionInfo.Summons) ProcessUnitStates(new SupportTarget(client, summon), now);
            });
            PeriodicLoop.Each("casts", _monsterState.StatefulInstances(), id => ProcessMonsterStates(id, clients, now));
        }
    }

    private int EnergyRetention(ConnectionInfo info, uint now)
    {
        decimal total = 0;
        lock (info.BuffLock)
            foreach (var state in info.ActiveBuffs)
            {
                if (state.EndTick != NeverExpires && unchecked((int)(now - state.EndTick)) > 0) continue;
                var rule = _stateCatalog.GetRule(state.StateId);
                if (rule.EffectType == 3301 && rule.Values is { Length: >= 2 } values)
                    total += values[0] + values[1] * state.StateLevel;
            }
        return (int)Math.Clamp(total, 0m, 100m);
    }

    private bool Due(ActiveBuff state, PeriodicStateRule rule, uint now, out uint fire, out bool final)
    {
        fire = unchecked((state.Pulse?.LastFire ?? state.StartTick) + rule.Interval);
        final = state.EndTick != NeverExpires && unchecked((int)(fire + rule.Interval - state.EndTick)) > 0;
        return rule.Supported && (state.Pulse?.LastUpdateTick is not { } update || unchecked((int)(now - update)) > 100)
            && unchecked((int)(now - fire)) > 0
            && (state.EndTick == NeverExpires || unchecked((int)(fire - state.EndTick)) <= 0);
    }

    private void ProcessUnitStates(SupportTarget target, uint now)
    {
        var list = target.Summon?.ActiveBuffs ?? target.Owner.ConnectionInfo.ActiveBuffs;
        var gate = target.Summon?.BuffLock ?? target.Owner.ConnectionInfo.BuffLock;
        ActiveBuff[] states; lock (gate) states = list.ToArray();
        foreach (var original in states)
        {
            if (target.Hp <= 0) break;
            var state = original;
            var stateRule = _stateCatalog.GetRule(state.StateId);
            switch (stateRule.EffectType)
            {
                case Combat.StateCombatModifiers.RegionState:
                    SpreadRegionState(target, state, stateRule, now);
                    continue;
                case Combat.StateCombatModifiers.RemoveGoodState:
                    DispelGoodStates(target, state, stateRule, now);
                    continue;
            }

            if (state.StateId == Combat.StateCombatModifiers.LightningCongestion)
            {
                PayLightningCongestion(target, state, stateRule, now);
                continue;
            }

            var rule = _stateCatalog.Periodic(state.StateId);
            if (!Due(state, rule, now, out var fire, out var final)) continue;
            var caster = StateCaster(target.Owner, state.SourceHandle);
            var monster = state.Pulse?.MonsterId ?? -1;
            if (rule.Damage && (monster >= 0 ? !_monsterState.TryGetInstance(monster, out _)
                || (state.Pulse.MonsterLife >= 0 && state.Pulse.MonsterLife != _monsterState.LifeVersion(monster)) : caster is null))
            {
                lock (gate) list.Remove(state);
                SendToSelfAndWatchers(target.Owner, GameSkillPackets.BuildStateRemoval(target.Handle, state.StateHandle, (uint)state.StateId));
                RefreshSupportStats(target);
                continue;
            }
            var newPulse = state.Pulse ?? NewStatePulse(state.StateId, state.StartTick, state.SourceHandle, target.Owner);
            lock (gate)
            {
                var index = list.IndexOf(state); if (index < 0) continue;
                if (state.Pulse is null)
                { state = state with { Pulse = newPulse }; list[index] = state; }
                state.Pulse.LastFire = fire; state.Pulse.LastUpdateTick = now;
            }
            var stats = target.Summon?.Stats ?? _statService.Compute(target.Owner.ConnectionInfo).Total;
            var maxHp = SupportAmount(stats.MaxHp); var maxMp = SupportAmount(stats.MaxMp);
            var (hp, mp) = rule.Amounts(state.StateLevel, state.Pulse.BaseDamage, maxHp, maxMp);
            var source = monster >= 0 ? target.Owner.ConnectionInfo.GetMonsterHandle(monster) : caster?.Handle ?? state.SourceHandle;
            if (rule.Damage)
            {
                var sourceStats = monster >= 0 ? _combatService.GetMonsterStats(monster)
                    : caster?.Summon?.Stats ?? (caster is null ? null : _statService.Compute(caster.Owner.ConnectionInfo).Total);
                var level = monster >= 0 && _monsterState.TryGetInstance(monster, out var instance) ? instance.Level
                    : caster?.Owner.ConnectionInfo.CharacterLevel ?? 1;
                hp = StateDamage(rule, hp, monster >= 0 ? Array.Empty<Combat.ActiveStateRule>()
                    : caster is null ? Array.Empty<Combat.ActiveStateRule>() : CombatStatesOf(caster), sourceStats, stats, level);
                var wasAlive = target.Hp > 0;
                var remaining = target.Summon is null ? _combatService.DamagePlayer(target.Owner, hp)
                    : _creatures?.DamageSummon(target.Owner, target.Handle, hp) ?? target.Hp;
                if (wasAlive && remaining <= 0 && (monster >= 0 || caster is not null))
                    _combatService.NotifyDeath(monster >= 0 ? new Combat.CombatActor(target.Owner, MonsterId: monster)
                        : new Combat.CombatActor(caster.Owner, caster.Summon?.Handle ?? 0),
                        new Combat.CombatActor(target.Owner, target.Summon?.Handle ?? 0));
                state.Pulse.Total = SaturatedAdd(state.Pulse.Total, hp);
                SendUnitPulse(target, state, source, StateResultType.DamageHp, hp, remaining, final, state.Pulse.Total, monster);
            }
            else
            {
                var given = target.Vitals.Give(hp, mp, maxHp, maxMp);
                if (!given.WasAlive) continue;
                (hp, mp) = (given.HpGain, given.MpGain);
                ShowSummonVitals(target);
                state.Pulse.Total = SaturatedAdd(state.Pulse.Total, hp > 0 ? hp : mp);
                if (hp > 0)
                {
                    SendUnitPulse(target, state, source, StateResultType.HealHp, hp, target.Hp, final, state.Pulse.Total, monster);
                    SendSupportProperty(target, "hp", target.Hp);
                }
                if (mp > 0)
                {
                    var currentMp = target.Summon?.Mp ?? target.Owner.ConnectionInfo.CharacterMp;
                    SendUnitPulse(target, state, source, StateResultType.HealMp, mp, currentMp, final, hp > 0 ? 0 : state.Pulse.Total, monster);
                    SendSupportProperty(target, "mp", currentMp);
                }
            }
        }
    }

    private int StateDamage(PeriodicStateRule rule, int amount, IReadOnlyList<Combat.ActiveStateRule> casterStates, StatBlock caster,
        StatBlock target, int level)
    {
        if (amount <= 0) return 0;
        var (flat, share) = Combat.StateCombatModifiers.OnPeriodicDamage(casterStates, rule.Element, caster);
        amount = SaturatedAdd(amount, SupportAmount(flat + share * amount));
        var physical = rule.BaseEffect is 1 or 2 or 6;
        if (rule.BaseEffect is 1 or 3) amount = CombatFormulas.DefendedDamage(level, amount, physical ? target.Defence : target.MagicDefence);
        if (caster is not null && _random.Next(100) <= (int)caster.Critical)
            amount = SupportAmount(amount * (1f + caster.CriticalPower / 100f));
        return CombatFormulas.ResistedDamage(amount, target.GetResistance(rule.Element));
    }

    private static int SaturatedAdd(int first, int second) => (int)Math.Min(int.MaxValue, (long)first + second);

    private void SendUnitPulse(SupportTarget target, ActiveBuff state, uint source, StateResultType type, int amount,
        int value, bool final, int total, long monster)
    {
        var recipients = (_players?.Observers(target.Owner) ?? Array.Empty<GameClient>()).Append(target.Owner).Distinct();
        foreach (var viewer in recipients)
        {
            var casterHandle = monster >= 0 ? viewer.ConnectionInfo.GetMonsterHandle(monster) : source;
            viewer.Connection.Send(GameStateResultPackets.StateResult(casterHandle, target.Handle, state.StateId,
                (ushort)state.StateLevel, type, amount, value, final, total));
        }
    }

    private void DropMonsterState(long id, ActiveBuff state, GameClient[] clients)
    {
        if (!_monsterState.RemoveState(id, state)) return;
        foreach (var viewer in clients)
            if (viewer.ConnectionInfo.GetMonsterHandle(id) is > 0 and var handle)
                viewer.Connection.Send(GameSkillPackets.BuildStateRemoval(handle, state.StateHandle, (uint)state.StateId));
    }

    private void DispelMonster(long id, ActiveBuff state, Casting.StateRule rule, uint interval, GameClient[] clients, uint now)
    {
        if (state.Pulse is not { } pulse || interval == 0 || unchecked((int)(now - pulse.LastFire - interval)) < 0) return;
        pulse.LastFire = now;
        foreach (var lost in GoodStatesLost(new Combat.ActiveStateRule(rule, state.StateLevel), _monsterState.GetStates(id)))
            DropMonsterState(id, lost, clients);
    }

    private void ProcessMonsterStates(long id, GameClient[] clients, uint now)
    {
        if (!_monsterState.IsAlive(id) || !_monsterState.TryGetInstance(id, out var instance)) return;
        foreach (var state in _monsterState.GetStates(id))
        {
            if (!_monsterState.IsAlive(id)) break;
            var rule = _stateCatalog.Periodic(state.StateId);
            if (_stateCatalog.GetRule(state.StateId) is { EffectType: Combat.StateCombatModifiers.RemoveGoodState } remover)
            {
                DispelMonster(id, state, remover, rule.Interval, clients, now);
                continue;
            }

            if (!Due(state, rule, now, out var fire, out var final)) continue;
            var owner = clients.FirstOrDefault(c => c.ConnectionInfo.CharacterHandle == state.SourceHandle
                || c.ConnectionInfo.Summons.Any(s => s.Handle == state.SourceHandle));
            var caster = owner is null ? null : StateCaster(owner, state.SourceHandle);
            if (rule.Damage && caster is null)
            {
                DropMonsterState(id, state, clients);
                continue;
            }
            // Every production application supplies its snapshot. A state manually inserted by a script
            // without a caster can still perform an item heal.
            var pulse = state.Pulse;
            if (pulse is null) continue;
            pulse.LastFire = fire; pulse.LastUpdateTick = now;
            var stats = _combatService.GetMonsterStats(id) ?? new StatBlock { MaxHp = instance.Hp };
            var (amount, mp) = rule.Amounts(state.StateLevel, pulse.BaseDamage, SupportAmount(stats.MaxHp), SupportAmount(stats.MaxMp));
            int value;
            var type = rule.Damage ? StateResultType.DamageHp : StateResultType.HealHp;
            if (rule.Damage)
            {
                var casterStats = caster.Summon?.Stats ?? _statService.Compute(owner.ConnectionInfo).Total;
                amount = StateDamage(rule, amount, CombatStatesOf(caster), casterStats, stats, owner.ConnectionInfo.CharacterLevel);
                value = _combatService.ApplyDamage(owner, id, owner.ConnectionInfo.GetMonsterHandle(id), amount);
            }
            else
            {
                amount = _monsterState.Heal(id, amount, SupportAmount(stats.MaxHp));
                mp = mp > 0 ? Math.Max(0, _monsterState.ChangeMp(id, mp, SupportAmount(stats.MaxMp))) : 0;
                value = _monsterState.GetHp(id);
            }
            pulse.Total = SaturatedAdd(pulse.Total, rule.Damage || amount > 0 ? amount : mp);
            if (!rule.Damage && amount == 0 && mp == 0) continue;
            foreach (var viewer in clients)
            {
                var handle = viewer.ConnectionInfo.GetMonsterHandle(id); if (handle == 0) continue;
                var source = pulse.MonsterId >= 0 ? viewer.ConnectionInfo.GetMonsterHandle(pulse.MonsterId) : state.SourceHandle;
                if (rule.Damage || amount > 0)
                    viewer.Connection.Send(GameStateResultPackets.StateResult(source, handle, state.StateId,
                        (ushort)state.StateLevel, type, amount, value, final, pulse.Total));
                if (!rule.Damage && mp > 0)
                    viewer.Connection.Send(GameStateResultPackets.StateResult(source, handle, state.StateId,
                        (ushort)state.StateLevel, StateResultType.HealMp, mp, _monsterState.GetMp(id), final, amount > 0 ? 0 : pulse.Total));
            }
        }
    }
}
