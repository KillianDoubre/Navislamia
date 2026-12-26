using System;
using System.Collections.Generic;
using System.Linq;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Buffs;
using Navislamia.Game.Services.Casting;

namespace Navislamia.Game.Services.MonsterSkills;

/// <summary>A monster's cast, from its <c>ST_Casting</c> to its <c>ST_Complete</c>.</summary>
public partial class MonsterSkillService
{
    /// <summary>The target handle of a hit on the monster itself: every viewer knows it under a handle of its own.</summary>
    private const uint OnTheMonster = 0;

    private const int GroundDamage = 271;

    private sealed class MonsterCast
    {
        public GameClient Primary { get; init; }
        public long Id { get; init; }
        public int Life { get; init; }
        public MonsterInstance Instance { get; init; }
        public uint PrimaryHandle { get; init; }
        public MonsterSkill Skill { get; init; }
        public uint TargetHandle { get; init; }
        public int Layer { get; init; }
        public uint Delay { get; init; }
        public float X { get; init; }
        public float Y { get; init; }
        public float Z { get; init; }

        /// <summary>The script named a place instead of a target.</summary>
        public bool AtPlace { get; init; }

        /// <summary>A cast with a casting time can be broken until it fires (<c>EF_CASTING_CANCEL_WITH_ADD_STATE</c>).</summary>
        public bool Cancellable { get; set; }
        public bool Broken { get; set; }

        /// <summary>A rush runs first and its blow comes later: the first fire does not complete the cast.</summary>
        public bool Running { get; set; }
        public (float X, float Y, float Damage)? RushEnd { get; set; }

        /// <summary>The damage laid on the ground, and what its caster's magic was worth at that time.</summary>
        public uint? PlacedAt { get; set; }
        public float PlacedMagic { get; set; }

        public CastableBuffFields Fields => Skill.Fields;
        public bool OnGround => Fields.EffectType == GroundDamage;
        public int Fires => SkillAreaRules.IsSequential(Fields.EffectType) || OnGround
            ? SkillAreaRules.FireCount(Fields, Skill.Level) : 1;
    }

    private void Start(MonsterCast cast, uint now)
    {
        Send(cast, SkillPacketType.Casting);
        lock (_gate) _casting.Add((cast.Id, cast.Life));
        if (cast.Cancellable) _world.BeginCast(cast.Id, cast.Fields.Kind == SkillCastKind.MagicAttack);
        if (cast.Delay > 0)
        {
            _effects.Schedule(unchecked(now + cast.Delay), SkillAreaRules.Interval(cast.Fields), cast.Fires,
                tick => Fire(cast, tick), () => Finish(cast));
            return;
        }

        if (Fire(cast, now) && cast.Fires > 1)
        {
            _effects.Schedule(unchecked(now + SkillAreaRules.Interval(cast.Fields)), SkillAreaRules.Interval(cast.Fields),
                cast.Fires - 1, tick => Fire(cast, tick), () => Finish(cast));
            return;
        }

        Finish(cast);
    }

    private bool Stands(MonsterCast cast) => _world.IsAlive(cast.Id) && _world.LifeVersion(cast.Id) == cast.Life;

    /// <summary>The player the cast was started on is still the same one, alive and beside the monster.</summary>
    private bool TargetStands(MonsterCast cast)
    {
        var info = cast.Primary.ConnectionInfo;
        return info.CharacterHp > 0 && info.CharacterHandle == cast.TargetHandle && info.Layer == cast.Layer
            && !_combat.IsUntouchable(new Combat.CombatActor(cast.Primary))
            && (_players is null || _players.Registry.TryResolve(cast.TargetHandle, out var current)
                && ReferenceEquals(current, cast.Primary));
    }

    private bool Fire(MonsterCast cast, uint tick)
    {
        if (cast.Cancellable)
        {
            cast.Cancellable = false;
            if (_world.EndCast(cast.Id))
            {
                cast.Broken = true;
                return false;
            }
        }

        if (!Stands(cast) || !cast.OnGround && !cast.Skill.OnSelf && !TargetStands(cast)) return false;
        if (cast.OnGround && !Lies(cast, tick)) return false;
        if (SkillAreaRules.IsRush(cast.Fields.EffectType) && cast.RushEnd is null) return StartRush(cast, tick);
        Send(cast, cast.OnGround ? SkillPacketType.RegionFire : SkillPacketType.Fire, Effect(cast, tick));
        return true;
    }

    private void Finish(MonsterCast cast)
    {
        if (cast.Running) return;
        // The damage laid on the ground completed the cast when it was laid.
        if (cast.PlacedAt is not null) return;
        lock (_gate) _casting.Remove((cast.Id, cast.Life));
        if (Stands(cast)) Send(cast, cast.Broken ? SkillPacketType.Cancel : SkillPacketType.Complete);
    }

    /// <summary>The damage is laid by the first fire, which frees the monster, and goes on until its time is over.</summary>
    private bool Lies(MonsterCast cast, uint tick)
    {
        var duration = SkillAreaRules.Duration(cast.Fields, cast.Skill.Level);
        if (cast.PlacedAt is { } placed) return unchecked((int)(tick - placed)) <= duration;
        cast.PlacedAt = tick;
        cast.PlacedMagic = _combat.GetMonsterStats(cast.Id)?.MagicPoint ?? 0;
        _effects.Track(new GroundSkillProp(cast.X, cast.Y, cast.Z, (byte)cast.Layer, tick, duration, cast.Fields.SkillId,
            () => Viewers(cast), viewer => HandleFor(cast, viewer), () => Stands(cast)), tick);
        Send(cast, SkillPacketType.Fire);
        Send(cast, SkillPacketType.Complete);
        lock (_gate) _casting.Remove((cast.Id, cast.Life));
        return true;
    }

    // ------------------------------------------------------------------------------------------------- the frames

    private IReadOnlyCollection<GameClient> Viewers(MonsterCast cast)
    {
        var viewers = new HashSet<GameClient> { cast.Primary };
        foreach (var client in _players?.Registry?.Clients ?? Array.Empty<GameClient>()) viewers.Add(client);
        return viewers;
    }

    private uint HandleFor(MonsterCast cast, GameClient viewer) => viewer.ConnectionInfo.GetMonsterHandle(cast.Id) is var handle
        && handle == 0 && _players is null && ReferenceEquals(viewer, cast.Primary) ? cast.PrimaryHandle : handle;

    /// <summary>One frame for each player who sees the monster or one of those it hits, under that player's own handles.</summary>
    private void Send(MonsterCast cast, SkillPacketType type, IReadOnlyList<SkillHit> hits = null)
    {
        var fields = cast.Fields;
        var onItself = cast.Skill.OnSelf || fields.RequiredTarget == 0;
        var (x, y, z) = cast.Skill.OnSelf && _world.GetPosition(cast.Id) is var at ? (at.X, at.Y, cast.Instance.Z)
            : (cast.X, cast.Y, cast.Z);
        foreach (var viewer in Viewers(cast))
        {
            if (viewer.ConnectionInfo.Layer != cast.Layer) continue;
            var handle = HandleFor(cast, viewer);
            var known = new List<SkillHit>();
            foreach (var hit in hits ?? Array.Empty<SkillHit>())
            {
                if (hit.TargetHandle == OnTheMonster)
                {
                    if (handle != 0) known.Add(hit with { TargetHandle = handle });
                }
                else if (Sees(viewer.ConnectionInfo, hit.TargetHandle)) known.Add(hit);
            }

            if (handle == 0 && known.Count == 0) continue;
            viewer.Connection.Send(GameSkillPackets.BuildSkill((ushort)fields.SkillId,
                (byte)Math.Clamp(cast.Skill.Level, 0, byte.MaxValue), handle, onItself ? handle : cast.TargetHandle, x, y, z,
                (byte)cast.Layer, type, 0, 0, _world.GetHp(cast.Id), 0, type == SkillPacketType.Casting ? cast.Delay : 0,
                hits: known, multiple: SkillAreaRules.IsSequential(fields.EffectType),
                range: SkillAreaRules.Area(fields, cast.Skill.Level).Radius,
                fireCount: SkillAreaRules.IsAtOnceMultiple(fields.EffectType)
                    ? (byte)SkillAreaRules.FireCount(fields, cast.Skill.Level) : (byte)1));
        }
    }

    private static bool Sees(ConnectionInfo info, uint player)
    {
        if (player == info.CharacterHandle) return true;
        lock (info.PlayerVisibilityLock) return info.SpawnedPlayers.ContainsKey(player);
    }

    // ------------------------------------------------------------------------------------------------ the effects

    private List<SkillHit> Effect(MonsterCast cast, uint tick)
    {
        var hits = new List<SkillHit>();
        switch (cast.Skill.Effect)
        {
            case MonsterSkillEffect.State when cast.Skill.OnSelf:
                PutSelfStates(cast, tick);
                break;
            case MonsterSkillEffect.State:
                PutRegionStates(cast, tick, hits);
                break;
            case MonsterSkillEffect.Heal:
                Heal(cast, tick, hits);
                break;
            case MonsterSkillEffect.Reinforcement:
                CallReinforcements(cast);
                break;
            case MonsterSkillEffect.CastBreaker:
                BreakCast(cast, hits);
                break;
            default:
                Strike(cast, tick, hits);
                break;
        }

        return hits;
    }

    private void PutSelfStates(MonsterCast cast, uint tick)
    {
        var duration = SkillEffectRules.LastingTicks(cast.Fields, cast.Skill.Level);
        if (duration == 0) return;
        var level = BuffCurve.StateLevel(cast.Fields, cast.Skill.Level);
        foreach (var stateId in SkillEffectRules.TargetStates(cast.Fields))
        {
            var state = _world.AddState(cast.Id, stateId, cast.Fields.SkillId, level, tick, unchecked(tick + duration),
                new StatePulse(tick, _states?.Periodic(stateId).SnapshotDamage(_combat.GetMonsterStats(cast.Id)) ?? 0)
                { MonsterId = cast.Id });
            foreach (var viewer in Viewers(cast))
            {
                if (HandleFor(cast, viewer) is var handle && handle != 0)
                {
                    viewer.Connection.Send(GameSkillPackets.BuildState(handle, state.StateHandle, (uint)state.StateId,
                        (ushort)level, state.EndTick, tick));
                }
            }
        }
    }

    /// <summary>The states of 301 on its target, those of 302 on every player around it.</summary>
    private void PutRegionStates(MonsterCast cast, uint tick, List<SkillHit> hits)
    {
        IEnumerable<GameClient> targets = new[] { cast.Primary };
        if (SkillEffectRules.IsStateRegion(cast.Fields.EffectType) && SkillEffectRules.StateRegion(cast.Fields).Radius is var radius
            && radius > 0)
        {
            var (x, y) = SkillCastRangeRules.PlayerPosition(cast.Primary.ConnectionInfo, tick);
            targets = LivingPlayers(cast).Where(player =>
            {
                var at = SkillCastRangeRules.PlayerPosition(player.ConnectionInfo, tick);
                return CombatRange.Distance(x, y, at.X, at.Y) <= radius;
            }).ToArray();
        }

        var states = SkillEffectRules.TargetStates(cast.Fields);
        // 302 draws its state once for the whole region.
        if (SkillEffectRules.PicksOneState(cast.Fields) && states.Count > 0)
            states = new List<int> { states[_random.Next(states.Count)] };
        foreach (var target in targets.Take(byte.MaxValue)) PutStates(cast, target, states, hits);
    }

    private IEnumerable<GameClient> LivingPlayers(MonsterCast cast) => Viewers(cast)
        .Where(client => client.ConnectionInfo.CharacterHp > 0 && client.ConnectionInfo.CharacterHandle != 0
            && client.ConnectionInfo.Layer == cast.Layer && !_combat.IsUntouchable(new Combat.CombatActor(client)));

    /// <summary>One draw for all the states a skill puts on a player, against its magic resistance or the skill's own chance.</summary>
    private void PutStates(MonsterCast cast, GameClient target, IReadOnlyList<int> states, List<SkillHit> hits)
    {
        var (fields, level) = (cast.Fields, cast.Skill.Level);
        var info = target.ConnectionInfo;
        var duration = SkillEffectRules.LastingTicks(fields, level);
        var chance = CastRules.StateLandingChance(fields.EffectType, _combat.GetMonsterStats(cast.Id)?.MagicAccuracy ?? 0f,
            _combat.GetPlayerStats(target)?.MagicAvoid ?? 0f,
            SkillDamageCurve.HitBonus(fields, cast.Instance.Level, info.CharacterLevel), fields.ProbabilityOnHit,
            fields.ProbabilityIncBySlv, level);
        var landed = duration > 0 && !info.IsImmortal && CastRules.StateLands(chance, _random.Next(100));
        if (landed)
        {
            foreach (var state in states)
                _skillCast.ApplyMonsterState(target, state, BuffCurve.StateLevel(fields, level), duration, cast.Id);
        }

        hits.Add(SkillHit.Outcome(info.CharacterHandle, landed, SkillResultType.AddState));
    }

    private void Heal(MonsterCast cast, uint tick, List<SkillHit> hits)
    {
        var stats = _combat.GetMonsterStats(cast.Id);
        var healed = _world.Heal(cast.Id, HealCurve.Amount(cast.Fields.Vars, cast.Skill.Level, stats?.MagicPoint ?? 0f,
            cast.Instance.Hp));
        hits.Add(new SkillHit(SkillHitType.AddHp, OnTheMonster, _world.GetHp(cast.Id), healed));
        if (SkillEffectRules.TargetStates(cast.Fields).Count > 0) PutSelfStates(cast, tick);
    }

    private void CallReinforcements(MonsterCast cast)
    {
        foreach (var wave in MonsterSkillRules.Reinforcements(cast.Skill))
            Reinforce(cast.Primary, cast.Id, wave.MonsterId, wave.Count, wave.SharesEnemy, wave.LifeTicks);
    }

    private void Reinforce(GameClient target, long source, int monsterId, int count, bool sharesEnemy = true, uint lifeTicks = 0)
    {
        var spawned = _world.RespawnNearMonster(source, monsterId, count, sharesEnemy, lifeTicks);
        if (spawned.Count == 0) return;
        // Their walk follows their ENTER.
        foreach (var recipient in _players?.Registry.Clients ?? new[] { target }) _spawns.Sync(recipient);
    }

    /// <summary>304: the player's cast breaks when its family matches, then the state of the skill, if it has one.</summary>
    private void BreakCast(MonsterCast cast, List<SkillHit> hits)
    {
        float Scaled(int a, int b) => SkillAreaRules.Var(cast.Fields, a) + SkillAreaRules.Var(cast.Fields, b) * cast.Skill.Level;
        if (_random.Next(100) >= (int)Scaled(1, 2)
            || !_skillCast.BreakCast(cast.Primary, (int)SkillAreaRules.Var(cast.Fields, 0))) return;
        var state = (int)SkillAreaRules.Var(cast.Fields, 4);
        if (state == 0 || cast.Primary.ConnectionInfo.IsImmortal || _random.Next(100) >= (int)Scaled(11, 12)) return;
        _skillCast.ApplyMonsterState(cast.Primary, state, (int)Scaled(5, 6),
            ServerClock.FromSeconds((decimal)Math.Max(0f, SkillAreaRules.Var(cast.Fields, 8))), cast.Id);
        hits.Add(SkillHit.Outcome(cast.TargetHandle, true, SkillResultType.AddState));
    }

    // ------------------------------------------------------------------------------------------------- the blows

    /// <summary>The run of 151, 152 and 30004: the client moves the monster by itself, and the blow waits for it.</summary>
    private bool StartRush(MonsterCast cast, uint tick)
    {
        var (x, y) = _world.GetPosition(cast.Id);
        var (tx, ty) = SkillCastRangeRules.PlayerPosition(cast.Primary.ConnectionInfo, tick);
        var bodies = (CombatRange.UnitSize(cast.Instance.Size, cast.Instance.Scale) + CombatRange.PlayerUnitSize) / 2f;
        if (SkillEffectRules.RushEnd(x, y, tx, ty, bodies) is not { } end || !_world.HasLineOfSight(x, y, tx, ty))
        {
            Send(cast, SkillPacketType.Fire, new[] { new SkillHit(SkillHitType.Rush, OnTheMonster, 0, 0) });
            return false;
        }

        var (speed, ticks, damage) = SkillEffectRules.Rush(cast.Fields, end.Distance);
        cast.RushEnd = (end.X, end.Y, damage);
        cast.Running = true;
        _world.SetMovableAt(cast.Id, unchecked(tick + ticks));
        Send(cast, SkillPacketType.Fire, new[]
        {
            new SkillHit(SkillHitType.Rush, OnTheMonster, 1, 0, X: end.X, Y: end.Y, Face: MathF.Atan2(ty - y, tx - x),
                Speed: (byte)Math.Clamp(speed, 0f, byte.MaxValue))
        });
        _effects.Schedule(unchecked(tick + ticks), 1, 1, later =>
        {
            cast.Running = false;
            if (!Stands(cast)) return false;
            _world.Place(cast.Id, end.X, end.Y);
            return Fire(cast, later);
        }, () => Finish(cast));
        return false;
    }

    private void Strike(MonsterCast cast, uint tick, List<SkillHit> hits)
    {
        var (fields, level) = (cast.Fields, cast.Skill.Level);
        var stats = _combat.GetMonsterStats(cast.Id);
        var damage = MonsterSkillRules.BaseDamage(cast.Skill, stats?.AttackPointRight ?? 0f,
            cast.OnGround ? cast.PlacedMagic : stats?.MagicPoint ?? 0f) + (cast.RushEnd?.Damage ?? 0f);
        var targets = new List<GameClient> { cast.Primary };
        if (SkillAreaRules.IsArea(fields.EffectType))
        {
            var (cx, cy) = _world.GetPosition(cast.Id);
            var (tx, ty) = cast.OnGround || cast.AtPlace ? (cast.X, cast.Y) : fields.RequiredTarget == 0 ? (cx, cy)
                : SkillCastRangeRules.PlayerPosition(cast.Primary.ConnectionInfo, tick);
            targets = SkillAreaRules.Select(LivingPlayers(cast), SkillAreaRules.Area(fields, level), cx, cy, tx, ty,
                client => SkillCastRangeRules.PlayerPosition(client.ConnectionInfo, tick), ref damage, _random);
        }

        var blows = SkillAreaRules.IsAtOnceMultiple(fields.EffectType) ? SkillAreaRules.FireCount(fields, level) : 1;
        foreach (var target in targets.Take(byte.MaxValue))
        {
            for (var i = 0; i < blows && target.ConnectionInfo.CharacterHp > 0; i++)
            {
                if (StrikeOne(cast, target, damage, tick, hits) <= 0) break;
            }
        }
    }

    private int StrikeOne(MonsterCast cast, GameClient target, float damage, uint tick, List<SkillHit> hits)
    {
        var (fields, level) = (cast.Fields, cast.Skill.Level);
        var info = target.ConnectionInfo;
        var magical = fields.Kind == SkillCastKind.MagicAttack;
        var hit = _combat.RollElementalMonsterHit(cast.Id, target, damage, magical ? DamageKind.Magical : DamageKind.Physical,
            SkillDamageCurve.HitBonus(fields, cast.Instance.Level, info.CharacterLevel),
            SkillDamageCurve.CriticalBonus(fields, level), fields.ElementalType,
            SkillEffectRules.BurnsMana(fields.EffectType) ? HitIgnore.Defence : HitIgnore.None);
        // The same landing as a swing: mana shield, reflections and the duel it interrupts.
        var hp = _combat.DamagePlayer(target, hit.Damage, cast.Id, magical);
        _combat.NotifyHit(new Combat.CombatActor(target, MonsterId: cast.Id), new Combat.CombatActor(target), hit,
            Combat.EnergyProcs.Harmful | (magical ? Combat.EnergyProcs.MagicalSkill : Combat.EnergyProcs.PhysicalSkill),
            fields.ElementalType);

        var missed = (hit.Flags & HitFlags.Miss) != 0;
        var landed = (hit.Flags & (HitFlags.Miss | HitFlags.Block | HitFlags.PerfectBlock)) == 0;
        var blow = new SkillHit(magical ? SkillHitType.MagicDamage : SkillHitType.Damage, info.CharacterHandle, hp, hit.Damage,
            (byte)hit.Flags, ElementalType: (byte)fields.ElementalType);
        var push = SkillAreaRules.KnockBack(fields, level);
        if (push.Range > 0 && landed && hp > 0 && !info.IsImmortal
            && _skillCast.PushFromMonster(target, cast.Id, push.Range, push.Ticks, tick) is { } to)
        {
            blow = blow with
            {
                Type = SkillHitType.DamageWithKnockBack, X = to.X, Y = to.Y, Speed = (byte)SkillEffectRules.DefaultRushSpeed,
                KnockBackTime = push.Ticks
            };
        }

        hits.Add(blow);
        if (hp <= 0 || info.IsImmortal) return hp;
        if (SkillEffectRules.BurnsMana(fields.EffectType))
        {
            var burnt = _skillCast.BurnMana(target,
                SkillEffectRules.ManaBurnt(fields, level, _combat.GetPlayerStats(target)?.MaxMp ?? 0f));
            hits.Add(new SkillHit(SkillHitType.AddMp, info.CharacterHandle, info.CharacterMp, -burnt));
        }

        if (missed || SkillEffectRules.PutsItsOwnStates(fields.EffectType)) return hp;
        var states = SkillEffectRules.TargetStates(fields);
        if (states.Count == 0) return hp;
        if (SkillEffectRules.PicksOneState(fields)) states = new List<int> { states[_random.Next(states.Count)] };
        PutStates(cast, target, states, hits);
        return hp;
    }
}
