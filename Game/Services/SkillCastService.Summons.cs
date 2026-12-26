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

namespace Navislamia.Game.Services;

public partial class SkillCastService
{
    private sealed class SummonCast
    {
        public GameClient Master;
        public SummonPresence Actor;
        public CreatureCard Card;
        public PendingCast Cast;
        public DamageTarget DamageTarget;
        public int TargetLife;
        public bool Started;
        public bool GroundCreated;
        public float GroundX, GroundY, GroundMagic;
        public uint GroundStart;
        public uint FiredAt;
        public RushPlan Rush;
        public bool Ran;
    }

    private readonly System.Threading.Lock _summonCastGate = new();
    private readonly Dictionary<(GameClient, uint), SummonCast> _summonCasts = new();

    private bool SummonCasterAlive(SummonCast cast)
    {
        if (cast.Master.ConnectionInfo.CharacterHandle == 0 || cast.Master.ConnectionInfo.CharacterHp <= 0
            || cast.Actor.Hp <= 0 || cast.Master.ConnectionInfo.RideHandle == cast.Actor.Handle
            || cast.Actor.Layer != cast.Master.ConnectionInfo.Layer
            || !cast.Master.ConnectionInfo.Summons.Any(s => ReferenceEquals(s, cast.Actor))) return false;
        lock (_lock) return _clients.Contains(cast.Master);
    }

    private bool SummonTargetAllowed(GameClient master, SummonPresence actor, SupportTarget target, CastableBuffFields fields)
    {
        if (target.Hp <= 0 || target.Layer != actor.Layer || _combatService.ArePlayerEnemies(master, target.Owner)) return false;
        if (target.Summon is null ? !fields.UseOnCharacter : !fields.UseOnSummon) return false;
        return target.Handle == actor.Handle ? fields.UseOnSelf
            : SameParty(master, target.Owner) ? fields.UseOnParty : fields.UseOnNeutral;
    }

    private bool SummonCanCast(SummonPresence actor, CastableBuffFields fields)
    {
        var family = fields.IsSpellAct ? Combat.ActionBlock.Magic : Combat.ActionBlock.Skill;
        lock (actor.BuffLock) return (Combat.Restraint.Of(_stateCatalog, actor.ActiveBuffs, ServerClock.Now) & family) == 0;
    }

    private SupportTarget SummonAnchor(GameClient master, SummonPresence actor, uint handle) =>
        handle == 0 || handle == actor.Handle ? new SupportTarget(master, actor) : SupportAnchor(master, handle);

    private bool SummonRange(SummonCast cast, uint now)
    {
        var f = cast.Cast.Fields;
        var p = cast.Actor.PositionAt(now);
        var size = _creatures?.TryGetSummonTarget(cast.Master, cast.Actor.Handle, out var summon) == true
            ? CombatRange.UnitSize(summon.Size, summon.Scale) : CombatRange.PlayerUnitSize;
        if (f.RequiredTarget is 0 or 2 && SkillAreaRules.IsArea(f.EffectType))
            return f.RequiredTarget == 0 || SkillCastRangeRules.GroundInRange(f.CastRange, cast.Actor.Stats.AttackRange,
                CombatRange.Distance(p.X, p.Y, cast.Cast.Request.X, cast.Cast.Request.Y));
        var target = cast.DamageTarget;
        var q = target is not null ? DamagePosition(target, now)
            : SummonAnchor(cast.Master, cast.Actor, cast.Cast.Request.Target)?.Position(now) ?? p;
        var targetSize = target?.Monster is { } monster ? CombatRange.UnitSize(monster.Size, monster.Scale) : CombatRange.PlayerUnitSize;
        return SkillCastRangeRules.InRange(f.CastRange, cast.Actor.Stats.AttackRange, CombatRange.Distance(p.X, p.Y, q.X, q.Y),
            size, targetSize, target?.Monster is not null && _monsterState.IsMoving(target.Id));
    }

    private void CastSummon(GameClient master, GameActionPackets.SkillRequest request, ItemCost judged = null)
    {
        var info = master.ConnectionInfo; var now = ServerClock.Now;
        var actor = Array.Find(info.Summons, s => s.Handle == request.Caster);
        void Fail(ResultCode code) => master.Connection.Send(GameSkillPackets.BuildSkill(request.SkillId, request.SkillLevel,
            request.Caster, request.Target, request.X, request.Y, request.Z, (byte)request.Layer, SkillPacketType.Casting,
            0, 0, actor?.Hp ?? 0, actor?.Mp ?? 0, errorCode: (ushort)code));
        // onSkill: a dead master's request is dropped; a caster that is not one of its summons does not exist.
        if (info.CharacterHp <= 0) return;
        if (actor is null) { Fail(ResultCode.NotExist); return; }
        CreatureCard card;
        lock (info.SummonLock) card = info.CreatureCards.Values.FirstOrDefault(c => c.SummonHandle == actor.Handle);
        if (card is null || !_catalog.TryGet(request.SkillId, out var fields)) { Fail(ResultCode.AccessDenied); return; }
        byte learned;
        lock (info.SummonLock) learned = card.Skills.GetValueOrDefault(request.SkillId);
        if (learned == 0) { Fail(ResultCode.AccessDenied); return; }
        // onSkill: a level outside 1..learned is brought back to the learned one.
        var level = request.SkillLevel >= 1 && request.SkillLevel <= learned ? request.SkillLevel : learned;
        request = request with { SkillLevel = level };
        if (card.Level < fields.RequiredLevel) { Fail(ResultCode.NotActable); return; }
        if (request.Layer != actor.Layer || !float.IsFinite(request.X) || !float.IsFinite(request.Y) || !float.IsFinite(request.Z))
        { Fail(ResultCode.InvalidArgument); return; }
        if (fields.Kind is SkillCastKind.Summon or SkillCastKind.Unsummon or SkillCastKind.Taming or SkillCastKind.ActivateProp
            or SkillCastKind.PropHeal or SkillCastKind.UnsummonWithState or SkillCastKind.StateByItem
            or SkillCastKind.RespawnMonster or SkillCastKind.Energy or SkillCastKind.InstanceGame or SkillCastKind.Return)
        { Fail(ResultCode.AccessDenied); return; }
        var price = _costs is null ? null : BagCost(fields, level);
        if (price is not null && judged is null) { _ = CastPaidSummonAsync(master, request, price, Fail); return; }
        if (fields.Target == 101) request = request with { Target = info.CharacterHandle };
        if (fields.Target is 21 or 32 or 45 or 51 or 102) request = request with { Target = actor.Handle };
        var boost = BoostOf(ActiveStatesOf(actor), fields);
        var fullDelay = BuffCurve.CastDelayTicks(fields, level);
        var castDelay = (uint)(CastDelay(fullDelay, actor.Stats?.CastingSpeed ?? 100f) * boost.CastingOf(fullDelay));
        var cost = BoostedCost(MpCost(fields, level, actor.Mp), boost);
        var pending = new SummonCast
        {
            Master = master,
            Actor = actor,
            Card = card,
            Cast = new PendingCast(request, fields, level, -1, now, unchecked(now + castDelay)).Costing(price)
        };
        if (!SummonCasterAlive(pending) || !SummonCanCast(actor, fields)
            || !HoldsTheState(actor.BuffLock, actor.ActiveBuffs, fields)) { Fail(ResultCode.NotActable); return; }
        var offensive = fields.Kind is SkillCastKind.PhysicalAttack or SkillCastKind.MagicAttack or SkillCastKind.Debuff
                or SkillCastKind.CastingCancel
            || (fields.Kind == SkillCastKind.Hate && fields.EffectType is 900 or 902)
            || (fields.Kind == SkillCastKind.RemoveBadState && fields.EffectType == BuffCatalog.RemoveGoodStateEffect);
        var needsNoTarget = fields.Kind is SkillCastKind.CreateItem or SkillCastKind.Lotto or SkillCastKind.Trap
            || (fields.Kind == SkillCastKind.Hate && fields.EffectType is 901 or 903)
            || (IsAreaDebuff(fields) && fields.RequiredTarget is 0 or 2);
        if (fields.Kind == SkillCastKind.Corpse)
        {
            if (!info.TryResolveMonster(request.Target, out var id) || !_monsterState.TryGetInstance(id, out var corpse))
            { Fail(ResultCode.NotExist); return; }
            if (corpse.Layer != actor.Layer || _monsterState.IsAlive(id)) { Fail(ResultCode.NotActable); return; }
            pending.DamageTarget = new DamageTarget(id, corpse);
        }
        else if (offensive && !needsNoTarget && !(SkillAreaRules.IsArea(fields.EffectType) && fields.RequiredTarget is 0 or 2))
        {
            if (info.TryResolveMonster(request.Target, out var id) && _monsterState.TryGetInstance(id, out var monster))
            {
                if (monster.Layer != actor.Layer || !MonsterCanBeHit(master, id))
                { Fail(ResultCode.NotActable); return; }
                pending.DamageTarget = new DamageTarget(id, monster); pending.TargetLife = _monsterState.LifeVersion(id);
            }
            else if (TryHostilePlayer(master, request.Target, fields, out var player, out var error))
                pending.DamageTarget = new DamageTarget(PlayerTargetId(request.Target), Player: player);
            else { Fail(error); return; }
        }
        else if (!offensive && !needsNoTarget)
        {
            if (fields.Kind == SkillCastKind.Resurrection)
            {
                if (!TryResolveDeadPlayer(info, request.Target, out _, out var error)) { Fail(error); return; }
                var target = SupportAnchor(master, request.Target);
                if (target is null || target.Layer != actor.Layer || !fields.UseOnCharacter
                    || _combatService.ArePlayerEnemies(master, target.Owner)
                    || !(SameParty(master, target.Owner) ? fields.UseOnParty : fields.UseOnNeutral))
                { Fail(ResultCode.NotActable); return; }
            }
            else if (fields.Kind == SkillCastKind.RemoveBadState)
            {
                var anchor = SummonAnchor(master, actor, request.Target);
                if (anchor is null || anchor.Hp <= 0 || anchor.Layer != actor.Layer) { Fail(ResultCode.NotActable); return; }
            }
            else
            {
                var anchor = SummonAnchor(master, actor, request.Target);
                if (anchor is null || (fields.Target is 21 or 32 or 45 or 51 or 102
                    ? anchor.Hp <= 0 || anchor.Layer != actor.Layer || _combatService.ArePlayerEnemies(master, anchor.Owner)
                    : !SummonTargetAllowed(master, actor, anchor, fields))) { Fail(ResultCode.NotActable); return; }
                if (fields.Target is 21 or 32 or 51 && !SameParty(master, anchor.Owner)) { Fail(ResultCode.NotOwn); return; }
            }
        }
        if (!SummonRange(pending, now)) { Fail(ResultCode.TooFar); return; }
        var needs = CheckEffect(new EffectSource(master, actor, card), fields, level, pending.DamageTarget, now);
        if (needs != ResultCode.Success) { Fail(needs); return; }
        lock (_summonCastGate)
        {
            if (_summonCasts.ContainsKey((master, actor.Handle))) { Fail(ResultCode.NotActable); return; }
            lock (info.SummonLock)
                lock (actor.BuffLock)
                {
                    if (card.SkillCooldowns.TryGetValue(request.SkillId, out var ready) && unchecked((int)(now - ready)) < 0
                        || card.CommonSkillReady != 0 && unchecked((int)(now - card.CommonSkillReady)) < 0)
                    { Fail(ResultCode.CoolTime); return; }
                    if (HpCost(fields, level, (long)(actor.Stats?.MaxHp ?? 0)) is > 0 and var hp && actor.Hp - 1 < hp)
                    { Fail(ResultCode.NotEnoughHP); return; }
                    if (!actor.Vitals.TrySpendMp(cost)) { Fail(ResultCode.NotEnoughMP); return; }
                }
            _summonCasts.Add((master, actor.Handle), pending);
        }
        SpendNeededState(master, actor, fields);
        _creatures?.SummonAttack(master, actor.Handle, 0);
        SaveSummonCastVitals(pending);
        SendSummonSkill(pending, SkillPacketType.Casting, mpCost: cost, delay: castDelay);
        if (fields is { IsHarmful: true, IsSpellAct: true } && pending.DamageTarget is { Player: null, Id: >= 0 } spellbound)
            _monsterState.AnswerCast(spellbound.Id, master, actor.Handle);
        if (pending.Cast.FireTick == now) FireSummon(pending, now);
    }

    private void ProcessSummonCasts(uint now)
    {
        SummonCast[] casts; lock (_summonCastGate) casts = _summonCasts.Values.ToArray();
        foreach (var cast in casts)
        {
            if (!SummonCasterAlive(cast)) { CancelSummonCast(cast.Master, cast.Actor.Handle, true); continue; }
            if (!cast.Started && unchecked((int)(now - cast.Cast.FireTick)) >= 0)
                try { FireSummon(cast, now); }
                catch (Exception exception)
                {
                    _logger.Error(exception, "Summon skill {skillId} failed for {clientTag}", cast.Cast.Request.SkillId, cast.Master.ClientTag);
                    CancelSummonCast(cast.Master, cast.Actor.Handle, true);
                }
        }
    }

    private void FireSummon(SummonCast cast, uint now)
    {
        lock (_summonCastGate)
        {
            if (cast.Started || !_summonCasts.TryGetValue((cast.Master, cast.Actor.Handle), out var active) || !ReferenceEquals(active, cast)) return;
            cast.Started = true;
        }
        var fields = cast.Cast.Fields;
        if (!SummonCasterAlive(cast) || !SummonCanCast(cast.Actor, cast.Cast.Fields) || !SummonRange(cast, now))
        { CancelSummonCast(cast.Master, cast.Actor.Handle, true); return; }
        if (cast.Cast.Cost is not null) { _ = FirePaidSummonAsync(cast, now); return; }
        FireSummonEffect(cast, now);
    }

    private void FireSummonEffect(SummonCast cast, uint now)
    {
        var fields = cast.Cast.Fields;
        if (HpCost(fields, cast.Cast.SkillLevel, (long)(cast.Actor.Stats?.MaxHp ?? 0)) is > 0 and var hpCost)
        {
            cast.Actor.Vitals.Change((hp, mp) => (AfterHpCost(hp, hpCost), mp));
            SaveSummonCastVitals(cast);
        }

        // Arm cooldowns when the skill actually fires (not at cast start), so cancelled casts never lock the
        // skill and TS_SC_SKILL_LIST reports the full cooldown duration after the cast bar completes.
        var cooldownTicks = Cooldown(BuffCurve.CooldownTicks(fields, cast.Cast.SkillLevel), cast.Actor.Stats?.CoolTimeSpeed ?? 100f,
            BoostOf(ActiveStatesOf(cast.Actor), fields).Cooldown);
        var commonTicks = BuffCurve.CommonDelayTicks(fields);
        lock (cast.Master.ConnectionInfo.SummonLock)
        {
            if (cooldownTicks > 0)
            {
                cast.Card.SkillCooldowns[cast.Cast.Request.SkillId] = unchecked(now + cooldownTicks);
                cast.Card.SkillCooldownDurations[cast.Cast.Request.SkillId] = cooldownTicks;
            }
            if (commonTicks > 0)
            {
                cast.Card.CommonSkillReady = unchecked(now + commonTicks);
            }
        }
        cast.FiredAt = now;
        var source = new EffectSource(cast.Master, cast.Actor, cast.Card);
        Reveal(source.Unit);
        var exhausted = ExhaustedBy(source, fields, cast.Cast.SkillLevel);
        if (LandSummonEffect(cast, source, now))
        {
            Exhaust(source.Unit, exhausted);
        }
    }

    /// <summary>The effect of the creature's spell; false when the cast was cancelled instead.</summary>
    private bool LandSummonEffect(SummonCast cast, EffectSource source, uint now)
    {
        var fields = cast.Cast.Fields;
        var level = cast.Cast.SkillLevel;
        if (fields.Kind is SkillCastKind.PhysicalAttack or SkillCastKind.MagicAttack)
        {
            if (SkillEffectRules.IsChain(fields.EffectType))
            {
                var leapt = false;
                RunDamageChain(source, fields, level, cast.DamageTarget, now, _ =>
                {
                    // The chain goes on after its first target died: only its caster has to stand.
                    if (!IsCurrent(cast) || !SummonCasterAlive(cast) || !leapt && !SummonTargetStands(cast)) return false;
                    return leapt = true;
                }, (struck, from) => SendSummonSkill(cast, SkillPacketType.Fire, struck, multiple: true, chainFrom: from,
                    targetId: struck[0].Item1), () => CompleteSummonCast(cast));
                return true;
            }

            if (SkillAreaRules.IsRush(fields.EffectType))
            {
                cast.Rush = PlanRush(source, fields, cast.DamageTarget, now);
                _effects.Schedule(now, cast.Rush?.Ticks ?? 1u, 2, tick => FireSummonRush(cast, source, tick),
                    () => CompleteSummonCast(cast));
                _effects.Tick(now); return true;
            }

            var count = SkillAreaRules.FireCount(fields, cast.Cast.SkillLevel);
            if (fields.EffectType == 271)
            {
                var p = cast.Actor.PositionAt(now);
                var q = cast.DamageTarget is { } target ? DamagePosition(target, now)
                    : fields.RequiredTarget == 0 ? p : (cast.Cast.Request.X, cast.Cast.Request.Y);
                cast.GroundX = q.Item1; cast.GroundY = q.Item2; cast.GroundMagic = cast.Actor.Stats.MagicPoint * BoostOf(source, fields).Magic;
            }
            _effects.Schedule(now, SkillAreaRules.Interval(fields),
                SkillAreaRules.IsSequential(fields.EffectType) || fields.EffectType == 271 ? count : 1,
                tick => FireSummonDamage(cast, tick, count), () => CompleteSummonCast(cast));
            _effects.Tick(now); return true;
        }
        var hits = new List<(long Id, SkillHit Hit)>();
        if (fields.Kind is SkillCastKind.Heal or SkillCastKind.Buff or SkillCastKind.Aura)
        {
            var anchor = SummonAnchor(cast.Master, cast.Actor, cast.Cast.Request.Target);
            if (anchor is null || anchor.Hp <= 0 || anchor.Layer != cast.Actor.Layer
                || _combatService.ArePlayerEnemies(cast.Master, anchor.Owner)
                || fields.Target is 21 or 32 or 51 && !SameParty(cast.Master, anchor.Owner))
            { CancelSummonCast(cast.Master, cast.Actor.Handle, true); return false; }
        }
        switch (fields.Kind)
        {
            case SkillCastKind.CreateItem:
                FireCreateItem(cast.Master, fields);
                break;
            case SkillCastKind.Lotto:
                FireLotto(cast.Master, fields, level);
                break;
            case SkillCastKind.Hate:
                hits = FireHate(source, fields, level, cast.DamageTarget, cast.Cast.Request, now);
                break;
            case SkillCastKind.RemoveBadState:
                hits = FireDispel(source, fields, level, cast.DamageTarget, cast.Cast.Request, now);
                break;
            case SkillCastKind.CastingCancel:
                if (!SummonTargetStands(cast)) { CancelSummonCast(cast.Master, cast.Actor.Handle, true); return false; }
                hits = FireCastBreaker(source, fields, level, cast.DamageTarget, now);
                break;
            case SkillCastKind.Corpse:
                hits = FireCorpse(source, fields, level, cast.DamageTarget.Id, now);
                break;
            case SkillCastKind.Trap:
                PlaceTrap(source, fields, level, cast.Cast.Request, now);
                break;
            case SkillCastKind.Debuff:
                if (!IsAreaDebuff(fields) && !SummonTargetStands(cast))
                { CancelSummonCast(cast.Master, cast.Actor.Handle, true); return false; }
                hits = FireDebuff(source, fields, level, cast.DamageTarget, cast.Cast.Request, now);
                break;
            case SkillCastKind.Resurrection:
                var hit = ResurrectPlayer(fields, level, cast.Cast.Request.Target);
                if (hit is null) { CancelSummonCast(cast.Master, cast.Actor.Handle, true); return false; }
                hits.Add((-1, hit.Value));
                break;
            case SkillCastKind.Aura:
                var turnedOn = ToggleSummonAura(cast, now);
                hits.Add((-1, SkillHit.Outcome(cast.Actor.Handle, true,
                    turnedOn ? SkillResultType.TurnOn : SkillResultType.TurnOff)));
                break;
            case SkillCastKind.Heal when fields.EffectType == BuffCatalog.RegionHealGroundEffect:
                SendSummonSkill(cast, SkillPacketType.Fire);
                RunHealingGround(source, fields, level, cast.Cast.Request, now,
                    t => SummonTargetAllowed(cast.Master, cast.Actor, t, fields), (healed, _, x, y) =>
                        SendSummonSkill(cast, SkillPacketType.RegionFire, healed.Select(h => (-1L, h)).ToList(), at: (x, y)));
                CompleteSummonCast(cast);
                return true;
            case SkillCastKind.Heal when fields.EffectType == BuffCatalog.ChainHealEffect:
                RunHealChain(source, fields, level, SummonAnchor(cast.Master, cast.Actor, cast.Cast.Request.Target), now,
                    _ => IsCurrent(cast) && SummonCasterAlive(cast), t => SummonTargetAllowed(cast.Master, cast.Actor, t, fields),
                    (healed, target) => SendSummonSkill(cast, SkillPacketType.Fire, new[] { (-1L, healed) }, multiple: true,
                        target: target.Handle), () => CompleteSummonCast(cast));
                return true;
            case SkillCastKind.Heal:
            case SkillCastKind.Buff:
                hits.AddRange(ApplySupportEffects(source, SummonSupportTargets(cast, now), fields, level, now)
                    .Select(h => (-1L, h)));
                break;
            default:
                _logger.Error("Summon skill {skillId} has unhandled kind {kind}", fields.SkillId, fields.Kind);
                break;
        }

        SendSummonSkill(cast, SkillPacketType.Fire, hits);
        CompleteSummonCast(cast);
        return true;
    }

    private bool IsCurrent(SummonCast cast)
    {
        lock (_summonCastGate)
            return _summonCasts.TryGetValue((cast.Master, cast.Actor.Handle), out var active) && ReferenceEquals(active, cast);
    }

    /// <summary>The target of the cast is still the one it was aimed at, and alive.</summary>
    private bool SummonTargetStands(SummonCast cast) => cast.DamageTarget is { } target
        && DamageTargetAlive(cast.Master, cast.Cast.Fields, target)
        && (target.Monster is null || _monsterState.LifeVersion(target.Id) == cast.TargetLife);

    /// <summary>The run of the creature, then the blow where it ends.</summary>
    private bool FireSummonRush(SummonCast cast, EffectSource source, uint now)
    {
        if (!IsCurrent(cast) || !SummonCasterAlive(cast) || !SummonTargetStands(cast)) return false;
        if (!cast.Ran)
        {
            cast.Ran = true;
            SendSummonSkill(cast, SkillPacketType.Fire, new[] { (-1L, StartRush(source, cast.Rush, now)) }, multiple: true);
            return cast.Rush is not null;
        }

        EndRush(source, cast.Rush, now);
        var (x, y) = DamagePosition(cast.DamageTarget, now);
        SendSummonSkill(cast, SkillPacketType.Fire, Blow(source, cast.Cast.Fields, cast.Cast.SkillLevel, cast.DamageTarget, x, y,
            now, extra: cast.Rush.Damage), multiple: true);
        return true;
    }

    private SupportTarget[] SummonSupportTargets(SummonCast cast, uint now)
    {
        var f = cast.Cast.Fields; var anchor = SummonAnchor(cast.Master, cast.Actor, cast.Cast.Request.Target);
        if (anchor is null) return Array.Empty<SupportTarget>();
        var all = SupportUnits(cast.Master);
        var area = IsRegionHeal(f) || SkillEffectRules.IsStateRegion(f.EffectType) || f.Target is 2 or 3 or 4 or 6 or 21 or 32 or 45 or 51;
        all = f.Target switch
        {
            21 => all.Where(t => t.Summon is null && SameParty(cast.Master, t.Owner)),
            32 => all.Where(t => t.Summon is not null && SameParty(cast.Master, t.Owner)),
            51 => all.Where(t => SameParty(cast.Master, t.Owner)),
            45 => all.Where(t => ReferenceEquals(t.Owner, cast.Master)),
            101 => new[] { new SupportTarget(cast.Master) },
            102 => all.Where(t => t.Handle == cast.Actor.Handle || t.Handle == cast.Master.ConnectionInfo.CharacterHandle),
            _ => area ? all : new[] { anchor }
        };
        var center = f.Target is 21 or 32 or 45 or 51 ? cast.Actor.PositionAt(now) : anchor.Position(now);
        if (area) all = all.Where(t => { var p = t.Position(now); return CombatRange.Distance(center.X, center.Y, p.X, p.Y) <= SupportRadius(f); });
        if (f.Target is 3 or 6) all = all.Where(t => t.Handle != cast.Actor.Handle);
        if (IsRegionHeal(f))
        {
            if (SupportVar(f, 11) == 2) all = all.Where(t => SameParty(cast.Master, t.Owner));
            if (SupportVar(f, 11) == 3) return Array.Empty<SupportTarget>();
            if (f.EffectType == 508 && SupportVar(f, 12) == 1) all = all.Where(t => t.Summon is null);
            if (f.EffectType == 508 && SupportVar(f, 12) == 2) all = all.Where(t => t.Summon is not null);
        }
        else if (SkillEffectRules.IsStateRegion(f.EffectType) && SkillEffectRules.StateRegion(f).Relation == 2)
        {
            all = all.Where(t => SameParty(cast.Master, t.Owner));
        }

        return all.Where(t => SummonTargetAllowed(cast.Master, cast.Actor, t, f)).DistinctBy(t => t.Handle).ToArray();
    }

    private bool FireSummonDamage(SummonCast cast, uint now, int count)
    {
        if (!cast.GroundCreated && !IsCurrent(cast) || !SummonCasterAlive(cast)) return false;
        var f = cast.Cast.Fields; var primary = cast.DamageTarget;
        if (cast.GroundCreated && unchecked((int)(now - cast.GroundStart)) > SkillAreaRules.Duration(f, cast.Cast.SkillLevel)) return false;
        if (f.EffectType != 271 && primary is not null && !SummonTargetStands(cast)) return false;
        var p = cast.Actor.PositionAt(now);
        var q = f.EffectType == 271 ? (X: cast.GroundX, Y: cast.GroundY) : primary is not null ? DamagePosition(primary, now)
            : f.RequiredTarget == 0 ? p : (cast.Cast.Request.X, cast.Cast.Request.Y);
        if (f.EffectType == 271 && !cast.GroundCreated)
        {
            cast.GroundCreated = true;
            cast.GroundStart = now;
            _effects.Track(new GroundSkillProp(cast.GroundX, cast.GroundY, cast.Cast.Request.Z, cast.Actor.Layer,
                now, SkillAreaRules.Duration(f, cast.Cast.SkillLevel), f.SkillId,
                () => _players?.Registry.Clients ?? new[] { cast.Master },
                recipient => ReferenceEquals(recipient, cast.Master) || SeesPlayer(recipient, cast.Master) ? cast.Actor.Handle : 0,
                () => SummonCasterAlive(cast)), now);
            SendSummonSkill(cast, SkillPacketType.Fire);
            CompleteSummonCast(cast);
        }
        var hits = Blow(new EffectSource(cast.Master, cast.Actor, cast.Card), f, cast.Cast.SkillLevel,
            f.EffectType == 271 ? null : primary, q.X, q.Y, now, f.EffectType == 271 ? cast.GroundMagic : null);
        SendSummonSkill(cast, f.EffectType == 271 ? SkillPacketType.RegionFire : SkillPacketType.Fire, hits,
            fireCount: (byte)(SkillAreaRules.IsAtOnceMultiple(f.EffectType) ? count : 1));
        return true;
    }

    private void CompleteSummonCast(SummonCast cast)
    {
        lock (_summonCastGate)
        {
            if (!_summonCasts.TryGetValue((cast.Master, cast.Actor.Handle), out var active) || !ReferenceEquals(active, cast)) return;
            _summonCasts.Remove((cast.Master, cast.Actor.Handle));
        }
        if (SummonCasterAlive(cast)) SendSummonSkill(cast, SkillPacketType.Complete);
        uint cooldown; uint total; byte learned;
        lock (cast.Master.ConnectionInfo.SummonLock)
        {
            total = cast.Card.SkillCooldownDurations.GetValueOrDefault(cast.Cast.Request.SkillId);
            var ready = cast.Card.SkillCooldowns.GetValueOrDefault(cast.Cast.Request.SkillId);
            var referenceTick = cast.FiredAt != 0 ? cast.FiredAt : ServerClock.Now;
            cooldown = total == 0 ? 0u : (uint)Math.Clamp(unchecked((int)(ready - referenceTick)), 0, (int)total);
            learned = cast.Card.Skills.GetValueOrDefault(cast.Cast.Request.SkillId);
        }
        cast.Master.Connection.Send(GameCharacterPackets.BuildSkillList(cast.Actor.Handle,
            new[] { new SkillListEntry(cast.Cast.Request.SkillId, learned, total, cooldown) }));
    }

    private void SaveSummonCastVitals(SummonCast cast) =>
        _creatures?.ShowSummonVitals(cast.Master, cast.Card);

    private void SendSummonSkill(SummonCast cast, SkillPacketType type, IReadOnlyList<(long Id, SkillHit Hit)> hits = null,
        int mpCost = 0, uint delay = 0, byte fireCount = 1, bool? multiple = null, long chainFrom = -1, long targetId = -1,
        uint target = 0, (float X, float Y)? at = null)
    {
        if (type == SkillPacketType.Complete) _ethereal?.SkillUsed(cast.Master, cast.Card);
        var request = cast.Cast.Request; var f = cast.Cast.Fields;
        byte[] Frame(GameClient observer)
        {
            var from = chainFrom == -1 ? 0 : DamageHandle(observer, chainFrom);
            var mapped = (hits ?? Array.Empty<(long, SkillHit)>()).Select(h => h.Id == -1 ? h.Hit
                    : h.Hit with { TargetHandle = DamageHandle(observer, h.Id) }).Where(h => h.TargetHandle != 0)
                .Select(h => h.Type is SkillHitType.ChainDamage or SkillHitType.ChainMagicDamage
                    ? h with { From = from == 0 ? cast.Actor.Handle : from } : h).ToArray();
            var aimed = target != 0 ? target : targetId != -1 ? DamageHandle(observer, targetId)
                : cast.DamageTarget is { } t ? DamageHandle(observer, t.Id) : request.Target == 0 ? cast.Actor.Handle : request.Target;
            var (x, y) = at ?? (cast.GroundCreated ? (cast.GroundX, cast.GroundY) : (request.X, request.Y));
            return GameSkillPackets.BuildSkill(request.SkillId, request.SkillLevel, cast.Actor.Handle, aimed, x, y,
                request.Z, (byte)request.Layer, type, 0, mpCost, cast.Actor.Hp, cast.Actor.Mp,
                castDelayTicks: delay, hits: mapped, multiple: multiple ?? SkillAreaRules.IsSequential(f.EffectType),
                range: SkillAreaRules.IsArea(f.EffectType)
                    ? SkillAreaRules.Area(f, cast.Cast.SkillLevel).Radius : SupportRadius(f), fireCount: fireCount);
        }
        cast.Master.Connection.Send(Frame(cast.Master));
        foreach (var observer in _players?.Observers(cast.Master) ?? Array.Empty<GameClient>())
            if (observer.ConnectionInfo.Layer == cast.Actor.Layer) observer.Connection.Send(Frame(observer));
    }

    public bool CancelSummonCast(GameClient client, uint handle, bool force = false)
    {
        SummonCast cast;
        lock (_summonCastGate)
        {
            if (!_summonCasts.TryGetValue((client, handle), out cast) || !force && !cast.Cast.Fields.Cancelable) return false;
            _summonCasts.Remove((client, handle));
        }
        SendSummonSkill(cast, SkillPacketType.Cancel); return true;
    }

    private void CancelAllSummonCasts(GameClient client)
    {
        uint[] handles; lock (_summonCastGate) handles = _summonCasts.Keys.Where(k => ReferenceEquals(k.Item1, client)).Select(k => k.Item2).ToArray();
        foreach (var handle in handles) CancelSummonCast(client, handle, true);
        foreach (var summon in client.ConnectionInfo.Summons) ForgetSummonCaster(client, summon.Handle);
    }

    public void OnSummonCasterDamaged(GameClient client, uint handle, int damage)
    {
        lock (_summonCastGate)
        {
            if (!_summonCasts.TryGetValue((client, handle), out var cast) || cast.Started) return;
            var disturbance = CastRules.DamageDisturbance(cast.Cast.Fields.CastingType, cast.Cast.Fields.CastingLevel,
                damage, (int)cast.Actor.Stats.MaxHp, (int)cast.Actor.Stats.CastingSpeed);
            if (disturbance <= 0) return;
            if (cast.Cast.Fields.CastingType == CastRules.Breakable)
            { if (_random.Next(100) < disturbance) CancelSummonCast(client, handle, true); }
            else
            {
                cast.Cast.FireTick = unchecked(cast.Cast.FireTick + (uint)disturbance);
                var request = cast.Cast.Request;
                client.Connection.Send(GameSkillPackets.BuildSkill(request.SkillId, request.SkillLevel, handle, request.Target,
                    request.X, request.Y, request.Z, (byte)request.Layer, SkillPacketType.CastingUpdate, 0, 0,
                    cast.Actor.Hp, cast.Actor.Mp, unchecked(cast.Cast.FireTick - cast.Cast.StartTick), 0));
            }
        }
    }
}
