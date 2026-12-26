using System;
using System.Collections.Generic;
using System.Linq;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Buffs;
using Navislamia.Game.Services.Casting;
using Navislamia.Game.Services.Creatures;
using Navislamia.Game.Services.Stats;

namespace Navislamia.Game.Services;

/// <summary>
/// What the effects of <c>StructSkill.cpp</c> do, whoever casts them: a player or one of its creatures. The amounts are
/// in <see cref="SkillEffectRules"/> and <see cref="SkillAreaRules"/>, the hits in <see cref="ICombatService"/>.
/// </summary>
public partial class SkillCastService
{
    /// <summary><c>CARELESSNESS</c>: a pushed player stays open for three seconds.</summary>
    private const int CarelessnessState = 9007;
    private const uint CarelessnessTicks = 300;

    /// <summary>A target of a chain is struck this long after the one before it.</summary>
    private const uint ChainHopTicks = 25;

    /// <summary>The state effect of a transformation: its 505 names the creature whose form is taken.</summary>
    private const int ChangingFormEffect = 114;

    /// <summary>The state effect that turns a monster on whoever put it.</summary>
    private const int ProvokeEffect = 83;

    /// <summary>Who casts: a player, or one of its summons.</summary>
    private sealed record EffectSource(GameClient Owner, SummonPresence Summon = null, CreatureCard Card = null)
    {
        public ConnectionInfo Info => Owner.ConnectionInfo;
        public uint SummonHandle => Summon?.Handle ?? 0;
        public uint Handle => Summon?.Handle ?? Info.CharacterHandle;
        public int Level => Card?.Level ?? Info.CharacterLevel;
        public byte Layer => Summon?.Layer ?? Info.Layer;
        public bool IsAlive => (Summon?.Hp ?? Info.CharacterHp) > 0;
        public SupportTarget Unit => new(Owner, Summon);
        public Combat.CombatActor Actor => new(Owner, SummonHandle);

        public (float X, float Y) PositionAt(uint tick) => Summon is { } summon
            ? summon.PositionAt(tick) : SkillCastRangeRules.PlayerPosition(Info, tick);
    }

    /// <summary>Where a rush ends, how fast it goes and what its run adds to the blow.</summary>
    private sealed record RushPlan(float X, float Y, float Face, float Speed, uint Ticks, float Damage);

    private StatBlock StatsOf(EffectSource source) => source.Summon?.Stats ?? _statService.Compute(source.Info).Total;

    private Combat.CombatActor ActorOf(EffectSource source, DamageTarget target) => target.Player is { } player
        ? new Combat.CombatActor(player) : new Combat.CombatActor(source.Owner, MonsterId: target.Id);

    private float UnitSizeOf(EffectSource source) => source.Summon is { } summon
        && _creatures?.TryGetSummonTarget(source.Owner, summon.Handle, out var body) == true
            ? CombatRange.UnitSize(body.Size, body.Scale) : CombatRange.PlayerUnitSize;

    private static float UnitSizeOf(DamageTarget target) => target.Monster is { } monster
        ? CombatRange.UnitSize(monster.Size, monster.Scale) : CombatRange.PlayerUnitSize;

    /// <summary><c>GetCreatureGroup</c>: the target's own type, unless a state makes it pass for another.</summary>
    private int GroupOf(DamageTarget target)
    {
        var own = target.Monster?.CreatureGroup ?? CreatureExpertise.Human;
        var states = target.Player is { } player ? ActiveStatesOf(player.ConnectionInfo)
            : RulesOf(_monsterState.GetStates(target.Id), Array.Empty<Combat.ActiveStateRule>());
        return states.Count > 0 && Combat.StateCombatModifiers.ChangedGroup(states) is var changed and not 0 ? changed : own;
    }

    private DamageTarget TargetOf(long id) => ResolvePlayerTarget(id) is { } player ? new DamageTarget(id, Player: player)
        : id >= 0 && _monsterState.TryGetInstance(id, out var monster) ? new DamageTarget(id, monster) : null;

    /// <summary>The living enemies around a point: monsters, and the players the caster may fight.</summary>
    private List<DamageTarget> EnemiesAround(EffectSource source, CastableBuffFields fields, float x, float y, float radius,
        uint now)
    {
        var enemies = _monsterState.WithinCurrentRange(x, y, radius)
            .Where(m => m.Layer == source.Layer && MonsterCanBeHit(source.Owner, m.InstanceId))
            .Select(m => new DamageTarget(m.InstanceId, m)).ToList();
        foreach (var hostile in HostileDamagePlayers(source.Owner, fields))
        {
            if (hostile.Player.ConnectionInfo.Layer != source.Layer) continue;
            var (px, py) = DamagePosition(hostile, now);
            if (CombatRange.Distance(x, y, px, py) <= radius) enemies.Add(hostile);
        }

        return enemies;
    }

    // ------------------------------------------------------------------------------------------------ the blow

    /// <summary>The attack an effect is built on: 117 strikes with the shield arm, 151 with the bare body.</summary>
    private float AttackPoint(EffectSource source, CastableBuffFields fields, StatBlock stats)
    {
        switch (fields.EffectType)
        {
            case 117:
                return stats.Strength * 2.8f + source.Level;
            case 151 when source.Summon is null:
                return Math.Max(0f, stats.AttackPointRight - _statService.Compute(source.Info).ByItem.AttackPointRight);
            default:
                return stats.AttackPointRight;
        }
    }

    /// <summary>
    /// The base damage of one blow. 32251 also spends the caster's remaining MP on it, 267 its own creature
    /// (<paramref name="offered"/>): neither is a mere reading, so this is called once for each fire.
    /// </summary>
    private float BlowDamage(EffectSource source, CastableBuffFields fields, int level, float? magic, float offered = 0)
    {
        var stats = StatsOf(source);
        var boost = BoostOf(source, fields);
        var attack = fields.EffectType == 267 ? offered : AttackPoint(source, fields, stats) * boost.Attack;
        var damage = SkillAreaRules.Damage(fields, level, attack, magic ?? stats.MagicPoint * boost.Magic);
        return fields.EffectType == 32251 ? damage + SpendRemainingMana(source, fields, level) : damage;
    }

    private float SpendRemainingMana(EffectSource source, CastableBuffFields fields, int level)
    {
        if (source.Summon is { } summon)
        {
            var blow = SpendRemainingMana(summon.Vitals, fields, level);
            if (source.Card is not null) _creatures?.ShowSummonVitals(source.Owner, source.Card);
            SendSupportProperty(source.Unit, "mp", summon.Mp);
            return blow;
        }

        var info = source.Info;
        var damage = SpendRemainingMana(info.Vitals, fields, level);
        source.Owner.SendVitalProperty(GameStatPackets.BuildProperty(info.CharacterHandle, "mp", info.CharacterMp));
        return damage;
    }

    private static float SpendRemainingMana(Combat.Vitals vitals, CastableBuffFields fields, int level)
    {
        var spent = vitals.Change((hp, mp) => (hp, mp - SkillEffectRules.RemainingManaBlow(fields, level, mp).Mp));
        return SkillEffectRules.RemainingManaBlow(fields, level, spent.OldMp).Damage;
    }

    private static HitIgnore IgnoredBy(int effect) => effect is 237 or 238 or 267 ? HitIgnore.Defence : HitIgnore.None;

    /// <summary>One blow rolled and landed through the combat's own rule, death and rewards included.</summary>
    private (HitResult Hit, int Hp) Strike(EffectSource source, CastableBuffFields fields, int level, DamageTarget target,
        float damage, HitIgnore ignore)
    {
        var owner = source.Owner;
        var magical = fields.Kind == SkillCastKind.MagicAttack || SkillAreaRules.IsMagical(fields.EffectType);
        var kind = magical ? DamageKind.Magical : DamageKind.Physical;
        var accuracy = SkillDamageCurve.HitBonus(fields, source.Level, target.Level);
        var critical = SkillDamageCurve.CriticalBonus(fields, level);
        if (source.Summon is { } summon)
        {
            return StrikeOfSummon(source, summon, fields, level, target, damage, kind, accuracy, critical, ignore);
        }

        HitResult hit;
        if (target.Player is { } player)
        {
            hit = ignore == HitIgnore.None
                ? _combatService.RollPlayerHit(owner, player, damage, kind, accuracy, critical, fields.ElementalType)
                : _combatService.RollPlayerHit(owner, player, damage, kind, accuracy, critical, fields.ElementalType, ignore);
            _ethereal?.Hit(owner, true, hit.Damage, EtherealHit.Skill, competing: WearsAsInCompetition(owner, player));
            return (hit, _combatService.DamagePlayerByPlayer(owner, player, hit.Damage, magical));
        }

        hit = ignore == HitIgnore.None
            ? _combatService.RollElementalHit(owner, target.Id, damage, kind, accuracy, critical, fields.ElementalType)
            : _combatService.RollHit(owner, target.Id, damage, kind, accuracy, critical, fields.ElementalType, ignore);
        _ethereal?.Hit(owner, true, hit.Damage, EtherealHit.Skill);
        return (hit, _combatService.ApplyDamage(owner, target.Id, DamageHandle(owner, target.Id), hit.Damage,
            HateOf(source, fields, level, hit.Damage)));
    }

    private (HitResult Hit, int Hp) StrikeOfSummon(EffectSource source, SummonPresence summon, CastableBuffFields fields,
        int level, DamageTarget target, float damage, DamageKind kind, int accuracy, int critical, HitIgnore ignore)
    {
        var owner = source.Owner;
        // ProvideAttackerInfo: the summon's hunting expertise against the target's creature type.
        var expertise = _creatures?.ExpertiseOf(owner.ConnectionInfo, source.Card) ?? CreatureExpertise.None;
        var raw = damage * expertise.DamageAgainst(GroupOf(target));
        HitResult hit;
        int hp;
        if (target.Player is { } player)
        {
            hit = _combatService.RollSummonHitOnPlayer(owner, player, summon.Stats, source.Level, raw, kind, accuracy, critical,
                fields.ElementalType, ignore);
            hp = _combatService.DamagePlayerBySummon(owner, player, summon.Handle, hit.Damage, kind == DamageKind.Magical);
        }
        else
        {
            var defender = _combatService.GetMonsterStats(target.Id) ?? new StatBlock();
            Combat.CombatActor self = new(owner, summon.Handle), victim = new(owner, MonsterId: target.Id);
            var nature = kind == DamageKind.Magical ? HitNature.MagicalSkill : HitNature.PhysicalSkill;
            hit = CombatFormulas.Resolve(Combatant.From(summon.Stats, source.Level), Combatant.From(defender, target.Level),
                raw, kind, accuracy, critical, _random, fields.ElementalType,
                _combatService.ModifiersOf(self, victim, nature), ignore);
            hit = hit with
            {
                Damage = hit.Damage + _combatService.AdditionalSkillDamage(self, victim, hit, nature, fields.ElementalType)
            };
            hp = _combatService.ApplyDamage(owner, target.Id, owner.ConnectionInfo.GetMonsterHandle(target.Id), hit.Damage, 0);
            if (hp > 0)
            {
                _monsterState.AddSummonHate(target.Id, owner, summon.Handle, HateOf(source, fields, level, hit.Damage));
            }
        }

        _ethereal?.Hit(owner, true, hit.Damage, EtherealHit.Skill, source.Card);
        return (hit, hp);
    }

    /// <summary>
    /// One blow of an effect on one target: the state it feeds on, the blow, then what follows it. Returns the target's HP.
    /// </summary>
    private int StrikeOne(EffectSource source, CastableBuffFields fields, int level, DamageTarget target, float damage, uint now,
        List<(long, SkillHit)> hits, SkillHitType? type = null)
    {
        var handle = DamageHandle(source.Owner, target.Id);
        var ignore = IgnoredBy(fields.EffectType);
        if (SkillEffectRules.ConsumesState(fields.EffectType))
        {
            var state = SkillEffectRules.ConsumedState(fields, id => Carries(target, id));
            hits.Add((target.Id, SkillHit.Outcome(handle, state != 0, SkillResultType.RemoveState)));
            if (state == 0) return HpOf(target);
            if (SkillEffectRules.RemovesConsumedState(fields)) RemoveTargetState(source, target, state);
        }

        if (fields.EffectType == 234 && _random.Next(10_000) < SkillEffectRules.DeathChance(fields, level))
        {
            damage = HpOf(target) * 2f;
            ignore = HitIgnore.Defence | HitIgnore.Avoid | HitIgnore.Block;
        }

        var (hit, hp) = Strike(source, fields, level, target, damage, ignore);
        Land(source, fields, level, target, hit, hp, now, hits, type);
        return hp;
    }

    /// <summary>What a blow reports, and what follows it: the push, the absorption, the burnt mana, the broken cast, the
    /// states of the skill.</summary>
    private void Land(EffectSource source, CastableBuffFields fields, int level, DamageTarget target, HitResult hit, int hp,
        uint now, List<(long, SkillHit)> hits, SkillHitType? type)
    {
        var handle = DamageHandle(source.Owner, target.Id);
        var magical = fields.Kind == SkillCastKind.MagicAttack || SkillAreaRules.IsMagical(fields.EffectType);
        var missed = (hit.Flags & HitFlags.Miss) != 0;
        var landed = (hit.Flags & (HitFlags.Miss | HitFlags.Block | HitFlags.PerfectBlock)) == 0;
        var result = new SkillHit(type ?? (magical ? SkillHitType.MagicDamage : SkillHitType.Damage), handle, hp, hit.Damage,
            (byte)hit.Flags, ElementalType: (byte)fields.ElementalType);
        var push = SkillAreaRules.KnockBack(fields, level);
        if (push.Range > 0 && landed && hp > 0 && Push(source, target, push.Range, push.Ticks, now) is { } to)
        {
            result = result with
            {
                Type = SkillHitType.DamageWithKnockBack, X = to.X, Y = to.Y, Speed = (byte)SkillEffectRules.DefaultRushSpeed,
                KnockBackTime = push.Ticks
            };
        }

        hits.Add((target.Id, result));
        if (SkillEffectRules.Absorbs(fields.EffectType))
        {
            var pools = SkillEffectRules.Absorbed(fields, level, hit.Damage);
            var (casterHp, casterMp) = Restore(source.Unit, pools.Hp, pools.Mp);
            hits.Add((-1, new SkillHit(SkillHitType.AddHp, source.Handle, casterHp, pools.Hp)));
            hits.Add((-1, new SkillHit(SkillHitType.AddMp, source.Handle, casterMp, pools.Mp)));
        }

        if (SkillEffectRules.BurnsMana(fields.EffectType) && hp > 0)
        {
            var (burnt, left) = BurnMana(target, SkillEffectRules.ManaBurnt(fields, level, MaxMpOf(target)));
            hits.Add((target.Id, new SkillHit(SkillHitType.AddMp, handle, left, -burnt)));
        }

        NotifySkillHit(source.Actor, ActorOf(source, target), fields, hit);
        if (hp <= 0) return;
        if (fields.EffectType == 30013 && landed)
        {
            BreakCast(target, MonsterWorldState.AnyCast, (int)(SupportVar(fields, 12) + SupportVar(fields, 13) * level));
        }

        if (fields.EffectType == 117)
        {
            if (!missed && BreakCast(target, MonsterWorldState.AnyCast, SkillEffectRules.ShieldBreakChance(fields, level)))
            {
                PutStates(source, fields, level, target, new[] { fields.StateId }, now, hits, stateLevel: level,
                    duration: SkillEffectRules.ShieldStateDuration(fields, level), chance: 100, hate: false);
            }

            return;
        }

        if (missed) return;
        PutOwnStates(source, fields, level, target, now, hits);
        if (fields.EffectType == 234 && SupportVar(fields, 15) != 0)
        {
            for (var i = 11; i <= 14; i++)
            {
                if ((int)SupportVar(fields, i) is var state && state != 0) RemoveTargetState(source, target, state);
            }
        }
    }

    /// <summary>The state a skill carries besides its damage, drawn once for each blow that did not miss.</summary>
    private void PutOwnStates(EffectSource source, CastableBuffFields fields, int level, DamageTarget target, uint now,
        List<(long, SkillHit)> hits)
    {
        if (SkillEffectRules.PutsItsOwnStates(fields.EffectType)) return;
        var states = SkillEffectRules.TargetStates(fields);
        if (states.Count == 0) return;
        if (SkillEffectRules.PicksOneState(fields)) states = new List<int> { states[_random.Next(states.Count)] };
        PutStates(source, fields, level, target, states, now, hits, hate: false);
    }

    private int HpOf(DamageTarget target) => target.Player?.ConnectionInfo.CharacterHp ?? _monsterState.GetHp(target.Id);

    private float MaxMpOf(DamageTarget target) => target.Player is { } player
        ? _statService.Compute(player.ConnectionInfo).Total.MaxMp
        : _combatService.GetMonsterStats(target.Id)?.MaxMp ?? _monsterState.GetMp(target.Id);

    private int MaxHpOf(DamageTarget target) => target.Player is { } player ? player.ConnectionInfo.CharacterMaxHp
        : SupportAmount(_combatService.GetMonsterStats(target.Id)?.MaxHp ?? target.Monster.Value.Hp);

    /// <summary>The blows of one fire: every target of the effect, struck <paramref name="count"/> times at once.</summary>
    private List<(long, SkillHit)> StrikeAll(EffectSource source, CastableBuffFields fields, int level,
        IEnumerable<DamageTarget> targets, float damage, int count, uint now)
    {
        var hits = new List<(long, SkillHit)>();
        foreach (var target in targets.Take(255))
        {
            for (var i = 0; i < count && DamageTargetAlive(source.Owner, fields, target); i++)
            {
                if (StrikeOne(source, fields, level, target, damage, now, hits) <= 0) break;
            }
        }

        return hits;
    }

    /// <summary>
    /// One fire of a damage effect: its damage, its targets around (<paramref name="x"/>, <paramref name="y"/>) or its only
    /// one, and its blows. <paramref name="extra"/> is what a rush adds.
    /// </summary>
    private List<(long, SkillHit)> Blow(EffectSource source, CastableBuffFields fields, int level, DamageTarget primary,
        float x, float y, uint now, float? magic = null, float extra = 0)
    {
        var offered = 0f;
        var offering = new List<(long, SkillHit)>();
        if (fields.EffectType == 267)
        {
            var summon = LivingMainSummon(source);
            if (summon is null)
            {
                offering.Add((-1, SkillHit.Outcome(source.Handle, false, SkillResultType.SummonDead)));
                return offering;
            }

            offered = summon.Stats.MaxHp;
            offering.Add((-1, SacrificeSummon(source.Owner, summon, summon.Hp)));
        }

        var damage = BlowDamage(source, fields, level, magic, offered) + extra;
        IEnumerable<DamageTarget> targets = primary is null ? Array.Empty<DamageTarget>() : new[] { primary };
        if (SkillAreaRules.IsArea(fields.EffectType))
        {
            var area = SkillAreaRules.Area(fields, level);
            var (cx, cy) = source.PositionAt(now);
            var (ox, oy) = area.TargetOrigin ? (x, y) : (cx, cy);
            var candidates = _monsterState.WithinCurrentRange(ox, oy, area.Radius)
                .Where(m => m.Layer == source.Layer && MonsterCanBeHit(source.Owner, m.InstanceId))
                .Select(m => new DamageTarget(m.InstanceId, m))
                .Concat(HostileDamagePlayers(source.Owner, fields).Where(t => t.Player.ConnectionInfo.Layer == source.Layer));
            targets = SkillAreaRules.Select(candidates, area, cx, cy, x, y, t => DamagePosition(t, now), ref damage, _random);
        }

        var hits = StrikeAll(source, fields, level, targets, damage,
            SkillAreaRules.IsAtOnceMultiple(fields.EffectType) ? SkillAreaRules.FireCount(fields, level) : 1, now);
        offering.AddRange(hits);
        return offering;
    }

    /// <summary>HP and MP given back to a living unit, up to its maxima; returns what it has then.</summary>
    private (int Hp, int Mp) Restore(SupportTarget unit, int addHp, int addMp)
    {
        var info = unit.Owner.ConnectionInfo;
        var stats = unit.Summon?.Stats ?? _statService.Compute(info).Total;
        var given = unit.Vitals.Give(Math.Max(0, addHp), Math.Max(0, addMp), SupportAmount(stats.MaxHp), SupportAmount(stats.MaxMp));
        var (hp, mp) = (given.Hp, given.Mp);
        if (!given.WasAlive) return (hp, mp);

        ShowSummonVitals(unit);
        if (addHp > 0) SendVital(unit, "hp", hp);
        if (addMp > 0) SendVital(unit, "mp", mp);
        return (hp, mp);
    }

    private void SendVital(SupportTarget unit, string name, int value)
    {
        if (unit.Summon is not null) SendSupportProperty(unit, name, value);
        else unit.Owner.SendVitalProperty(GameStatPackets.BuildProperty(unit.Handle, name, value));
    }

    /// <summary>The creature window of the master and whoever sees the creature get the vitals it has now.</summary>
    private void ShowSummonVitals(SupportTarget unit)
    {
        if (unit.Summon is null || _creatures is null) return;
        CreatureCard card;
        lock (unit.Owner.ConnectionInfo.SummonLock)
            card = unit.Owner.ConnectionInfo.CreatureCards.Values.FirstOrDefault(c => c.SummonHandle == unit.Handle);
        if (card is not null) _creatures.ShowSummonVitals(unit.Owner, card);
    }

    /// <summary>MP the target loses, never more than it has. Nobody gains them.</summary>
    private (int Burnt, int Left) BurnMana(DamageTarget target, int amount)
    {
        if (target.Player is { } player) return (BurnMana(player, amount), player.ConnectionInfo.CharacterMp);

        var held = _monsterState.GetMp(target.Id);
        var lost = Math.Clamp(amount, 0, Math.Max(0, held));
        if (lost > 0) _monsterState.ChangeMp(target.Id, -lost, Math.Max(held, SupportAmount(MaxMpOf(target))));
        return (lost, held - lost);
    }

    public int BurnMana(GameClient client, int amount)
    {
        var info = client.ConnectionInfo;
        var burnt = info.Vitals.TakeMp(amount);
        client.SendVitalProperty(GameStatPackets.BuildProperty(info.CharacterHandle, "mp", info.CharacterMp));
        return burnt;
    }

    // ----------------------------------------------------------------------------------------------- the states

    private bool Carries(DamageTarget target, int stateId)
    {
        if (target.Player is not { } player) return _monsterState.GetStates(target.Id).Any(s => s.StateId == stateId);
        lock (player.ConnectionInfo.BuffLock) return player.ConnectionInfo.ActiveBuffs.Exists(b => b.StateId == stateId);
    }

    private void RemoveTargetState(EffectSource source, DamageTarget target, int stateId)
    {
        if (target.Player is { } player)
        {
            RemoveState(player, stateId);
            return;
        }

        foreach (var state in _monsterState.GetStates(target.Id).Where(s => s.StateId == stateId).ToArray())
            RemoveMonsterState(source.Owner, target.Id, state);
    }

    private void RemoveMonsterState(GameClient caster, long instanceId, ActiveBuff state)
    {
        if (!_monsterState.RemoveState(instanceId, state)) return;
        SendMonsterFrame(caster, instanceId, handle =>
            GameSkillPackets.BuildStateRemoval(handle, state.StateHandle, (uint)state.StateId));
    }

    /// <summary>A frame about a monster to the caster and to every player who sees both, each under its own handle.</summary>
    private void SendMonsterFrame(GameClient caster, long instanceId, Func<uint, byte[]> frame)
    {
        var handle = caster.ConnectionInfo.GetMonsterHandle(instanceId);
        if (handle != 0) caster.Connection.Send(frame(handle));
        ObserverFrames.SendMonsterFrame(_players, caster, instanceId, (_, watcherHandle) => frame(watcherHandle));
    }

    /// <summary>
    /// <c>STATE_SKILL_FUNCTOR</c>: one draw for all the states a skill puts on an enemy. A harmful skill has to pass the
    /// target's magic resistance, or its own probability (<see cref="CastRules.StateLandingChance"/>).
    /// </summary>
    private bool PutStates(EffectSource source, CastableBuffFields fields, int level, DamageTarget target,
        IReadOnlyList<int> states, uint now, List<(long, SkillHit)> hits, int? stateLevel = null, uint? duration = null,
        int? chance = null, bool hate = true)
    {
        var landed = !fields.IsHarmful && chance is null
            || CastRules.StateLands(chance ?? LandingChance(source, fields, level, target), _random.Next(100));
        if (landed)
        {
            // The state skill draws the monster's attention whether or not the state then stacks.
            if (hate && target.Player is null)
            {
                var amount = HateOf(source, fields, level, 0);
                if (source.Summon is not null) _monsterState.AddSummonHate(target.Id, source.Owner, source.SummonHandle, amount);
                else _monsterState.AddHate(target.Id, source.Owner, amount);
            }

            var end = unchecked(now + (duration ?? SkillEffectRules.LastingTicks(fields, level)));
            var put = false;
            foreach (var state in states)
            {
                if (state > 0) put |= PutState(source, target, state, fields.SkillId, stateLevel ?? BuffCurve.StateLevel(fields, level), now, end);
            }

            if (put && target.Player is { } player) SendStatRefresh(player, player.ConnectionInfo);
            landed = put;
        }

        hits?.Add((target.Id, SkillHit.Outcome(DamageHandle(source.Owner, target.Id), landed, SkillResultType.AddState)));
        return landed;
    }

    private int LandingChance(EffectSource source, CastableBuffFields fields, int level, DamageTarget target)
    {
        var avoid = target.Player is { } player ? _statService.Compute(player.ConnectionInfo).Total.MagicAvoid
            : _combatService.GetMonsterStats(target.Id)?.MagicAvoid ?? 0f;
        return CastRules.StateLandingChance(fields.EffectType, StatsOf(source).MagicAccuracy, avoid,
            SkillDamageCurve.HitBonus(fields, source.Level, target.Level), fields.ProbabilityOnHit, fields.ProbabilityIncBySlv,
            level);
    }

    private bool PutState(EffectSource source, DamageTarget target, int stateId, int skillId, int level, uint now, uint end)
    {
        if (target.Player is { } player) return ApplyState(player, stateId, skillId, level, now, end, source.Handle);
        if (_monsterState.GetStates(target.Id) is { Count: > 0 } held
            && Combat.StateCombatModifiers.ResistChance(RulesOf(held, Array.Empty<Combat.ActiveStateRule>()), stateId) is > 0f and var resist
            && _random.Next(100) < (int)resist)
        {
            return false;
        }

        if (!_monsterState.TryAddState(target.Id, stateId, skillId, level, now, end, _stateCatalog.GetRule(stateId),
                _stateCatalog.GetRule, out var state, out var displaced, source.Handle,
                NewStatePulse(stateId, now, source.Handle, source.Owner)))
        {
            return false;
        }

        BreakMonsterCast(target.Id, stateId);

        if (_stateCatalog.GetRule(stateId).EffectType == ProvokeEffect && source.Summon is null)
            _monsterState.ForceAggro(target.Id, source.Owner);
        foreach (var old in displaced)
        {
            SendMonsterFrame(source.Owner, target.Id, handle =>
                GameSkillPackets.BuildStateRemoval(handle, old.StateHandle, (uint)old.StateId));
        }

        SendMonsterFrame(source.Owner, target.Id, handle => GameSkillPackets.BuildState(handle, state.StateHandle,
            (uint)state.StateId, (ushort)state.StateLevel, state.EndTick, now));
        return true;
    }

    private void BreakMonsterCast(long id, int stateId)
    {
        var rule = _stateCatalog.GetRule(stateId);
        if (CastRules.InterruptsCasting(stateId, rule.EffectType, rule.Values))
            _monsterState.TryInterruptCast(id, MonsterWorldState.AnyCast);
    }

    /// <summary>The cast of a target broken, when it is of the family named and the draw comes up.</summary>
    private bool BreakCast(DamageTarget target, int family, int chance)
    {
        if (_random.Next(100) >= chance) return false;
        if (target.Player is not { } player) return _monsterState.TryInterruptCast(target.Id, family);
        return BreakCast(player, family);
    }

    public bool BreakCast(GameClient client, int family) => CancelCast(client, cast => family == MonsterWorldState.AnyCast
        || (cast.Fields.IsSpellAct ? MonsterWorldState.MagicalCast : MonsterWorldState.PhysicalCast) == family);

    /// <summary>The effects that are states and nothing else, on the enemies of the caster (301, 302, 307, 310 to 313).</summary>
    private List<(long, SkillHit)> FireDebuff(EffectSource source, CastableBuffFields fields, int level, DamageTarget primary,
        GameActionPackets.SkillRequest request, uint now)
    {
        var hits = new List<(long, SkillHit)>();
        var targets = DebuffTargets(source, fields, primary, request, now);
        var states = SkillEffectRules.TargetStates(fields);
        var picks = SkillEffectRules.PicksOneState(fields);
        // 302 draws its state once for the whole region, the others for each target.
        if (picks && fields.EffectType == 302 && states.Count > 0) states = new List<int> { states[_random.Next(states.Count)] };
        var onCaster = false;
        foreach (var target in targets)
        {
            if (!SkillEffectRules.TouchesGroup(fields, GroupOf(target))) continue;
            if (fields.EffectType == 310)
            {
                ClimbStep(source, fields, level, target, now, hits);
                continue;
            }

            if (states.Count == 0) continue;
            var put = picks && fields.EffectType != 302 ? new List<int> { states[_random.Next(states.Count)] } : states;
            onCaster |= PutStates(source, fields, level, target, put, now, hits);
        }

        if (onCaster) PutCasterStates(source, fields, level, now);
        return hits;
    }

    /// <summary>A state on the enemies of a region, or around a target.</summary>
    private static bool IsAreaDebuff(CastableBuffFields fields) => fields.Kind == SkillCastKind.Debuff
        && (SkillEffectRules.IsStateRegion(fields.EffectType) || fields.Target is 2 or 3 or 4 or 6);

    private void PutCasterStates(EffectSource source, CastableBuffFields fields, int level, uint now)
    {
        var end = unchecked(now + SkillEffectRules.LastingTicks(fields, level));
        var put = false;
        foreach (var state in SkillEffectRules.CasterStates(fields))
            put |= ApplySupportState(source.Unit, state, fields.SkillId, BuffCurve.StateLevel(fields, level), now, end, source.Handle);
        if (put) RefreshSupportStats(source.Unit);
    }

    private IReadOnlyList<DamageTarget> DebuffTargets(EffectSource source, CastableBuffFields fields, DamageTarget primary,
        GameActionPackets.SkillRequest request, uint now)
    {
        var region = SkillEffectRules.IsStateRegion(fields.EffectType) ? SkillEffectRules.StateRegion(fields).Radius : 0f;
        if (region <= 0 && fields.Target is 2 or 3 or 4 or 6) region = fields.ValidRange * SkillAreaRules.UnitSize;
        if (region <= 0) return primary is null ? Array.Empty<DamageTarget>() : new[] { primary };
        var (x, y) = primary is not null ? DamagePosition(primary, now)
            : fields.RequiredTarget == 2 ? (request.X, request.Y) : source.PositionAt(now);
        return EnemiesAround(source, fields, x, y, region, now);
    }

    /// <summary>310: the target climbs one step of the skill's states, or takes the blow of the last one.</summary>
    private void ClimbStep(EffectSource source, CastableBuffFields fields, int level, DamageTarget target, uint now,
        List<(long, SkillHit)> hits)
    {
        var (held, next, chance, blows) = SkillEffectRules.Step(fields, level, id => Carries(target, id));
        if (blows)
        {
            RemoveTargetState(source, target, held);
            var damage = SkillEffectRules.StepDamage(fields, level, StatsOf(source).MagicPoint * BoostOf(source, fields).Magic);
            var (hit, hp) = Strike(source, fields with { Kind = SkillCastKind.MagicAttack }, level, target, damage, HitIgnore.None);
            hits.Add((target.Id, new SkillHit(SkillHitType.MagicDamage, DamageHandle(source.Owner, target.Id), hp, hit.Damage,
                (byte)hit.Flags, ElementalType: (byte)fields.ElementalType)));
            NotifySkillHit(source.Actor, ActorOf(source, target), fields, hit);
            return;
        }

        if (next == 0) return;
        var landed = PutStates(source, fields, level, target, new[] { next }, now, hits,
            duration: SkillEffectRules.StepDuration(fields, level), chance: chance);
        if (landed && held != 0) RemoveTargetState(source, target, held);
    }

    /// <summary>
    /// <c>CASTING_CANCEL_WITH_ADD_STATE</c> (304): the target's cast breaks when its family matches var0 (1 physical,
    /// 2 magical, 99 any) and a draw under var1 + var2 x level comes up; then, under var11 + var12 x level, state var4 at
    /// level var5 + var6 x level for var8 seconds.
    /// </summary>
    private List<(long, SkillHit)> FireCastBreaker(EffectSource source, CastableBuffFields fields, int level, DamageTarget target,
        uint now)
    {
        var hits = new List<(long, SkillHit)>();
        float Scaled(int a, int b) => SupportVar(fields, a) + SupportVar(fields, b) * level;
        if (target is null || !BreakCast(target, (int)SupportVar(fields, 0), (int)Scaled(1, 2))) return hits;
        var state = (int)SupportVar(fields, 4);
        if (state > 0 && _random.Next(100) < (int)Scaled(11, 12))
        {
            PutStates(source, fields, level, target, new[] { state }, now, hits, (int)Scaled(5, 6),
                ServerClock.FromSeconds((decimal)SupportVar(fields, 8)), 100);
        }

        return hits;
    }

    // ------------------------------------------------------------------------------------------ pushes and rushes

    /// <summary>
    /// A blow pushes its target away from the caster, up to the first obstacle, and holds it there. A pushed player falls
    /// off its mount, or stands up, and stays open for a while.
    /// </summary>
    private (float X, float Y)? Push(EffectSource source, DamageTarget target, float distance, uint ticks, uint now)
    {
        var (cx, cy) = source.PositionAt(now);
        var until = unchecked(now + ticks);
        if (target.Player is not { } player)
        {
            if (!MonsterWorldState.IsPushable(target.Monster.Value)
                || !_monsterState.TryKnockback(target.Id, cx, cy, distance, out var x, out var y)) return null;
            _monsterState.SetMovableAt(target.Id, until);
            return (x, y);
        }

        return Push(player, cx, cy, distance, until, now, source.Handle);
    }

    public (float X, float Y)? PushFromMonster(GameClient client, long monsterId, float distance, uint ticks, uint now)
    {
        var (x, y) = _monsterState.GetPosition(monsterId);
        return Push(client, x, y, distance, unchecked(now + ticks), now, client.ConnectionInfo.GetMonsterHandle(monsterId));
    }

    private (float X, float Y) Push(GameClient player, float cx, float cy, float distance, uint until, uint now, uint source)
    {
        var info = player.ConnectionInfo;
        var (px, py) = SkillCastRangeRules.PlayerPosition(info, now);
        var dx = px - cx;
        var dy = py - cy;
        var length = MathF.Sqrt(dx * dx + dy * dy);
        if (length < 0.001f) { dx = 1f; dy = 0f; length = 1f; }
        var to = _monsterState.PushedTo(px, py, dx / length, dy / length, distance);
        PlacePlayer(player, to.X, to.Y, now, until);
        KnockOff(player);
        if (ApplyState(player, CarelessnessState, 0, 1, now, unchecked(now + CarelessnessTicks), source))
            SendStatRefresh(player, info);
        return to;
    }

    /// <summary>A rider falls off its mount, a sitting player stands up. True for the latter.</summary>
    private bool KnockOff(GameClient player)
    {
        var info = player.ConnectionInfo;
        if (info.RideHandle != 0) _creatures?.Unmount(player, CreatureService.UnmountFall);
        else if (info.ItemRide is { } ride && Riding.ItemRiding.IsRiding(info)) RemoveState(player, ride.StateId);
        else if (info.IsSitting)
        {
            info.IsSitting = false;
            player.SendActorStatus();
            return true;
        }

        return false;
    }

    /// <summary>A player moved by a spell: its walk ends there, and it does not walk again before the tick given.</summary>
    private void PlacePlayer(GameClient player, float x, float y, uint now, uint movableAt)
    {
        var info = player.ConnectionInfo;
        info.BeginWalk(x, y, Array.Empty<(float X, float Y)>(), now);
        info.HoldUntil(movableAt, now);
        _players?.Sync(player);
    }

    /// <summary>
    /// The run of 151, 152 and 30004 toward its target; null when the two already touch, or when an obstacle stands
    /// between them.
    /// </summary>
    private RushPlan PlanRush(EffectSource source, CastableBuffFields fields, DamageTarget target, uint now)
    {
        if (target is null) return null;
        var (x, y) = source.PositionAt(now);
        var (tx, ty) = DamagePosition(target, now);
        if (SkillEffectRules.RushEnd(x, y, tx, ty, (UnitSizeOf(source) + UnitSizeOf(target)) / 2f) is not { } end
            || !_monsterState.HasLineOfSight(x, y, tx, ty)) return null;
        var (speed, ticks, damage) = SkillEffectRules.Rush(fields, end.Distance);
        return new RushPlan(end.X, end.Y, MathF.Atan2(ty - y, tx - x), speed, ticks, damage);
    }

    /// <summary>The first fire of a rush: the client runs the caster there by itself.</summary>
    private SkillHit StartRush(EffectSource source, RushPlan plan, uint now)
    {
        if (plan is null) return new SkillHit(SkillHitType.Rush, source.Handle, 0, 0);
        if (source.Summon is null) source.Info.HoldUntil(unchecked(now + plan.Ticks), now);
        return new SkillHit(SkillHitType.Rush, source.Handle, 1, 0, X: plan.X, Y: plan.Y, Face: plan.Face,
            Speed: (byte)Math.Clamp(plan.Speed, 0f, byte.MaxValue));
    }

    private void EndRush(EffectSource source, RushPlan plan, uint now)
    {
        if (source.Summon is { } summon) _creatures?.PlaceSummon(source.Owner, summon.Handle, plan.X, plan.Y);
        else PlacePlayer(source.Owner, plan.X, plan.Y, now, now);
    }

    // ---------------------------------------------------------------------------------------- what a cast needs

    /// <summary>What an effect asks of its target or of its caster before the cast begins.</summary>
    private ResultCode CheckEffect(EffectSource source, CastableBuffFields fields, int level, DamageTarget target, uint now)
    {
        if (fields.EffectType == BuffCatalog.UnsummonAndAddStateEffect)
            return source.Summon is null && MainSummonOf(source.Info) is not null ? ResultCode.Success : ResultCode.NotActable;
        if (fields.Kind == SkillCastKind.Lotto && source.Info.CharacterGold < SkillEffectRules.Stake(fields, level))
            return ResultCode.NotEnoughMoney;
        if (target is null) return ResultCode.Success;
        if (SkillAreaRules.IsRush(fields.EffectType))
        {
            var (x, y) = source.PositionAt(now);
            var (tx, ty) = DamagePosition(target, now);
            if (CombatRange.Distance(x, y, tx, ty) < SkillEffectRules.RushMinimum(fields)
                || !_monsterState.HasLineOfSight(x, y, tx, ty)) return ResultCode.NotActable;
        }

        if (SkillEffectRules.ConsumesState(fields.EffectType)
            && SkillEffectRules.ConsumedState(fields, id => Carries(target, id)) == 0) return ResultCode.NotActable;
        if (!SkillEffectRules.TouchesGroup(fields, GroupOf(target))) return ResultCode.LimitRace;
        if (fields.EffectType == 234)
        {
            if (target.Monster is not { } monster) return ResultCode.NotActable;
            if ((int)SupportVar(fields, 8) is var group && group != SkillEffectRules.EveryCreatureGroup
                && group != monster.CreatureGroup) return ResultCode.LimitRace;
            if (!SkillEffectRules.DeathblowTouches(fields, level, monster.CreatureGroup, MonsterWorldState.IsBoss(monster),
                    HpOf(target), MaxHpOf(target), id => Carries(target, id))) return ResultCode.NotActable;
        }

        return ResultCode.Success;
    }

    // ---------------------------------------------------------------------------------------------- the creature

    private static SummonPresence MainSummonOf(ConnectionInfo info)
    {
        lock (info.SummonLock)
        {
            var card = info.CreatureCards.Values.FirstOrDefault(c => c.ItemId == info.MainSummonCardId && c.SummonHandle != 0);
            return card is null ? null : Array.Find(info.Summons, s => s.Handle == card.SummonHandle);
        }
    }

    private static SummonPresence LivingMainSummon(EffectSource source) =>
        MainSummonOf(source.Info) is { Hp: > 0 } summon ? summon : null;

    private SkillHit SacrificeSummon(GameClient master, SummonPresence summon, int hp)
    {
        var left = _creatures?.DamageSummon(master, summon.Handle, hp, byMonster: false) ?? summon.Hp;
        return new SkillHit(SkillHitType.Damage, summon.Handle, left, hp);
    }

    /// <summary>605: the creatures go back, and their master takes the states of the skill, or their form.</summary>
    private void FireUnsummonWithState(GameClient client, CastableBuffFields fields, int level, uint now)
    {
        var info = client.ConnectionInfo;
        var main = MainSummonOf(info);
        var (states, keeps) = SkillEffectRules.Unsummoning(fields);
        if (!keeps)
        {
            uint[] cards;
            lock (info.SummonLock)
                cards = info.CreatureCards.Values
                    .Where(c => c.ItemId != 0 && (c.ItemId == info.MainSummonCardId || c.ItemId == info.SubSummonCardId))
                    .Select(c => c.Handle).ToArray();
            foreach (var card in cards) _creatures?.Unsummon(client, card);
        }

        var end = unchecked(now + SkillEffectRules.LastingTicks(fields, level));
        var put = false;
        foreach (var state in states)
        {
            var form = main is not null && _stateCatalog.GetRule(state).EffectType == ChangingFormEffect;
            put |= ApplyState(client, state, fields.SkillId, BuffCurve.StateLevel(fields, level), now, end, info.CharacterHandle,
                value: form ? main.Entry.Code : 0, text: form ? $"{main.Entry.Name}|{main.Entry.Enhance}" : null);
        }

        if (put) SendStatRefresh(client, info);
    }

    // --------------------------------------------------------------------------------------------------- the hate

    /// <summary>900 to 904: hate drawn to somebody, or forgotten.</summary>
    private List<(long, SkillHit)> FireHate(EffectSource source, CastableBuffFields fields, int level, DamageTarget primary,
        GameActionPackets.SkillRequest request, uint now)
    {
        var hits = new List<(long, SkillHit)>();
        var chance = SkillEffectRules.HateChance(fields, level);
        var radius = SkillEffectRules.HateRadius(fields);
        switch (fields.EffectType)
        {
            case 900:
            {
                if (primary?.Monster is null) break;
                var added = _random.Next(100) < chance;
                if (added) AddHateFor(source.Unit, primary.Id, TauntOf(source, fields, level));
                hits.Add((primary.Id, SkillHit.Outcome(DamageHandle(source.Owner, primary.Id), added, SkillResultType.AddHate)));
                break;
            }

            case 901:
            {
                // The hate goes to the member of the party the spell is cast on, to the caster otherwise.
                var anchor = primary is null && request.Target != 0 ? SummonOrPlayerAnchor(source, request.Target) : null;
                var receiver = anchor is not null && SameParty(source.Owner, anchor.Owner) ? anchor : source.Unit;
                var (x, y) = primary is not null ? DamagePosition(primary, now) : (anchor ?? source.Unit).Position(now);
                foreach (var monster in MonstersAround(source, x, y, radius))
                {
                    var added = _random.Next(100) < chance;
                    if (added) AddHateFor(receiver, monster, TauntOf(source, fields, level));
                    hits.Add((monster, SkillHit.Outcome(DamageHandle(source.Owner, monster), added, SkillResultType.AddHate)));
                }

                break;
            }

            case 902:
            {
                if (primary?.Monster is null) break;
                var forgot = _random.Next(100) < chance;
                if (forgot) ForgetHate(source.Unit, primary.Id, SkillEffectRules.ForgottenHate(fields, level));
                hits.Add((primary.Id, SkillHit.Outcome(DamageHandle(source.Owner, primary.Id), forgot, SkillResultType.AddHate)));
                break;
            }

            case 903 or 904:
            {
                var forgotten = fields.EffectType == 903 ? source.Unit : SummonOrPlayerAnchor(source, request.Target);
                if (forgotten is null || forgotten.Hp <= 0) break;
                var (state, stateLevel, stateChance) = SkillEffectRules.HateState(fields, level);
                if (state > 0 && _random.Next(100) < stateChance
                    && ApplySupportState(forgotten, state, fields.SkillId, stateLevel, now,
                        unchecked(now + ServerClock.FromSeconds((decimal)Math.Max(0f,
                            SupportVar(fields, 15) + SupportVar(fields, 16) * level))), source.Handle))
                {
                    RefreshSupportStats(forgotten);
                }

                var (x, y) = forgotten.Position(now);
                foreach (var monster in MonstersAround(source, x, y, radius))
                {
                    var forgot = _random.Next(100) < chance;
                    if (forgot) ForgetHate(forgotten, monster, SkillEffectRules.ForgottenHate(fields, level));
                    hits.Add((monster, SkillHit.Outcome(DamageHandle(source.Owner, monster), forgot, SkillResultType.AddHate)));
                }

                break;
            }
        }

        return hits;
    }

    private int TauntOf(EffectSource source, CastableBuffFields fields, int level) =>
        HateFrom(CombatStatesOf(source), source, fields, (int)SkillEffectRules.TauntHate(fields, level));

    private SupportTarget SummonOrPlayerAnchor(EffectSource source, uint handle) =>
        handle == 0 || handle == source.Handle ? source.Unit : SupportAnchor(source.Owner, handle);

    private IEnumerable<long> MonstersAround(EffectSource source, float x, float y, float radius) =>
        _monsterState.WithinCurrentRange(x, y, radius).Where(m => m.Layer == source.Layer
            && _monsterState.IsAlive(m.InstanceId) && _monsterState.GetHp(m.InstanceId) > 0).Select(m => m.InstanceId).ToArray();

    private void AddHateFor(SupportTarget unit, long monster, int amount)
    {
        if (unit.Summon is { } summon) _monsterState.AddSummonHate(monster, unit.Owner, summon.Handle, amount);
        else _monsterState.AddHate(monster, unit.Owner, amount);
    }

    private void ForgetHate(SupportTarget unit, long monster, float percent)
    {
        if (unit.Summon is { } summon) _monsterState.ReduceSummonHate(monster, unit.Owner, summon.Handle, percent);
        else _monsterState.ReduceHate(monster, unit.Owner, percent);
    }

    // ------------------------------------------------------------------------------------------------ the dispels

    /// <summary>401, 402 and 30601: states taken off a unit, each one reported.</summary>
    private List<(long, SkillHit)> FireDispel(EffectSource source, CastableBuffFields fields, int level, DamageTarget enemy,
        GameActionPackets.SkillRequest request, uint now)
    {
        var hits = new List<(long, SkillHit)>();
        if (fields.EffectType == BuffCatalog.RemoveGoodStateEffect)
        {
            if (enemy is not null) RemoveGoodStates(source, fields, level, enemy, hits);
            return hits;
        }

        var target = SummonOrPlayerAnchor(source, request.Target);
        if (target is null || target.Hp <= 0) return hits;
        if (fields.EffectType == BuffCatalog.RemoveBadStateEffect)
        {
            RemoveBadStates(target, fields, level, hits);
            return hits;
        }

        var (chance, count, order, groups) = SkillEffectRules.GroupStatesRemoved(fields, level);
        if (_random.Next(100) >= chance || count <= 0) return hits;
        var held = StatesOf(target).Where(s =>
        {
            var rule = _stateCatalog.GetRule(s.StateId);
            return groups.Contains(rule.Group) && (rule.TimeType & StateTimeType.EraseOnDead) != 0;
        }).ToList();
        held = order switch
        {
            1 => held.OrderBy(s => unchecked((int)(s.EndTick - now))).ToList(),
            2 => held.OrderByDescending(s => unchecked((int)(s.EndTick - now))).ToList(),
            _ => held.OrderBy(_ => _random.Next(1 << 16)).ToList()
        };
        foreach (var state in held.Take(count)) TakeOff(target, state, hits);

        var end = unchecked(now + SkillEffectRules.LastingTicks(fields, level));
        var put = false;
        foreach (var state in SkillEffectRules.CleansingStates(fields))
            put |= ApplySupportState(target, state, fields.SkillId, BuffCurve.StateLevel(fields, level), now, end, source.Handle);
        if (put) RefreshSupportStats(target);
        return hits;
    }

    private void RemoveGoodStates(EffectSource source, CastableBuffFields fields, int level, DamageTarget target,
        List<(long, SkillHit)> hits)
    {
        var (chance, cap, states) = SkillEffectRules.GoodStatesRemoved(fields, level);
        if (_random.Next(100) >= chance) return;
        IReadOnlyList<ActiveBuff> held;
        if (target.Player is { } player) lock (player.ConnectionInfo.BuffLock) held = player.ConnectionInfo.ActiveBuffs.ToArray();
        else held = _monsterState.GetStates(target.Id);
        foreach (var state in held)
        {
            var rule = _stateCatalog.GetRule(state.StateId);
            if (rule.IsHarmful || rule.NotErasable || state.StateLevel > cap || states?.Contains(state.StateId) == false) continue;
            RemoveTargetState(source, target, state.StateId);
            hits.Add((target.Id, SkillHit.Outcome(DamageHandle(source.Owner, target.Id), true, SkillResultType.RemoveState)));
        }
    }

    /// <summary>
    /// <c>REMOVE_BAD_STATE_SKILL_FUNCTOR</c>: state var0, then var4..var8 until a zero, each removed when its level is at
    /// most var1 + var2 x level.
    /// </summary>
    private void RemoveBadStates(SupportTarget target, CastableBuffFields fields, int level, List<(long, SkillHit)> hits = null)
    {
        var cap = (int)(SupportVar(fields, 1) + SupportVar(fields, 2) * level);
        var codes = new HashSet<int> { (int)SupportVar(fields, 0) };
        for (var i = 4; i < 9 && SupportVar(fields, i) != 0; i++) codes.Add((int)SupportVar(fields, i));
        foreach (var state in StatesOf(target).Where(s => s.StateId > 0 && codes.Contains(s.StateId) && s.StateLevel <= cap))
            TakeOff(target, state, hits);
    }

    private static ActiveBuff[] StatesOf(SupportTarget target)
    {
        if (target.Summon is { } summon) lock (summon.BuffLock) return summon.ActiveBuffs.ToArray();
        var info = target.Owner.ConnectionInfo;
        lock (info.BuffLock) return info.ActiveBuffs.ToArray();
    }

    private void TakeOff(SupportTarget target, ActiveBuff state, List<(long, SkillHit)> hits)
    {
        if (target.Summon is { } summon)
        {
            lock (summon.BuffLock)
                if (!summon.ActiveBuffs.Remove(state)) return;
            SendToSelfAndWatchers(target.Owner, GameSkillPackets.BuildStateRemoval(target.Handle, state.StateHandle, (uint)state.StateId));
            RefreshSupportStats(target);
        }
        else
        {
            RemoveState(target.Owner, state.StateId);
        }

        hits?.Add((-1, SkillHit.Outcome(target.Handle, true, SkillResultType.RemoveState)));
    }

    // ------------------------------------------------------------------------------------------------ the corpses

    /// <summary>1001 blows a corpse up, 265 strikes around it, 511 feeds on it: whichever, it is gone.</summary>
    private List<(long, SkillHit)> FireCorpse(EffectSource source, CastableBuffFields fields, int level, long corpse, uint now)
    {
        var (x, y) = _monsterState.GetPosition(corpse);
        if (!_combatService.RemoveCorpse(corpse))
            return new List<(long, SkillHit)> { (corpse, SkillHit.Outcome(DamageHandle(source.Owner, corpse), false, SkillResultType.TargetDead)) };
        if (fields.EffectType == BuffCatalog.CorpseExplosionEffect)
            return Blow(source, fields with { ElementalType = SkillEffectRules.CorpseElement(fields) }, level, null, x, y, now);
        if (fields.EffectType == BuffCatalog.CorpseBlastEffect) return Blow(source, fields, level, null, x, y, now);

        var (pools, toSummon) = SkillEffectRules.CorpseAbsorbed(fields, level);
        var summon = toSummon ? LivingMainSummon(source) : null;
        var eater = summon is null ? source.Unit : new SupportTarget(source.Owner, summon);
        var (hp, mp) = Restore(eater, pools.Hp, pools.Mp);
        return new List<(long, SkillHit)>
            { (-1, new SkillHit(SkillHitType.AddHpMpSp, eater.Handle, hp, pools.Hp, IncMp: pools.Mp, TargetMp: mp)) };
    }

    // -------------------------------------------------------------------------------------------------- the traps

    private sealed class ActiveTrap
    {
        public required EffectSource Owner { get; init; }
        public required uint OwnerHandle { get; init; }
        public required byte Layer { get; init; }
        public required float X { get; init; }
        public required float Y { get; init; }
        public required SkillTrap Rule { get; init; }
        public required CastableBuffFields Fields { get; init; }
        public required GameActionPackets.SkillRequest Request { get; init; }
        public required int SkillLevel { get; init; }
        public required uint ExpiresAt { get; init; }
        public required uint NextLook { get; set; }
    }

    private const uint TrapLookInterval = 30;
    private readonly System.Threading.Lock _trapLock = new();
    private readonly List<ActiveTrap> _traps = new();

    /// <summary>Number of currently armed traps in the world (used by diagnostics and tests).</summary>
    public int ActiveTrapCount
    {
        get { lock (_trapLock) return _traps.Count; }
    }

    private void ClearTrapsFor(GameClient client)
    {
        lock (_trapLock) _traps.RemoveAll(t => ReferenceEquals(t.Owner.Owner, client));
    }

    /// <summary>A trap set at the caster's feet; the one it had set before is gone.</summary>
    private void PlaceTrap(EffectSource source, CastableBuffFields fields, int level, GameActionPackets.SkillRequest request, uint now)
    {
        var (x, y) = source.PositionAt(now);
        var rule = SkillEffectRules.Trap(fields, level);
        var trap = new ActiveTrap
        {
            Owner = source, OwnerHandle = source.Info.CharacterHandle, Layer = source.Layer, X = x, Y = y, Rule = rule,
            Fields = fields, Request = request with { X = x, Y = y }, SkillLevel = level,
            ExpiresAt = unchecked(now + rule.Lifetime), NextLook = now
        };
        lock (_trapLock)
        {
            _traps.RemoveAll(t => t.Owner.Handle == source.Handle && ReferenceEquals(t.Owner.Owner, source.Owner));
            _traps.Add(trap);
        }
    }

    /// <summary>Springs the traps an enemy walked into.</summary>
    public void ProcessTraps(uint now)
    {
        ActiveTrap[] looking;
        lock (_trapLock)
        {
            if (_traps.Count == 0) return;
            _traps.RemoveAll(t => unchecked((int)(now - t.ExpiresAt)) >= 0
                || t.Owner.Info.CharacterHandle != t.OwnerHandle || !t.Owner.IsAlive || t.Owner.Layer != t.Layer);
            looking = _traps.Where(t => unchecked((int)(now - t.NextLook)) >= 0).ToArray();
            foreach (var trap in looking) trap.NextLook = unchecked(now + TrapLookInterval);
        }

        foreach (var trap in looking)
        {
            if (EnemiesAround(trap.Owner, trap.Fields, trap.X, trap.Y, trap.Rule.TriggerRadius, now).Count == 0) continue;
            lock (_trapLock)
                if (!_traps.Remove(trap)) continue;
            _effects.Schedule(now, trap.Rule.Interval, trap.Rule.Blows, tick => Spring(trap, tick), null);
            _effects.Tick(now);
        }
    }

    private bool Spring(ActiveTrap trap, uint now)
    {
        var source = trap.Owner;
        if (source.Info.CharacterHandle != trap.OwnerHandle || source.Layer != trap.Layer) return false;
        var targets = EnemiesAround(source, trap.Fields, trap.X, trap.Y, trap.Rule.Radius, now);
        var damage = trap.Rule.Damage;
        // A lasting trap shares its damage once more targets stand in it than it was made for.
        if (trap.Rule.TargetMax > 0 && targets.Count > trap.Rule.TargetMax)
            damage = (int)(damage * trap.Rule.TargetMax / targets.Count);
        var hits = StrikeAll(source, trap.Fields, trap.SkillLevel, targets, damage, 1, now);
        SendDamageSkill(source.Owner, trap.Request, trap.Fields, -1, SkillPacketType.RegionFire, hits, casterUnit: source.Unit,
            radius: trap.Rule.Radius);
        return true;
    }

    // ------------------------------------------------------------------------------------------------- the chains

    /// <summary>
    /// A chain of blows (32061, 32062): the target of the spell, then one of those near the last one, a frame for each.
    /// <paramref name="send"/> receives the blow and the id of the target it leaps from, -1 for the caster.
    /// </summary>
    private void RunDamageChain(EffectSource source, CastableBuffFields fields, int level, DamageTarget first, uint now,
        Func<uint, bool> goesOn, Action<List<(long, SkillHit)>, long> send, Action complete)
    {
        var chain = SkillEffectRules.Chain(fields, level);
        var type = SkillAreaRules.IsMagical(fields.EffectType) ? SkillHitType.ChainMagicDamage : SkillHitType.ChainDamage;
        var struck = new HashSet<long>();
        var last = first;
        var hop = 0;
        _effects.Schedule(now, ChainHopTicks, chain.Count, tick =>
        {
            if (!goesOn(tick)) return false;
            var from = -1L;
            if (hop > 0)
            {
                var (cx, cy) = source.PositionAt(tick);
                var (lx, ly) = DamagePosition(last, tick);
                var next = SkillEffectRules.NextOfChain(chain, EnemiesAround(source, fields, cx, cy, chain.Radius, tick), last,
                    struck, t => t.Id, t => { var (x, y) = DamagePosition(t, tick); return CombatRange.Distance(lx, ly, x, y); },
                    t => (HpOf(t), MaxHpOf(t)), _random);
                if (next is null) return false;
                from = last.Id;
                last = next;
            }

            struck.Add(last.Id);
            var damage = BlowDamage(source, fields, level, null) * (1f + hop++ * chain.HopStep);
            var hits = new List<(long, SkillHit)>();
            StrikeOne(source, fields, level, last, damage, tick, hits, type);
            send(hits, from);
            return true;
        }, complete);
        _effects.Tick(now);
    }

    /// <summary>A chain of heals (32063): the target of the spell, then one of its friends near it.</summary>
    private void RunHealChain(EffectSource source, CastableBuffFields fields, int level, SupportTarget first, uint now,
        Func<uint, bool> goesOn, Func<SupportTarget, bool> allowed, Action<SkillHit, SupportTarget> send, Action complete)
    {
        var chain = SkillEffectRules.Chain(fields, level);
        var healed = new HashSet<uint>();
        var last = first;
        var hop = 0;
        _effects.Schedule(now, ChainHopTicks, chain.Count, tick =>
        {
            if (!goesOn(tick)) return false;
            var from = source.Handle;
            if (hop > 0)
            {
                var (cx, cy) = source.PositionAt(tick);
                var (lx, ly) = last.Position(tick);
                var near = SupportUnits(source.Owner).Where(t => t.Layer == source.Layer && t.Hp > 0 && allowed(t)
                    && (chain.Relation != 2 || SameParty(source.Owner, t.Owner))
                    && t.Position(tick) is var p && CombatRange.Distance(cx, cy, p.X, p.Y) <= chain.Radius)
                    .DistinctBy(t => t.Handle).ToList();
                var next = SkillEffectRules.NextOfChain(chain, near, last, healed, t => t.Handle,
                    t => { var (x, y) = t.Position(tick); return CombatRange.Distance(lx, ly, x, y); },
                    t => (t.Hp, MaxHpOf(t)), _random);
                if (next is null) return false;
                from = last.Handle;
                last = next;
            }
            else if (last.Hp <= 0)
            {
                return false;
            }

            healed.Add(last.Handle);
            var hit = HealSupport(source, last, fields, level, tick, null, scale: 1f + hop++ * chain.HopStep);
            NotifySkillHit(source.Actor, new Combat.CombatActor(last.Owner, last.Summon?.Handle ?? 0), fields);
            send(hit with { Type = SkillHitType.ChainHeal, From = from }, last);
            return true;
        }, complete);
        _effects.Tick(now);
    }

    private int MaxHpOf(SupportTarget unit) =>
        unit.Summon is { } summon ? SupportAmount(summon.Stats.MaxHp) : unit.Owner.ConnectionInfo.CharacterMaxHp;
}
