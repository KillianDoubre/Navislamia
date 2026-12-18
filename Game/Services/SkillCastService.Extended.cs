using System;
using System.Collections.Generic;
using System.Linq;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Buffs;
using Navislamia.Game.Services.Casting;
using Navislamia.Game.Services.Creatures;
using Navislamia.Game.Services.Stats;

namespace Navislamia.Game.Services;

public partial class SkillCastService
{
    private sealed class ActiveTrap
    {
        public required GameClient Owner { get; init; }
        public required uint OwnerHandle { get; init; }
        public required byte Layer { get; init; }
        public required float X { get; init; }
        public required float Y { get; init; }
        public required float TriggerRadius { get; init; }
        public required float EffectRadius { get; init; }
        public required CastableBuffFields Fields { get; init; }
        public required int SkillLevel { get; init; }
        public required uint ExpiresAt { get; init; }
    }

    private readonly System.Threading.Lock _trapLock = new();
    private readonly List<ActiveTrap> _traps = new();

    /// <summary>Number of currently armed traps in the world (used by diagnostics and tests).</summary>
    public int ActiveTrapCount
    {
        get { lock (_trapLock) return _traps.Count; }
    }

    private IReadOnlyList<Combat.ActiveStateRule> ActiveStatesOf(ConnectionInfo info)
    {
        ActiveBuff[] buffs;
        lock (info.BuffLock)
        {
            if (info.ActiveBuffs.Count == 0) return Array.Empty<Combat.ActiveStateRule>();
            buffs = info.ActiveBuffs.ToArray();
        }

        var rules = new Combat.ActiveStateRule[buffs.Length];
        for (var i = 0; i < buffs.Length; i++)
        {
            rules[i] = new Combat.ActiveStateRule(_stateCatalog.GetRule(buffs[i].StateId), buffs[i].StateLevel);
        }

        return rules;
    }

    private IReadOnlyList<Combat.ActiveStateRule> ActiveStatesOf(SummonPresence summon)
    {
        ActiveBuff[] buffs;
        lock (summon.BuffLock)
        {
            if (summon.ActiveBuffs.Count == 0) return Array.Empty<Combat.ActiveStateRule>();
            buffs = summon.ActiveBuffs.ToArray();
        }

        var rules = new Combat.ActiveStateRule[buffs.Length];
        for (var i = 0; i < buffs.Length; i++)
        {
            rules[i] = new Combat.ActiveStateRule(_stateCatalog.GetRule(buffs[i].StateId), buffs[i].StateLevel);
        }

        return rules;
    }

    private void ClearTrapsFor(GameClient client)
    {
        lock (_trapLock) _traps.RemoveAll(t => ReferenceEquals(t.Owner, client));
    }

    private static bool IsChargeSkill(int effectType) => effectType is 151 or 152 or 30004;

    private static bool IsKnockbackSkill(int effectType) => effectType == 30008;

    private static bool IsChainDamage(int effectType) => effectType == 32062;

    private static bool IsChainHeal(int effectType) => effectType == 32063;

    private static bool IsGroundHealZone(int effectType) => effectType == 353;

    /// <summary>
    /// Computes conditional state bonus multipliers for attacks such as 239 (bonus against stunned/mezzed targets)
    /// and 240/30019 (bonus when target holds the trigger state in var0).
    /// </summary>
    private float ExtendedDamageMultiplier(CastableBuffFields fields, int skillLevel, GameClient playerTarget, long monsterId)
    {
        if (fields.EffectType == 239)
        {
            for (var i = 6; i <= 11; i++)
            {
                var reqState = (int)SupportVar(fields, i);
                if (reqState > 0 && TargetHasState(playerTarget, monsterId, reqState, out _))
                {
                    return 1f + Math.Max(0f, SupportVar(fields, 0) + SupportVar(fields, 1) * skillLevel);
                }
            }

            return 1f;
        }

        if (fields.EffectType is 240 or 30019)
        {
            var reqState = (int)SupportVar(fields, 0);
            if (reqState > 0 && TargetHasState(playerTarget, monsterId, reqState, out var stateLevel))
            {
                var perStack = Math.Max(0.1f, SupportVar(fields, 6));
                return 1f + perStack * Math.Max(1, stateLevel);
            }
        }

        return 1f;
    }

    private bool TargetHasState(GameClient playerTarget, long monsterId, int stateId, out int stateLevel)
    {
        stateLevel = 0;
        if (playerTarget is not null)
        {
            lock (playerTarget.ConnectionInfo.BuffLock)
            {
                var buff = playerTarget.ConnectionInfo.ActiveBuffs.FirstOrDefault(b => b.StateId == stateId);
                if (buff.StateId != 0)
                {
                    stateLevel = buff.StateLevel;
                    return true;
                }
            }

            return false;
        }

        if (monsterId >= 0)
        {
            foreach (var state in _monsterState.GetStates(monsterId))
            {
                if (state.StateId == stateId)
                {
                    stateLevel = state.StateLevel;
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Moves the caster next to the target for charge attacks (151, 152, 30004).
    /// </summary>
    private void ApplyChargeMovement(GameClient client, float targetX, float targetY, uint now)
    {
        var info = client.ConnectionInfo;
        var (cx, cy) = info.PositionAt(now);
        var dx = targetX - cx;
        var dy = targetY - cy;
        var dist = MathF.Sqrt(dx * dx + dy * dy);
        var destX = targetX;
        var destY = targetY;
        if (dist > CombatRange.PlayerUnitSize)
        {
            var scale = (dist - CombatRange.PlayerUnitSize) / dist;
            destX = cx + dx * scale;
            destY = cy + dy * scale;
        }

        if (_monsterState.IsBlockedPoint(destX, destY))
        {
            return;
        }

        info.Rebase(destX, destY, now);
        SendToSelfAndWatchers(client, GameMovePackets.BuildMove(info.CharacterHandle, now, info.Layer, byte.MaxValue, destX, destY));
    }

    /// <summary>
    /// Applies secondary attack effects on a landed hit: drain (30002, 235, 511), MP burn/drain (233, 237),
    /// knockback (30008), and embedded on-hit state application (fields.StateId &gt; 0).
    /// </summary>
    private void ApplyExtendedAttackEffects(GameClient caster, CastableBuffFields fields, int skillLevel,
        HitResult hit, GameClient playerTarget, long monsterId, int targetHpAfter, uint now, uint sourceSummon = 0)
    {
        if ((hit.Flags & HitFlags.Miss) != 0)
        {
            return;
        }

        // HP drain: 30002 (physical), 235 (magical), 511 (life drain)
        if (hit.Damage > 0 && fields.EffectType is 30002 or 235 or 511)
        {
            var ratio = fields.EffectType switch
            {
                30002 => Math.Clamp(SupportVar(fields, 5) + SupportVar(fields, 10) * skillLevel, 0.05f, 1f),
                235 => Math.Clamp(SupportVar(fields, 6) + SupportVar(fields, 7) * skillLevel, 0.05f, 1f),
                _ => Math.Clamp(SupportVar(fields, 4) > 1f ? SupportVar(fields, 4) / 100f : Math.Max(0.25f, SupportVar(fields, 4)), 0.05f, 1f)
            };
            RestoreCasterVitals(caster, sourceSummon, (int)(hit.Damage * ratio), 0);
        }

        // MP burn (233) and MP drain (237)
        if (fields.EffectType is 233 or 237)
        {
            var burn = Math.Max(1, (int)(SupportVar(fields, 3) + SupportVar(fields, 4) * skillLevel));
            var drained = DrainTargetMp(playerTarget, monsterId, burn);
            if (fields.EffectType == 237 && drained > 0)
            {
                RestoreCasterVitals(caster, sourceSummon, 0, drained);
            }
        }

        // Knockback (30008) on surviving monster targets
        if (IsKnockbackSkill(fields.EffectType) && playerTarget is null && monsterId >= 0 && targetHpAfter > 0)
        {
            var (cx, cy) = sourceSummon != 0 && Array.Find(caster.ConnectionInfo.Summons, s => s.Handle == sourceSummon) is { } sm
                ? sm.PositionAt(now)
                : caster.ConnectionInfo.PositionAt(now);
            var distance = Math.Clamp(Math.Max(1f, SupportVar(fields, 8)) * CombatRange.PlayerUnitSize * 2f, 12f, 120f);
            if (_monsterState.TryKnockback(monsterId, cx, cy, distance, out var nx, out var ny))
            {
                var handle = caster.ConnectionInfo.GetMonsterHandle(monsterId);
                if (handle != 0)
                {
                    caster.Connection.Send(GameMovePackets.BuildMove(handle, now, caster.ConnectionInfo.Layer, byte.MaxValue, nx, ny));
                }

                ObserverFrames.SendMonsterFrame(_players, caster, monsterId, (_, watcherHandle) =>
                    GameMovePackets.BuildMove(watcherHandle, now, caster.ConnectionInfo.Layer, byte.MaxValue, nx, ny));
            }
        }

        // Embedded on-hit state (117, 151, 152, 239, 30002, 30009, 30020, 32021, 32251, etc.)
        if (fields.StateId > 0 && targetHpAfter > 0)
        {
            var prob = fields.ProbabilityOnHit == 0 && fields.ProbabilityIncBySlv == 0 ? 100 : fields.ProbabilityOnHit;
            var stateFields = fields with { ProbabilityOnHit = prob };
            if (playerTarget is not null)
            {
                ApplyPlayerDebuff(caster, playerTarget, stateFields, skillLevel, now);
            }
            else if (monsterId >= 0)
            {
                ApplyDebuffToMonster(caster, stateFields, skillLevel, now, monsterId, sourceSummon);
            }
        }
    }

    private void RestoreCasterVitals(GameClient caster, uint sourceSummon, int addHp, int addMp)
    {
        if (addHp <= 0 && addMp <= 0)
        {
            return;
        }

        if (sourceSummon != 0)
        {
            var summon = Array.Find(caster.ConnectionInfo.Summons, s => s.Handle == sourceSummon);
            if (summon is null || summon.Hp <= 0) return;
            var target = new SupportTarget(caster, summon);
            int hp, mp;
            lock (summon.BuffLock)
            {
                hp = Math.Min(SupportAmount(summon.Stats.MaxHp), summon.Hp + Math.Max(0, addHp));
                mp = Math.Min(SupportAmount(summon.Stats.MaxMp), summon.Mp + Math.Max(0, addMp));
                summon.Hp = hp;
                summon.Mp = mp;
            }
            if (addHp > 0) SendSupportProperty(target, "hp", hp);
            if (addMp > 0) SendSupportProperty(target, "mp", mp);
            return;
        }

        var info = caster.ConnectionInfo;
        var stats = _statService.Compute(info).Total;
        int newHp, newMp;
        lock (info.ProgressLock)
        {
            if (info.CharacterHp <= 0) return;
            newHp = Math.Min(SupportAmount(stats.MaxHp), info.CharacterHp + Math.Max(0, addHp));
            newMp = Math.Min(SupportAmount(stats.MaxMp), info.CharacterMp + Math.Max(0, addMp));
            info.CharacterHp = newHp;
            info.CharacterMp = newMp;
        }

        if (addHp > 0) caster.SendVitalProperty(GameStatPackets.BuildProperty(info.CharacterHandle, "hp", newHp));
        if (addMp > 0) caster.SendVitalProperty(GameStatPackets.BuildProperty(info.CharacterHandle, "mp", newMp));
    }

    private int DrainTargetMp(GameClient playerTarget, long monsterId, int amount)
    {
        if (amount <= 0) return 0;
        if (playerTarget is not null)
        {
            var info = playerTarget.ConnectionInfo;
            int drained, remaining;
            lock (info.ProgressLock)
            {
                drained = Math.Min(info.CharacterMp, amount);
                info.CharacterMp -= drained;
                remaining = info.CharacterMp;
            }

            if (drained > 0)
            {
                playerTarget.SendVitalProperty(GameStatPackets.BuildProperty(info.CharacterHandle, "mp", remaining));
            }

            return drained;
        }

        if (monsterId >= 0)
        {
            var current = _monsterState.GetMp(monsterId);
            if (current <= 0) return 0;
            var drained = Math.Min(current, amount);
            var maxMp = SupportAmount(_combatService.GetMonsterStats(monsterId)?.MaxMp ?? current);
            _monsterState.ChangeMp(monsterId, -drained, Math.Max(current, maxMp));
            return drained;
        }

        return 0;
    }

    /// <summary>
    /// Chain damage (32062): bounces across nearby hostile targets up to var4 hops within var9 * 12,
    /// scaling damage per hop by (1 + var6)^hop.
    /// </summary>
    private void FireChainDamage(GameClient client, GameActionPackets.SkillRequest request, CastableBuffFields fields,
        long targetId, int level, uint now, GameClient primaryPlayer, bool fromItem)
    {
        var info = client.ConnectionInfo;
        var stats = _statService.Compute(info).Total;
        var baseDamage = SkillAreaRules.Damage(fields, level, stats.AttackPointRight, stats.MagicPoint);
        var maxHops = Math.Clamp(Math.Max(1, (int)(SupportVar(fields, 4) + SupportVar(fields, 5) * level)), 1, 20);
        var bounceRadius = Math.Max(SupportVar(fields, 9), 10f) * CombatRange.PlayerUnitSize;
        var hopStep = SupportVar(fields, 6) + SupportVar(fields, 7) * level;

        DamageTarget current = primaryPlayer is not null
            ? new DamageTarget(targetId, Player: primaryPlayer)
            : _monsterState.TryGetInstance(targetId, out var m) ? new DamageTarget(targetId, m) : null;

        var visited = new HashSet<long>();
        var hits = new List<(long, SkillHit)>();
        var hop = 0;
        var fromHandle = info.CharacterHandle;

        while (current is not null && hop < maxHops)
        {
            visited.Add(current.Id);
            if (DamageTargetAlive(client, fields, current))
            {
                var scale = Math.Max(0.1f, 1f + hop * hopStep);
                var hopDamage = baseDamage * scale;
                var accuracy = SkillDamageCurve.HitBonus(fields, info.CharacterLevel, current.Level);
                var critical = SkillDamageCurve.CriticalBonus(fields, level);
                var hit = current.Player is { } player
                    ? _combatService.RollPlayerHit(client, player, hopDamage, DamageKind.Magical, accuracy, critical, fields.ElementalType)
                    : _combatService.RollElementalHit(client, current.Id, hopDamage, DamageKind.Magical, accuracy, critical, fields.ElementalType);
                _ethereal?.Hit(client, true, hit.Damage, EtherealHit.Skill,
                    competing: current.Player is { } opp && WearsAsInCompetition(client, opp));
                var handle = DamageHandle(client, current.Id);
                var hp = current.Player is { } victim
                    ? _combatService.DamagePlayerByPlayer(client, victim, hit.Damage, true)
                    : _combatService.ApplyDamage(client, current.Id, handle, hit.Damage,
                        HateRules.SkillHate(fields.HateMod, fields.HateBasic, fields.HatePerSkl, level, hit.Damage));
                SkillHitProcs(client, current.Player, current.Id, hit, fields);
                ApplyExtendedAttackEffects(client, fields, level, hit, current.Player, current.Id, hp, now);
                hits.Add((current.Id, new SkillHit(SkillHitType.ChainMagicDamage, handle, hp, hit.Damage, (byte)hit.Flags,
                    ElementalType: (byte)fields.ElementalType, From: fromHandle)));
                fromHandle = handle;
            }

            hop++;
            if (hop >= maxHops) break;

            var pos = DamagePosition(current, now);
            var candidates = _monsterState.WithinCurrentRange(pos.X, pos.Y, bounceRadius)
                .Where(m => m.Layer == info.Layer && !visited.Contains(m.InstanceId) && _monsterState.IsAlive(m.InstanceId) && _monsterState.GetHp(m.InstanceId) > 0)
                .Select(m => new DamageTarget(m.InstanceId, m))
                .Concat(HostileDamagePlayers(client, fields)
                    .Where(t => !visited.Contains(t.Id) && t.Player.ConnectionInfo.Layer == info.Layer
                        && CombatRange.Distance(pos.X, pos.Y, DamagePosition(t, now).X, DamagePosition(t, now).Y) <= bounceRadius));

            current = candidates
                .OrderBy(t =>
                {
                    var p = DamagePosition(t, now);
                    return CombatRange.Distance(pos.X, pos.Y, p.X, p.Y);
                })
                .FirstOrDefault();
        }

        SendDamageSkill(client, request, fields, targetId, SkillPacketType.Fire, hits);
        SendDamageSkill(client, request, fields, targetId, SkillPacketType.Complete, Array.Empty<(long, SkillHit)>());

        if (!fromItem)
        {
            var cooldown = BuffCurve.CooldownTicks(fields, level);
            client.Connection.Send(GameCharacterPackets.BuildSkillList(info.CharacterHandle,
                new[] { new SkillListEntry(fields.SkillId, (byte)level, cooldown, cooldown) }));
        }
    }

    /// <summary>
    /// Chain heal (32063): bounces from the primary target across nearby friendly units up to var4 hops.
    /// </summary>
    private List<SkillHit> ApplyChainHeal(GameClient caster, SupportTarget anchor, CastableBuffFields fields, int level, uint now,
        float? casterMagic = null, uint casterSummon = 0)
    {
        var hits = new List<SkillHit>();
        if (anchor is null || anchor.Hp <= 0) return hits;

        var maxHops = Math.Clamp(Math.Max(1, (int)SupportVar(fields, 4)), 1, 20);
        var radius = Math.Max(SupportVar(fields, 9), 5f) * CombatRange.PlayerUnitSize;
        var decay = SupportVar(fields, 6);
        var visited = new HashSet<uint>();
        var current = anchor;
        var fromHandle = casterSummon != 0 ? casterSummon : caster.ConnectionInfo.CharacterHandle;

        for (var hop = 0; hop < maxHops && current is not null; hop++)
        {
            visited.Add(current.Handle);
            var scale = Math.Max(0.1f, 1f + hop * decay);
            var healed = HealSupport(caster, current, fields, level, casterMagic, casterSummon, scale);
            hits.Add(healed with { Type = SkillHitType.ChainHeal, From = fromHandle });
            fromHandle = current.Handle;
            NotifySkillHit(new Combat.CombatActor(caster, casterSummon),
                new Combat.CombatActor(current.Owner, current.Summon?.Handle ?? 0), fields);

            if (hop + 1 >= maxHops) break;
            var pos = current.Position(now);
            current = SupportUnits(caster)
                .Where(u => !visited.Contains(u.Handle) && SupportAllowed(caster, u, fields)
                    && CombatRange.Distance(pos.X, pos.Y, u.Position(now).X, u.Position(now).Y) <= radius)
                .OrderBy(u =>
                {
                    var p = u.Position(now);
                    return CombatRange.Distance(pos.X, pos.Y, p.X, p.Y);
                })
                .FirstOrDefault();
        }

        return hits;
    }

    /// <summary>
    /// Ground heal zone (353): schedules periodic heals for friendly units standing inside the zone.
    /// </summary>
    private void ScheduleGroundHealZone(GameClient caster, GameActionPackets.SkillRequest request, CastableBuffFields fields,
        int level, uint now, float? casterMagic = null, uint casterSummon = 0)
    {
        var intervalSec = Math.Max(1f, SupportVar(fields, 6));
        var durationSec = Math.Max(intervalSec, SupportVar(fields, 7));
        var count = Math.Clamp((int)(durationSec / intervalSec) + 1, 1, 60);
        var intervalTicks = Math.Max(1u, ServerClock.FromSeconds((decimal)intervalSec));
        var radius = Math.Max(SupportVar(fields, 9), Math.Max(fields.ValidRange, 4f)) * CombatRange.PlayerUnitSize;
        var center = fields.RequiredTarget == 0
            ? (casterSummon != 0 && Array.Find(caster.ConnectionInfo.Summons, s => s.Handle == casterSummon) is { } sm
                ? sm.PositionAt(now) : caster.ConnectionInfo.PositionAt(now))
            : (request.X, request.Y);
        var layer = caster.ConnectionInfo.Layer;
        var ownerHandle = caster.ConnectionInfo.CharacterHandle;
        var magicSnapshot = casterMagic ?? _statService.Compute(caster.ConnectionInfo).Total.MagicPoint;

        _effects.Schedule(now, intervalTicks, count, tick =>
        {
            if (caster.ConnectionInfo.CharacterHandle != ownerHandle || caster.ConnectionInfo.Layer != layer) return false;
            var targets = SupportUnits(caster)
                .Where(u => u.Layer == layer && u.Hp > 0 && SupportAllowed(caster, u, fields)
                    && CombatRange.Distance(center.Item1, center.Item2, u.Position(tick).X, u.Position(tick).Y) <= radius)
                .DistinctBy(u => u.Handle)
                .ToArray();
            foreach (var target in targets)
            {
                HealSupport(caster, target, fields, level, magicSnapshot, casterSummon);
            }

            return true;
        }, static () => { });
        _effects.Tick(now);
    }

    /// <summary>
    /// Returns all state IDs carried by a buff/debuff skill, covering multi-state effect types 310, 311 and 313.
    /// </summary>
    private static IReadOnlyList<(int StateId, int Probability)> ResolveSkillStates(CastableBuffFields fields)
    {
        var states = new List<(int, int)>();
        if (fields.EffectType == 310)
        {
            var s1 = (int)SupportVar(fields, 0);
            if (s1 > 0) states.Add((s1, Math.Clamp((int)SupportVar(fields, 1), 1, 100)));
            var s2 = (int)SupportVar(fields, 3);
            if (s2 > 0) states.Add((s2, Math.Clamp((int)SupportVar(fields, 4), 1, 100)));
            return states;
        }

        if (fields.EffectType == 311)
        {
            var s1 = (int)SupportVar(fields, 0);
            var s2 = (int)SupportVar(fields, 5);
            if (s1 > 0) states.Add((s1, 100));
            if (s2 > 0) states.Add((s2, 100));
            return states;
        }

        if (fields.EffectType == 313)
        {
            if (fields.StateId > 0) states.Add((fields.StateId, 100));
            for (var i = 0; i < 5; i++)
            {
                var id = (int)SupportVar(fields, i);
                if (id > 0) states.Add((id, 100));
            }

            return states;
        }

        if (fields.StateId > 0)
        {
            states.Add((fields.StateId, 100));
        }

        return states;
    }

    private static bool IsAreaDebuff(CastableBuffFields fields) =>
        fields.Kind == SkillCastKind.Debuff && (fields.EffectType == BuffCatalog.AddRegionState || fields.Target is 2 or 3 or 4 or 6);

    /// <summary>
    /// Applies single-target or area debuffs (301, 302, 307, 310, 311).
    /// </summary>
    private void ApplyExtendedDebuff(GameClient client, GameActionPackets.SkillRequest request, CastableBuffFields fields,
        int skillLevel, uint now, long targetInstanceId)
    {
        var states = ResolveSkillStates(fields);
        if (states.Count == 0) return;

        var targets = new List<DamageTarget>();
        if (IsAreaDebuff(fields))
        {
            var info = client.ConnectionInfo;
            var radius = Math.Max(fields.ValidRange, 5f) * CombatRange.PlayerUnitSize;
            var (cx, cy) = targetInstanceId >= 0 && _monsterState.TryGetInstance(targetInstanceId, out _)
                ? _monsterState.GetPosition(targetInstanceId)
                : IsPlayerTarget(targetInstanceId) && ResolvePlayerTarget(targetInstanceId) is { } pt
                    ? pt.ConnectionInfo.PositionAt(now)
                    : fields.RequiredTarget == 2 ? (request.X, request.Y) : info.PositionAt(now);

            targets.AddRange(_monsterState.WithinCurrentRange(cx, cy, radius)
                .Where(m => m.Layer == info.Layer && _monsterState.IsAlive(m.InstanceId) && _monsterState.GetHp(m.InstanceId) > 0)
                .Select(m => new DamageTarget(m.InstanceId, m)));

            foreach (var hostile in HostileDamagePlayers(client, fields))
            {
                if (hostile.Player.ConnectionInfo.Layer != info.Layer) continue;
                var pos = hostile.Player.ConnectionInfo.PositionAt(now);
                if (CombatRange.Distance(cx, cy, pos.X, pos.Y) <= radius)
                {
                    targets.Add(hostile);
                }
            }
        }
        else if (IsPlayerTarget(targetInstanceId))
        {
            if (ResolvePlayerTarget(targetInstanceId) is { } player)
            {
                targets.Add(new DamageTarget(targetInstanceId, Player: player));
            }
        }
        else if (targetInstanceId >= 0 && _monsterState.TryGetInstance(targetInstanceId, out var monster))
        {
            targets.Add(new DamageTarget(targetInstanceId, monster));
        }

        foreach (var target in targets)
        {
            foreach (var (stateId, probOverride) in states)
            {
                var perState = fields with
                {
                    StateId = stateId,
                    ProbabilityOnHit = fields.EffectType is 310 or 311 ? probOverride : fields.ProbabilityOnHit
                };
                if (target.Player is not null)
                {
                    ApplyPlayerDebuff(client, target.Player, perState, skillLevel, now);
                }
                else
                {
                    ApplyDebuffToMonster(client, perState, skillLevel, now, target.Id);
                }
            }
        }
    }

    private void ApplyDebuffToMonster(GameClient client, CastableBuffFields fields, int skillLevel, uint now,
        long instanceId, uint sourceSummon = 0)
    {
        var info = client.ConnectionInfo;
        var casterStats = sourceSummon != 0 && Array.Find(info.Summons, s => s.Handle == sourceSummon) is { } sm
            ? sm.Stats : _statService.Compute(info).Total;
        var targetLevel = _monsterState.TryGetInstance(instanceId, out var instance) ? instance.Level : 0;
        var chance = CastRules.StateLandingChance(fields.EffectType, casterStats.MagicAccuracy,
            _combatService.GetMonsterStats(instanceId)?.MagicAvoid ?? 0f,
            SkillDamageCurve.HitBonus(fields, info.CharacterLevel, targetLevel), fields.ProbabilityOnHit,
            fields.ProbabilityIncBySlv, skillLevel);
        if (!CastRules.StateLands(chance, _random.Next(100))) return;

        var sourceHandle = sourceSummon != 0 ? sourceSummon : info.CharacterHandle;
        var hate = HateRules.SkillHate(fields.HateMod, fields.HateBasic, fields.HatePerSkl, skillLevel, 0);
        if (sourceSummon != 0) _monsterState.AddSummonHate(instanceId, client, sourceSummon, hate);
        else _monsterState.AddHate(instanceId, client, hate);

        var duration = BuffCurve.DurationTicks(fields, skillLevel);
        var stateLevel = BuffCurve.StateLevel(fields, skillLevel);
        if (!_monsterState.TryAddState(instanceId, fields.StateId, fields.SkillId, stateLevel, now,
                unchecked(now + duration), _stateCatalog.GetRule(fields.StateId), _stateCatalog.GetRule,
                out var state, out var displaced, sourceHandle, NewStatePulse(fields.StateId, now, sourceHandle, client)))
        {
            return;
        }

        // State 83 (provoke) immediately forces aggro on the caster.
        var rule = _stateCatalog.GetRule(fields.StateId);
        if (rule.EffectType == 83 && sourceSummon == 0)
        {
            _monsterState.ForceAggro(instanceId, client);
        }

        var handle = info.GetMonsterHandle(instanceId);
        if (handle != 0)
        {
            foreach (var old in displaced)
                client.Connection.Send(GameSkillPackets.BuildStateRemoval(handle, old.StateHandle, (uint)old.StateId));
            client.Connection.Send(GameSkillPackets.BuildState(handle, state.StateHandle,
                (uint)state.StateId, (ushort)state.StateLevel, state.EndTick, now));
        }

        foreach (var old in displaced)
            ObserverFrames.SendMonsterFrame(_players, client, instanceId, (_, watcherHandle) =>
                GameSkillPackets.BuildStateRemoval(watcherHandle, old.StateHandle, (uint)old.StateId));

        ObserverFrames.SendMonsterFrame(_players, client, instanceId, (_, watcherHandle) =>
            GameSkillPackets.BuildState(watcherHandle, state.StateHandle, (uint)state.StateId, (ushort)state.StateLevel,
                state.EndTick, now));
    }

    /// <summary>
    /// Places a ground trap (381, 382, 384) at the caster's position. Evaluated on every cast tick.
    /// </summary>
    private void PlaceTrap(GameClient client, CastableBuffFields fields, int skillLevel, uint now)
    {
        var info = client.ConnectionInfo;
        var (x, y) = info.PositionAt(now);
        var triggerRadius = Math.Max(SupportVar(fields, 0), 2.5f) * CombatRange.PlayerUnitSize;
        var effectRadius = fields.EffectType == 381
            ? triggerRadius
            : Math.Max(SupportVar(fields, 5), 3f) * CombatRange.PlayerUnitSize;
        var lifetimeSeconds = Math.Max(10m, (decimal)SupportVar(fields, 3));
        var trap = new ActiveTrap
        {
            Owner = client,
            OwnerHandle = info.CharacterHandle,
            Layer = info.Layer,
            X = x,
            Y = y,
            TriggerRadius = triggerRadius,
            EffectRadius = effectRadius,
            Fields = fields,
            SkillLevel = skillLevel,
            ExpiresAt = unchecked(now + ServerClock.FromSeconds(lifetimeSeconds))
        };

        lock (_trapLock) _traps.Add(trap);
    }

    /// <summary>Evaluates all armed traps, detonating any whose trigger radius holds a living hostile unit.</summary>
    public void ProcessTraps(uint now)
    {
        ActiveTrap[] snapshot;
        lock (_trapLock)
        {
            if (_traps.Count == 0) return;
            _traps.RemoveAll(t => unchecked((int)(now - t.ExpiresAt)) >= 0
                || t.Owner.ConnectionInfo.CharacterHandle != t.OwnerHandle
                || t.Owner.ConnectionInfo.CharacterHp <= 0);
            if (_traps.Count == 0) return;
            snapshot = _traps.ToArray();
        }

        foreach (var trap in snapshot)
        {
            var triggerTargets = FindTrapTargets(trap, trap.TriggerRadius, now);
            if (triggerTargets.Count == 0) continue;

            bool removed;
            lock (_trapLock) removed = _traps.Remove(trap);
            if (!removed) continue;

            var blastTargets = trap.Fields.EffectType == 381
                ? triggerTargets.Take(1).ToList()
                : FindTrapTargets(trap, trap.EffectRadius, now);

            var stats = _statService.Compute(trap.Owner.ConnectionInfo).Total;
            var baseDamage = trap.Fields.EffectType == 384
                ? Math.Max(1f, stats.AttackPointRight * 0.5f + SupportVar(trap.Fields, 2) * trap.SkillLevel)
                : Math.Max(1f, SupportVar(trap.Fields, 1) + SupportVar(trap.Fields, 2) * trap.SkillLevel);

            foreach (var target in blastTargets)
            {
                if (!DamageTargetAlive(trap.Owner, trap.Fields, target)) continue;
                var hit = target.Player is { } player
                    ? _combatService.RollPlayerHit(trap.Owner, player, baseDamage, DamageKind.Magical, 0, 0, trap.Fields.ElementalType)
                    : _combatService.RollElementalHit(trap.Owner, target.Id, baseDamage, DamageKind.Magical, 0, 0, trap.Fields.ElementalType);
                var handle = DamageHandle(trap.Owner, target.Id);
                var hp = target.Player is { } victim
                    ? _combatService.DamagePlayerByPlayer(trap.Owner, victim, hit.Damage, true)
                    : _combatService.ApplyDamage(trap.Owner, target.Id, handle, hit.Damage,
                        HateRules.SkillHate(trap.Fields.HateMod, trap.Fields.HateBasic, trap.Fields.HatePerSkl, trap.SkillLevel, hit.Damage));

                if (trap.Fields.StateId > 0 && hp > 0)
                {
                    var stateFields = trap.Fields with { ProbabilityOnHit = 100 };
                    if (target.Player is not null) ApplyPlayerDebuff(trap.Owner, target.Player, stateFields, trap.SkillLevel, now);
                    else ApplyDebuffToMonster(trap.Owner, stateFields, trap.SkillLevel, now, target.Id);
                }
            }
        }
    }

    private List<DamageTarget> FindTrapTargets(ActiveTrap trap, float radius, uint now)
    {
        var targets = new List<DamageTarget>();
        foreach (var m in _monsterState.WithinCurrentRange(trap.X, trap.Y, radius))
        {
            if (m.Layer == trap.Layer && _monsterState.IsAlive(m.InstanceId) && _monsterState.GetHp(m.InstanceId) > 0)
            {
                targets.Add(new DamageTarget(m.InstanceId, m));
            }
        }

        foreach (var hostile in HostileDamagePlayers(trap.Owner, trap.Fields))
        {
            if (hostile.Player.ConnectionInfo.Layer != trap.Layer) continue;
            var pos = hostile.Player.ConnectionInfo.PositionAt(now);
            if (CombatRange.Distance(trap.X, trap.Y, pos.X, pos.Y) <= radius)
            {
                targets.Add(hostile);
            }
        }

        return targets;
    }

    /// <summary>
    /// Hate manipulation skills: 900 (single provoke), 901 (AoE provoke), 903 (AoE hate reduction), 904 (creature taunt).
    /// </summary>
    private void ApplyHateSkill(GameClient client, CastableBuffFields fields, int skillLevel, uint now,
        long targetInstanceId, uint sourceSummon = 0)
    {
        var info = client.ConnectionInfo;
        var origin = sourceSummon != 0 && Array.Find(info.Summons, s => s.Handle == sourceSummon) is { } sm
            ? sm.PositionAt(now) : info.PositionAt(now);

        switch (fields.EffectType)
        {
            case 900:
            {
                if (targetInstanceId < 0 || IsPlayerTarget(targetInstanceId)) return;
                var bonus = (int)(SupportVar(fields, 1) + SupportVar(fields, 7) * skillLevel);
                if (sourceSummon != 0) _monsterState.AddSummonHate(targetInstanceId, client, sourceSummon, Math.Max(1, bonus));
                else _monsterState.ForceAggro(targetInstanceId, client, bonus);
                if (fields.StateId > 0) ApplyDebuffToMonster(client, fields with { ProbabilityOnHit = 100 }, skillLevel, now, targetInstanceId, sourceSummon);
                break;
            }
            case 901:
            {
                var radius = Math.Max(SupportVar(fields, 2), Math.Max(fields.ValidRange, 6f)) * CombatRange.PlayerUnitSize;
                var bonus = (int)(SupportVar(fields, 1) + SupportVar(fields, 4) * skillLevel);
                foreach (var m in _monsterState.WithinCurrentRange(origin.X, origin.Y, radius))
                {
                    if (m.Layer != info.Layer || !_monsterState.IsAlive(m.InstanceId) || _monsterState.GetHp(m.InstanceId) <= 0) continue;
                    if (sourceSummon != 0) _monsterState.AddSummonHate(m.InstanceId, client, sourceSummon, Math.Max(1, bonus));
                    else _monsterState.ForceAggro(m.InstanceId, client, bonus);
                    if (fields.StateId > 0) ApplyDebuffToMonster(client, fields with { ProbabilityOnHit = 100 }, skillLevel, now, m.InstanceId, sourceSummon);
                }
                break;
            }
            case 903:
            {
                var radius = Math.Max(SupportVar(fields, 2), Math.Max(fields.ValidRange, 6f)) * CombatRange.PlayerUnitSize;
                var percent = Math.Clamp(SupportVar(fields, 0), 1f, 100f);
                foreach (var m in _monsterState.WithinCurrentRange(origin.X, origin.Y, radius))
                {
                    if (m.Layer != info.Layer || !_monsterState.IsAlive(m.InstanceId)) continue;
                    _monsterState.ReduceHate(m.InstanceId, client, percent);
                }
                break;
            }
            case 904:
            {
                var bonus = Math.Max(1, (int)(SupportVar(fields, 0) + SupportVar(fields, 1) * skillLevel));
                var extraState = (int)SupportVar(fields, 10);
                var radius = SupportVar(fields, 2) * CombatRange.PlayerUnitSize;
                var targets = new List<long>();
                if (targetInstanceId >= 0 && !IsPlayerTarget(targetInstanceId)) targets.Add(targetInstanceId);
                if (radius > 0)
                {
                    foreach (var m in _monsterState.WithinCurrentRange(origin.X, origin.Y, radius))
                        if (m.Layer == info.Layer && _monsterState.IsAlive(m.InstanceId) && !targets.Contains(m.InstanceId))
                            targets.Add(m.InstanceId);
                }

                foreach (var id in targets)
                {
                    if (sourceSummon != 0) _monsterState.AddSummonHate(id, client, sourceSummon, bonus);
                    else _monsterState.ForceAggro(id, client, bonus);
                    if (extraState > 0)
                        ApplyDebuffToMonster(client, fields with { StateId = extraState, ProbabilityOnHit = 100 }, skillLevel, now, id, sourceSummon);
                }
                break;
            }
        }
    }

    /// <summary>
    /// Extended dispel: 402 (strip beneficial states from an enemy), 30601 (cleanse harmful states on an ally
    /// and optionally apply fields.StateId), or fallback to 401 (<see cref="RemoveBadStates"/>).
    /// </summary>
    private void ApplyDispel(GameClient client, GameActionPackets.SkillRequest request, CastableBuffFields fields,
        int skillLevel, uint now, long targetInstanceId, uint sourceSummon = 0)
    {
        if (fields.EffectType == BuffCatalog.RemoveBadStateEffect)
        {
            RemoveBadStates(client, fields, skillLevel);
            return;
        }

        if (fields.EffectType == BuffCatalog.RemoveGoodStateEffect)
        {
            var maxCount = Math.Max(1, (int)(SupportVar(fields, 1) + SupportVar(fields, 2) * skillLevel));
            var levelCap = (int)(SupportVar(fields, 10) + SupportVar(fields, 11) * skillLevel);

            if (IsPlayerTarget(targetInstanceId) && ResolvePlayerTarget(targetInstanceId) is { } hostilePlayer)
            {
                int[] toRemove;
                lock (hostilePlayer.ConnectionInfo.BuffLock)
                {
                    toRemove = hostilePlayer.ConnectionInfo.ActiveBuffs
                        .Where(b =>
                        {
                            var r = _stateCatalog.GetRule(b.StateId);
                            return !r.IsHarmful && !r.NotErasable && (levelCap <= 0 || b.StateLevel <= levelCap);
                        })
                        .Take(maxCount)
                        .Select(b => b.StateId)
                        .ToArray();
                }

                foreach (var id in toRemove) RemoveState(hostilePlayer, id);
                return;
            }

            if (targetInstanceId >= 0)
            {
                var removed = new List<ActiveBuff>();
                foreach (var state in _monsterState.GetStates(targetInstanceId))
                {
                    if (removed.Count >= maxCount) break;
                    var rule = _stateCatalog.GetRule(state.StateId);
                    if (rule.IsHarmful || rule.NotErasable || (levelCap > 0 && state.StateLevel > levelCap)) continue;
                    if (_monsterState.RemoveState(targetInstanceId, state)) removed.Add(state);
                }

                foreach (var old in removed)
                {
                    var handle = client.ConnectionInfo.GetMonsterHandle(targetInstanceId);
                    if (handle != 0)
                        client.Connection.Send(GameSkillPackets.BuildStateRemoval(handle, old.StateHandle, (uint)old.StateId));
                    ObserverFrames.SendMonsterFrame(_players, client, targetInstanceId, (_, watcherHandle) =>
                        GameSkillPackets.BuildStateRemoval(watcherHandle, old.StateHandle, (uint)old.StateId));
                }
            }

            return;
        }

        // 30601: cleanse harmful states from a friendly unit (player or summon) and apply optional fields.StateId
        var target = SupportAnchor(client, request.Target) ?? new SupportTarget(client);
        var cleanseCount = Math.Max(1, (int)(SupportVar(fields, 1) + SupportVar(fields, 3) * skillLevel));
        var cleanseLevelCap = (int)SupportVar(fields, 0);

        if (target.Summon is { } summon)
        {
            List<ActiveBuff> removed = null;
            lock (summon.BuffLock)
            {
                for (var i = summon.ActiveBuffs.Count - 1; i >= 0 && (removed?.Count ?? 0) < cleanseCount; i--)
                {
                    var buff = summon.ActiveBuffs[i];
                    var rule = _stateCatalog.GetRule(buff.StateId);
                    if (!rule.IsHarmful || rule.NotErasable || (cleanseLevelCap > 0 && buff.StateLevel > cleanseLevelCap)) continue;
                    (removed ??= new List<ActiveBuff>()).Add(buff);
                    summon.ActiveBuffs.RemoveAt(i);
                }
            }

            if (removed is not null)
            {
                foreach (var old in removed)
                    SendToSelfAndWatchers(target.Owner, GameSkillPackets.BuildStateRemoval(target.Handle, old.StateHandle, (uint)old.StateId));
                RefreshSupportStats(target);
            }
        }
        else
        {
            int[] toRemove;
            lock (target.Owner.ConnectionInfo.BuffLock)
            {
                toRemove = target.Owner.ConnectionInfo.ActiveBuffs
                    .Where(b =>
                    {
                        var r = _stateCatalog.GetRule(b.StateId);
                        return r.IsHarmful && !r.NotErasable && (cleanseLevelCap <= 0 || b.StateLevel <= cleanseLevelCap);
                    })
                    .Take(cleanseCount)
                    .Select(b => b.StateId)
                    .ToArray();
            }

            foreach (var id in toRemove) RemoveState(target.Owner, id);
        }

        if (fields.StateId > 0)
        {
            var sourceHandle = sourceSummon != 0 ? sourceSummon : client.ConnectionInfo.CharacterHandle;
            var end = unchecked(now + BuffCurve.DurationTicks(fields, skillLevel));
            if (ApplySupportState(target, fields.StateId, fields.SkillId, BuffCurve.StateLevel(fields, skillLevel), now, end, sourceHandle))
            {
                RefreshSupportStats(target);
            }
        }
    }

    /// <summary>
    /// Corpse Explosion (1001): AoE magical damage + optional state around the target position.
    /// </summary>
    private void FireCorpseExplosion(GameClient client, GameActionPackets.SkillRequest request, CastableBuffFields fields,
        int skillLevel, uint now, long targetInstanceId)
    {
        var info = client.ConnectionInfo;
        var stats = _statService.Compute(info).Total;
        var radius = Math.Max(SupportVar(fields, 6), 6f) * CombatRange.PlayerUnitSize;
        var (cx, cy) = targetInstanceId >= 0 && _monsterState.TryGetInstance(targetInstanceId, out _)
            ? _monsterState.GetPosition(targetInstanceId)
            : (request.X != 0 || request.Y != 0) ? (request.X, request.Y) : info.PositionAt(now);

        var var1 = SupportVar(fields, 1);
        var damage = Math.Max(1f, stats.MagicPoint + (var1 > 50f ? var1 * skillLevel : (SupportVar(fields, 0) * 50f + var1 * skillLevel * 40f)));
        var targets = _monsterState.WithinCurrentRange(cx, cy, radius)
            .Where(m => m.Layer == info.Layer && _monsterState.IsAlive(m.InstanceId) && _monsterState.GetHp(m.InstanceId) > 0)
            .Select(m => new DamageTarget(m.InstanceId, m))
            .Concat(HostileDamagePlayers(client, fields)
                .Where(t => t.Player.ConnectionInfo.Layer == info.Layer
                    && CombatRange.Distance(cx, cy, t.Player.ConnectionInfo.PositionAt(now).X, t.Player.ConnectionInfo.PositionAt(now).Y) <= radius))
            .Take(255)
            .ToArray();

        var hits = new List<(long, SkillHit)>();
        foreach (var target in targets)
        {
            var hit = target.Player is { } player
                ? _combatService.RollPlayerHit(client, player, damage, DamageKind.Magical, 0, 0, fields.ElementalType)
                : _combatService.RollElementalHit(client, target.Id, damage, DamageKind.Magical, 0, 0, fields.ElementalType);
            var handle = DamageHandle(client, target.Id);
            var hp = target.Player is { } victim
                ? _combatService.DamagePlayerByPlayer(client, victim, hit.Damage, true)
                : _combatService.ApplyDamage(client, target.Id, handle, hit.Damage,
                    HateRules.SkillHate(fields.HateMod, fields.HateBasic, fields.HatePerSkl, skillLevel, hit.Damage));
            SkillHitProcs(client, target.Player, target.Id, hit, fields);
            ApplyExtendedAttackEffects(client, fields, skillLevel, hit, target.Player, target.Id, hp, now);
            hits.Add((target.Id, new SkillHit(SkillHitType.MagicDamage, handle, hp, hit.Damage, (byte)hit.Flags, ElementalType: (byte)fields.ElementalType)));
        }

        SendDamageSkill(client, request, fields, targetInstanceId, SkillPacketType.Fire, hits);
    }

    /// <summary>
    /// Item creation (9001, e.g. creature creation skills 45801–45829 / 45901–45929): grants var0 item
    /// (count max(1, var2)) to the master's inventory via <see cref="IItemCostLedger.GrantAsync"/>.
    /// </summary>
    private void FireCreateItem(GameClient client, CastableBuffFields fields)
    {
        var itemCode = (int)SupportVar(fields, 0);
        var count = Math.Max(1L, (long)SupportVar(fields, 2));
        if (itemCode <= 0 || _costs is null) return;
        _ = _costs.GrantAsync(client, itemCode, count);
    }

    /// <summary>
    /// Recall Summon (605): snaps active summons to the master's position and applies var0 state (if any).
    /// </summary>
    private void FireRecallSummon(GameClient client, CastableBuffFields fields, int skillLevel, uint now)
    {
        _creatures?.FollowWarp(client);
        var stateId = (int)SupportVar(fields, 0);
        if (stateId <= 0) return;

        var end = unchecked(now + Math.Max(ServerClock.FromSeconds(10m), BuffCurve.DurationTicks(fields, skillLevel)));
        var stateLevel = Math.Max(1, BuffCurve.StateLevel(fields, skillLevel));
        var summons = client.ConnectionInfo.Summons;
        if (summons.Length == 0)
        {
            if (ApplyState(client, stateId, fields.SkillId, stateLevel, now, end, client.ConnectionInfo.CharacterHandle))
                SendStatRefresh(client, client.ConnectionInfo);
            return;
        }

        foreach (var summon in summons)
        {
            var target = new SupportTarget(client, summon);
            if (ApplySupportState(target, stateId, fields.SkillId, stateLevel, now, end, client.ConnectionInfo.CharacterHandle))
                RefreshSupportStats(target);
        }
    }

    private bool TryResolveDeadSummon(ConnectionInfo info, uint handle, out CreatureCard card)
    {
        lock (info.SummonLock)
        {
            card = info.CreatureCards.Values.FirstOrDefault(c =>
                (handle == 0 || handle == info.CharacterHandle || c.SummonHandle == handle || c.Handle == handle)
                && c.IsDead);
            return card is not null;
        }
    }

    private SkillHit? ResurrectSummon(GameClient client, CastableBuffFields fields, int skillLevel, uint handle)
    {
        if (_creatures is null || !TryResolveDeadSummon(client.ConnectionInfo, handle, out var card))
        {
            return null;
        }

        var presence = Array.Find(client.ConnectionInfo.Summons, s => s.Handle == card.SummonHandle);
        var maxHp = presence is not null ? Math.Max(1f, presence.Stats.MaxHp) : Math.Max(100f, card.Level * 50f);
        var maxMp = presence is not null ? Math.Max(0f, presence.Stats.MaxMp) : Math.Max(100f, card.Level * 30f);
        var effect = (Navislamia.Game.DataAccess.Entities.Enums.SkillEffectType)fields.EffectType;
        var (hp, mp) = ResurrectionRules.VitalsBySkill(effect, fields.Vars, skillLevel, maxHp, maxMp, card.Mp);
        var previousMp = card.Mp;
        _creatures.SetSummonVitals(client, card, Math.Max(1, hp), mp);
        var targetHandle = card.SummonHandle != 0 ? card.SummonHandle : card.Handle;
        return new SkillHit(SkillHitType.Rebirth, targetHandle, Math.Max(1, hp), Math.Max(1, hp),
            IncMp: mp - previousMp, TargetMp: mp);
    }
}
