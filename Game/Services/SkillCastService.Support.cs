using System;
using System.Collections.Generic;
using System.Linq;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Buffs;
using Navislamia.Game.Services.Casting;

namespace Navislamia.Game.Services;

public partial class SkillCastService
{
    private sealed record SupportTarget(GameClient Owner, SummonPresence Summon = null)
    {
        public uint Handle => Summon?.Handle ?? Owner.ConnectionInfo.CharacterHandle;
        public byte Layer => Summon?.Layer ?? Owner.ConnectionInfo.Layer;
        public Combat.Vitals Vitals => Summon?.Vitals ?? Owner.ConnectionInfo.Vitals;
        public int Hp => Vitals.Hp;
        public (float X, float Y) Position(uint now) => Summon is { } s ? s.PositionAt(now) : Owner.ConnectionInfo.PositionAt(now);
    }

    private static bool IsSupport(CastableBuffFields fields) => fields.Kind is SkillCastKind.Buff or SkillCastKind.Heal;
    private static bool IsRegionHeal(CastableBuffFields fields) => fields.EffectType is 508 or 521 or 522;
    private static float SupportRadius(CastableBuffFields fields) => Math.Max(0, fields.EffectType switch
    {
        _ when IsRegionHeal(fields) => SupportVar(fields, 10) * CombatRange.PlayerUnitSize,
        BuffCatalog.RegionHealGroundEffect => SupportVar(fields, 9) * CombatRange.PlayerUnitSize,
        BuffCatalog.ChainHealEffect => SkillEffectRules.Chain(fields, 1).Radius,
        _ when SkillEffectRules.IsStateRegion(fields.EffectType) && SkillEffectRules.StateRegion(fields).Radius is > 0 and var region => region,
        _ => fields.ValidRange * CombatRange.PlayerUnitSize
    });
    private static float SupportVar(CastableBuffFields fields, int index) =>
        fields.Vars is { } values && values.Length > index ? (float)values[index] : 0;

    private IEnumerable<GameClient> SupportPlayers(GameClient caster)
    {
        if (_players?.Registry is { } registry)
        {
            var clients = registry.Clients;
            return registry.TryResolve(caster.ConnectionInfo.CharacterHandle, out var known) && ReferenceEquals(known, caster)
                ? clients : clients.Append(caster).Distinct().ToArray();
        }

        lock (_lock) return _clients.Append(caster).Distinct().ToArray();
    }

    private static bool SameParty(GameClient first, GameClient second) => ReferenceEquals(first, second)
        || first.ConnectionInfo.PartyId is { } party && party == second.ConnectionInfo.PartyId;

    private IEnumerable<SupportTarget> SupportUnits(GameClient caster)
    {
        foreach (var player in SupportPlayers(caster))
        {
            yield return new SupportTarget(player);
            foreach (var summon in player.ConnectionInfo.Summons) yield return new SupportTarget(player, summon);
        }
    }

    private bool SupportAllowed(GameClient caster, SupportTarget target, CastableBuffFields fields)
    {
        if (target.Layer != caster.ConnectionInfo.Layer || target.Hp <= 0) return false;
        if (target.Summon is null ? !fields.UseOnCharacter : !fields.UseOnSummon) return false;
        // Who the skill serves comes first: a party skill cast in a crowd judged everyone in range as an enemy.
        return (ReferenceEquals(caster, target.Owner) ? fields.UseOnSelf
                : SameParty(caster, target.Owner) ? fields.UseOnParty : fields.UseOnNeutral)
            && !_combatService.ArePlayerEnemies(caster, target.Owner);
    }

    private SupportTarget SupportAnchor(GameClient caster, uint handle)
    {
        if (handle == 0 || handle == caster.ConnectionInfo.CharacterHandle) return new SupportTarget(caster);
        var target = _players?.Registry is { } registry && registry.TryResolve(handle, out var player)
            ? new SupportTarget(player) : SupportUnits(caster).FirstOrDefault(t => t.Handle == handle);
        if (target is null) return null;
        if (!ReferenceEquals(caster, target.Owner))
            lock (caster.ConnectionInfo.PlayerVisibilityLock)
                if (!caster.ConnectionInfo.SpawnedPlayers.ContainsKey(target.Owner.ConnectionInfo.CharacterHandle)) return null;
        return target;
    }

    private static uint NormalizeSupportTarget(GameClient caster, uint handle, CastableBuffFields fields)
    {
        if (handle != 0
            && (fields.RequiredTarget == 0
                || fields.Target is 21 or 31 or 32 or 45 or 51
                || (!fields.IsHarmful && fields.UseOnSelf))
            && caster.ConnectionInfo.TryResolveMonster(handle, out _))
        {
            return caster.ConnectionInfo.CharacterHandle;
        }

        return handle;
    }

    private bool ValidateSupport(GameClient caster, GameActionPackets.SkillRequest request, CastableBuffFields fields,
        uint now, out ResultCode error)
    {
        if (fields.Target is 101 or 102) { error = ResultCode.NotActable; return false; }
        if (caster.ConnectionInfo.CharacterHp <= 0) { error = ResultCode.NotActable; return false; }
        var anchor = SupportAnchor(caster, NormalizeSupportTarget(caster, request.Target, fields));
        if (anchor is null) { error = ResultCode.NotExist; return false; }
        if (anchor.Layer != caster.ConnectionInfo.Layer || anchor.Hp <= 0)
        { error = ResultCode.NotActable; return false; }
        if (fields.Target is 21 or 32 or 51 && !SameParty(caster, anchor.Owner)
            || fields.Target == 31 && anchor.Summon is null && !ReferenceEquals(caster, anchor.Owner))
        { error = ResultCode.NotOwn; return false; }
        // Party-summon skills may name the player while selecting only their summons.
        if (fields.Target is not (21 or 31 or 32 or 45 or 51) && !SupportAllowed(caster, anchor, fields))
        { error = ResultCode.NotActable; return false; }
        var p = caster.ConnectionInfo.PositionAt(now); var q = anchor.Position(now);
        if (anchor.Handle != caster.ConnectionInfo.CharacterHandle && !CastRules.InRange(fields.CastRange,
            _statService.Compute(caster.ConnectionInfo).Total.AttackRange, p.X, p.Y,
            CombatRange.PlayerUnitSize, q.X, q.Y, CombatRange.PlayerUnitSize, false))
        { error = ResultCode.TooFar; return false; }
        error = ResultCode.Success; return true;
    }

    private SupportTarget[] SelectSupportTargets(GameClient caster, uint handle, CastableBuffFields fields, uint now)
    {
        var anchor = SupportAnchor(caster, NormalizeSupportTarget(caster, handle, fields));
        if (anchor is null || anchor.Hp <= 0 || anchor.Layer != caster.ConnectionInfo.Layer) return Array.Empty<SupportTarget>();
        var candidates = SupportUnits(caster);
        var radius = SupportRadius(fields);
        var center = fields.Target is 21 or 31 or 32 or 45 or 51 ? caster.ConnectionInfo.PositionAt(now) : anchor.Position(now);
        var area = IsRegionHeal(fields) || SkillEffectRules.IsStateRegion(fields.EffectType) || fields.Target is 2 or 3 or 4 or 6;
        candidates = fields.Target switch
        {
            21 => candidates.Where(t => t.Summon is null && SameParty(caster, t.Owner)),
            32 => candidates.Where(t => t.Summon is not null && SameParty(caster, t.Owner)),
            51 => candidates.Where(t => SameParty(caster, t.Owner)),
            45 => candidates.Where(t => ReferenceEquals(t.Owner, anchor.Owner)),
            31 => anchor.Summon is not null ? new[] { anchor }
                : candidates.Where(t => ReferenceEquals(t.Owner, caster) && t.Summon is not null).Take(1),
            _ => area ? candidates : new[] { anchor }
        };
        if (fields.Target is 3 or 6) candidates = candidates.Where(t => t.Handle != caster.ConnectionInfo.CharacterHandle);
        if (area || fields.Target is 21 or 32 or 45 or 51)
            candidates = candidates.Where(t =>
            { var p = t.Position(now); return CombatRange.Distance(center.X, center.Y, p.X, p.Y) <= radius; });
        if (IsRegionHeal(fields))
        {
            var relationship = (int)SupportVar(fields, 11);
            if (relationship == 2) candidates = candidates.Where(t => SameParty(caster, t.Owner));
            if (relationship == 3) return Array.Empty<SupportTarget>(); // No hostile player combat target is modelled here.
            var creature = (int)SupportVar(fields, 12);
            if (fields.EffectType == 508 && creature == 1) candidates = candidates.Where(t => t.Summon is null);
            if (fields.EffectType == 508 && creature == 2) candidates = candidates.Where(t => t.Summon is not null);
        }
        else if (SkillEffectRules.IsStateRegion(fields.EffectType) && SkillEffectRules.StateRegion(fields).Relation == 2)
        {
            candidates = candidates.Where(t => SameParty(caster, t.Owner));
        }
        return candidates.Where(t => SupportAllowed(caster, t, fields)).DistinctBy(t => t.Handle).ToArray();
    }

    private bool FireSupport(GameClient caster, PendingCast cast, uint now)
    {
        var request = cast.Request; var fields = cast.Fields;
        if (!ValidateSupport(caster, request, fields, now, out _))
        { SendSkill(caster, request, fields.Kind, -1, SkillPacketType.Cancel, 0, 0); return false; }
        var source = new EffectSource(caster);
        if (fields.EffectType is BuffCatalog.RegionHealGroundEffect or BuffCatalog.ChainHealEffect)
        {
            FireLastingHeal(source, cast, now);
            return true;
        }
        var targets = SelectSupportTargets(caster, request.Target, fields, now);
        var hits = ApplySupportEffects(source, targets, fields, cast.SkillLevel, now);
        SendSupportFire(caster, request, hits, targets, SupportRadius(fields));
        Complete(caster, fields, () => SendSkill(caster, request, fields.Kind, -1, SkillPacketType.Complete, 0, 0));
        cast.Item?.OnFire?.Invoke(caster);
        _logger.Debug("{clientTag} cast {kind} {skillId} level {level}", caster.ClientTag, fields.Kind,
            request.SkillId, cast.SkillLevel);
        // An item's cast arms no spell cool-down (StructSkill::Cast, !m_hCastItem).
        if (cast.Item is not null) return true;
        var cooldown = Cooldown(caster.ConnectionInfo, fields, cast.SkillLevel);
        caster.Connection.Send(GameCharacterPackets.BuildSkillList(caster.ConnectionInfo.CharacterHandle,
            new[] { new SkillListEntry(request.SkillId, cast.SkillLevel, cooldown, cooldown) }));
        return true;
    }

    /// <summary>The heals that last: the ground that heals (353) and the chain (32063), a frame for each of their steps.</summary>
    private void FireLastingHeal(EffectSource source, PendingCast cast, uint now)
    {
        var caster = source.Owner; var request = cast.Request; var fields = cast.Fields; var level = cast.SkillLevel;
        var handle = caster.ConnectionInfo.CharacterHandle;
        void SendComplete() => Complete(caster, fields, () => SendSkill(caster, request, fields.Kind, -1, SkillPacketType.Complete, 0, 0));
        bool GoesOn(uint _) => caster.ConnectionInfo.CharacterHandle == handle && caster.ConnectionInfo.CharacterHp > 0;
        if (fields.EffectType == BuffCatalog.ChainHealEffect)
        {
            RunHealChain(source, fields, level, SupportAnchor(caster, NormalizeSupportTarget(caster, request.Target, fields)), now,
                GoesOn, t => SupportAllowed(caster, t, fields),
                (hit, target) => SendSupportFire(caster, request with { Target = target.Handle }, new[] { hit }, new[] { target },
                    SupportRadius(fields), multiple: true), SendComplete);
        }
        else
        {
            SendSupportFire(caster, request, Array.Empty<SkillHit>(), Array.Empty<SupportTarget>(), SupportRadius(fields));
            RunHealingGround(source, fields, level, request, now, t => SupportAllowed(caster, t, fields),
                (hits, targets, x, y) => SendSupportFire(caster, request with { X = x, Y = y }, hits, targets,
                    SupportRadius(fields), SkillPacketType.RegionFire));
            SendComplete();
        }

        cast.Item?.OnFire?.Invoke(caster);
        if (cast.Item is not null) return;
        var cooldown = Cooldown(caster.ConnectionInfo, fields, level);
        caster.Connection.Send(GameCharacterPackets.BuildSkillList(handle,
            new[] { new SkillListEntry(request.SkillId, level, cooldown, cooldown) }));
    }

    /// <summary>353: the ground heals the friends who stand on it, at once then every few seconds.</summary>
    private void RunHealingGround(EffectSource source, CastableBuffFields fields, int level, GameActionPackets.SkillRequest request,
        uint now, Func<SupportTarget, bool> allowed, Action<List<SkillHit>, SupportTarget[], float, float> send)
    {
        var (duration, interval, radius, relation) = SkillEffectRules.HealingGround(fields, level);
        var (x, y) = fields.RequiredTarget == 0 ? source.PositionAt(now) : (request.X, request.Y);
        var layer = source.Layer; var handle = source.Info.CharacterHandle;
        _effects.Schedule(now, interval, Math.Clamp((int)(duration / interval) + 1, 1, 65535), tick =>
        {
            if (source.Info.CharacterHandle != handle || source.Layer != layer) return false;
            var targets = SupportUnits(source.Owner).Where(t => t.Layer == layer && t.Hp > 0 && allowed(t)
                && (relation != 2 || SameParty(source.Owner, t.Owner))
                && t.Position(tick) is var p && CombatRange.Distance(x, y, p.X, p.Y) <= radius).DistinctBy(t => t.Handle).ToArray();
            send(targets.Select(t => HealSupport(source, t, fields, level, tick)).ToList(), targets, x, y);
            return true;
        }, null);
        _effects.Tick(now);
    }

    private List<SkillHit> ApplySupportEffects(EffectSource source, IReadOnlyList<SupportTarget> targets,
        CastableBuffFields fields, int level, uint now)
    {
        var hits = new List<SkillHit>();
        if (fields.Kind == SkillCastKind.Buff)
        {
            PutSupportStates(source, targets, fields, level, now);
            return hits;
        }

        SkillPools? offered = null;
        if (SkillEffectRules.FeedsOnTheSummon(fields.EffectType)
            && !TakeOffering(source, targets, fields, level, hits, out offered)) return hits;
        foreach (var target in targets)
        {
            hits.Add(fields.EffectType == BuffCatalog.EnergyHealEffect
                ? HealByEnergy(source, target, fields, level, now)
                : HealSupport(source, target, fields, level, now, offered: offered));
            NotifySkillHit(source.Actor, new Combat.CombatActor(target.Owner, target.Summon?.Handle ?? 0), fields);
        }

        return hits;
    }

    /// <summary>The states of a skill on the friends it serves; 311 also puts some on its caster.</summary>
    private void PutSupportStates(EffectSource source, IReadOnlyList<SupportTarget> targets, CastableBuffFields fields, int level, uint now)
    {
        var states = SkillEffectRules.TargetStates(fields);
        var picks = SkillEffectRules.PicksOneState(fields) && states.Count > 0;
        if (picks && fields.EffectType == 302) states = new List<int> { states[_random.Next(states.Count)] };
        var end = unchecked(now + SkillEffectRules.LastingTicks(fields, level));
        foreach (var target in targets)
        {
            var applied = false;
            var put = picks && fields.EffectType != 302 ? new List<int> { states[_random.Next(states.Count)] } : states;
            foreach (var state in put)
                applied |= ApplySupportState(target, state, fields.SkillId, BuffCurve.StateLevel(fields, level), now, end, source.Handle);
            if (!applied) continue;
            RefreshSupportStats(target);
            NotifySkillHit(source.Actor, new Combat.CombatActor(target.Owner, target.Summon?.Handle ?? 0), fields);
        }

        if (targets.Count > 0) PutCasterStates(source, fields, level, now);
    }

    /// <summary>
    /// What the caster's creature gives for the heal: its life (507), a share of it (506), or HP and MP that go to the
    /// target (512). Without a living creature nothing is healed.
    /// </summary>
    private bool TakeOffering(EffectSource source, IReadOnlyList<SupportTarget> targets, CastableBuffFields fields, int level,
        List<SkillHit> hits, out SkillPools? offered)
    {
        offered = null;
        var summon = LivingMainSummon(source);
        if (summon is null || targets.Any(t => t.Handle == summon.Handle))
        {
            hits.Add(SkillHit.Outcome(source.Handle, false, SkillResultType.SummonDead));
            return false;
        }

        if (fields.EffectType != BuffCatalog.HealMpEffect)
        {
            hits.Add(SacrificeSummon(source.Owner, summon, fields.EffectType == BuffCatalog.HealPercentEffect ? summon.Hp
                : SupportAmount(summon.Stats.MaxHp * SupportVar(fields, 10))));
            return true;
        }

        var (asked, factor) = SkillEffectRules.SummonOffering(fields, level);
        var gift = summon.Vitals.Change((oldHp, oldMp) => (oldHp - Math.Clamp(asked.Hp, 0, Math.Max(0, oldHp - 1)),
            oldMp - Math.Clamp(asked.Mp, 0, Math.Max(0, oldMp))));
        var (hp, mp) = (-gift.HpGain, -gift.MpGain);

        var unit = new SupportTarget(source.Owner, summon);
        ShowSummonVitals(unit);
        if (hp > 0) SendSupportProperty(unit, "hp", summon.Hp);
        if (mp > 0) SendSupportProperty(unit, "mp", summon.Mp);
        offered = new SkillPools((int)(hp * factor), (int)(mp * factor));
        return true;
    }

    /// <summary>32261: the energy is filled, and each point it gained gives HP and MP back.</summary>
    private SkillHit HealByEnergy(EffectSource source, SupportTarget target, CastableBuffFields fields, int level, uint now)
    {
        var info = source.Info;
        var capacity = EnergyCounter.Capacity(info);
        var gained = info.Energy.Add(capacity, capacity, now);
        if (gained > 0) EnergyCounter.Publish(source.Owner);
        var stats = target.Summon?.Stats ?? _statService.Compute(target.Owner.ConnectionInfo).Total;
        var (hp, mp) = SkillEffectRules.PerEnergy(fields, level, stats.MaxHp, stats.MaxMp);
        return HealSupport(source, target, fields, level, now, offered: new SkillPools((int)(hp * gained), (int)(mp * gained)));
    }

    private bool ApplySupportItem(GameClient client, CastableBuffFields fields, int level, uint target = 0)
    {
        var request = new GameActionPackets.SkillRequest((ushort)fields.SkillId, client.ConnectionInfo.CharacterHandle,
            target, 0, 0, 0, unchecked((sbyte)client.ConnectionInfo.Layer), 1);
        var now = ServerClock.Now;
        if (!ValidateSupport(client, request, fields, now, out _)) return false;
        var targets = SelectSupportTargets(client, target, fields, now);
        if (targets.Length == 0) return false;
        ApplySupportEffects(new EffectSource(client), targets, fields, Math.Max(1, level), now);
        return true;
    }

    /// <summary>
    /// One heal on one friend: the amounts of <see cref="SkillEffectRules.Heal"/>, or those already known
    /// (<paramref name="offered"/>), as the healed unit receives them, and the state the skill carries.
    /// </summary>
    private SkillHit HealSupport(EffectSource source, SupportTarget target, CastableBuffFields fields, int level, uint now,
        SkillPools? offered = null, float scale = 1f)
    {
        var stats = target.Summon?.Stats ?? _statService.Compute(target.Owner.ConnectionInfo).Total;
        var (hpAmount, mpAmount, _) = offered is { } pools ? (pools.Hp, pools.Mp, 0f)
            : SkillEffectRules.Heal(fields, level, StatsOf(source).MagicPoint * BoostOf(source, fields).Magic, stats.MaxHp, stats.MaxMp, target.Hp,
                target.Summon?.Mp ?? target.Owner.ConnectionInfo.CharacterMp);
        (hpAmount, mpAmount) = Received(target, hpAmount, mpAmount);
        var healHp = SupportAmount(hpAmount * scale);
        var healMp = SupportAmount(mpAmount * scale);
        var given = target.Vitals.Give(healHp, healMp, SupportAmount(stats.MaxHp), SupportAmount(stats.MaxMp));
        if (!given.WasAlive) return new SkillHit(SkillHitType.AddHp, target.Handle, given.Hp, 0);
        var (hp, mp, addedHp, addedMp) = (given.Hp, given.Mp, given.HpGain, given.MpGain);

        var type = fields.EffectType switch
        {
            BuffCatalog.HealByTargetHpEffect or BuffCatalog.HealAreaPercentEffect => SkillHitType.AddMp,
            505 or 506 or 507 or 508 or 512 or 513 or 353 or BuffCatalog.EnergyHealEffect => SkillHitType.AddHpMpSp,
            _ => SkillHitType.AddHp
        };
        if (type != SkillHitType.AddMp) SendSupportProperty(target, "hp", hp);
        if (type != SkillHitType.AddHp) SendSupportProperty(target, "mp", mp);
        ShowSummonVitals(target);
        // The healed player's enemies now hate the healer too.
        _monsterState.AddHateFromHelp(target.Owner, source.Owner,
            HateOf(source, fields, level, addedHp + addedMp), source.SummonHandle);
        if (fields.StateId > 0 && !SkillEffectRules.PutsItsOwnStates(fields.EffectType)
            && ApplySupportState(target, fields.StateId, fields.SkillId, BuffCurve.StateLevel(fields, level), now,
                unchecked(now + SkillEffectRules.LastingTicks(fields, level)), source.Handle))
        {
            RefreshSupportStats(target);
        }

        // Report the rolled heal amount (nIncHP/nIncMP) so the client displays floating heal numbers even at full HP/MP
        // (SFrame.exe @0x553a5a skips SkillAddHpSelf when nIncHP <= 0), while target_hp/target_mp stay clamped.
        return type == SkillHitType.AddMp ? new SkillHit(type, target.Handle, mp, healMp)
            : new SkillHit(type, target.Handle, hp, healHp, IncMp: healMp, TargetMp: mp);
    }

    /// <summary><c>cast_range</c> of every recovery scroll used on somebody else.</summary>
    private const int RecoveryScrollRange = 20;

    public bool IsUnknownItemSkill(int skillId) => !_catalog.TryGet(skillId, out _);

    public int? TargetLevel(GameClient client, uint targetHandle)
    {
        if (SupportAnchor(client, targetHandle) is { } unit)
        {
            if (unit.Summon is null) return unit.Owner.ConnectionInfo.CharacterLevel;
            lock (unit.Owner.ConnectionInfo.SummonLock)
                return unit.Owner.ConnectionInfo.CreatureCards.Values.FirstOrDefault(card => card.SummonHandle == targetHandle)?.Level;
        }

        return client.ConnectionInfo.TryResolveMonster(targetHandle, out var instanceId)
               && _monsterState.TryGetInstance(instanceId, out var monster) ? monster.Level : null;
    }

    public ResultCode CheckRecoveryTarget(GameClient client, uint targetHandle)
    {
        var info = client.ConnectionInfo;
        if (SupportAnchor(client, targetHandle) is not { } target)
        {
            return info.TryResolveMonster(targetHandle, out _) ? ResultCode.NotActable : ResultCode.NotExist;
        }

        if (target.Hp <= 0 || target.Layer != info.Layer
            || (!ReferenceEquals(client, target.Owner) && _combatService.ArePlayerEnemies(client, target.Owner)))
        {
            return ResultCode.NotActable;
        }

        var now = ServerClock.Now;
        var from = info.PositionAt(now);
        var to = target.Position(now);
        return CastRules.InRange(RecoveryScrollRange, 0, from.X, from.Y, CombatRange.PlayerUnitSize, to.X, to.Y,
            CombatRange.PlayerUnitSize, false) ? ResultCode.Success : ResultCode.TooFar;
    }

    public void Recover(GameClient client, uint targetHandle, int hp, int mp)
    {
        if (SupportAnchor(client, targetHandle) is not { } target) return;
        var stats = target.Summon?.Stats ?? _statService.Compute(target.Owner.ConnectionInfo).Total;
        var given = target.Vitals.Give(Math.Max(0, hp), Math.Max(0, mp), SupportAmount(stats.MaxHp), SupportAmount(stats.MaxMp));
        if (!given.WasAlive) return;
        if (hp > 0) SendSupportProperty(target, "hp", given.Hp);
        if (mp > 0) SendSupportProperty(target, "mp", given.Mp);
        ShowSummonVitals(target);
    }

    public void ApplyWorldState(GameClient client, int stateId, int stateLevel, uint durationTicks)
    {
        var now = ServerClock.Now;
        var units = client.ConnectionInfo.Summons.Select(summon => new SupportTarget(client, summon))
            .Prepend(new SupportTarget(client)).ToArray();
        foreach (var unit in units.Where(unit => unit.Hp > 0))
        {
            if (ApplySupportState(unit, stateId, 0, stateLevel, now, unchecked(now + durationTicks), unit.Handle))
                RefreshSupportStats(unit);
        }
    }

    private static int SupportAmount(float value) => !float.IsFinite(value) || value <= 0 ? 0 : (int)Math.Min(int.MaxValue, (double)value);

    private void SendSupportProperty(SupportTarget target, string name, int value) =>
        SendToSelfAndWatchers(target.Owner, GameStatPackets.BuildProperty(target.Handle, name, value));

    private void RefreshSupportStats(SupportTarget target)
    {
        if (target.Summon is null) { SendStatRefresh(target.Owner, target.Owner.ConnectionInfo); return; }
        SummonBuffStats.Refresh(target.Summon, _stateCatalog);
        _creatures?.SyncSp(target.Owner, target.Handle, SupportAmount(target.Summon.Stats.MaxSp));
        target.Owner.Connection.Send(GameStatPackets.BuildStatInfo(target.Handle, target.Summon.Stats, StatInfoType.Total));
        SendSupportProperty(target, "max_hp", SupportAmount(target.Summon.Stats.MaxHp));
        SendSupportProperty(target, "max_mp", SupportAmount(target.Summon.Stats.MaxMp));
        SendSupportProperty(target, "hp", target.Summon.Hp); SendSupportProperty(target, "mp", target.Summon.Mp);
    }

    private bool ApplySupportState(SupportTarget target, int stateId, int skillId, int level, uint now, uint end,
        uint source, bool projection = false, StatePulse suppliedPulse = null)
    {
        if (target.Summon is null) return ApplyState(target.Owner, stateId, skillId, level, now, end, source, projection, suppliedPulse);
        if (Resists(target, stateId)) return false;
        var summon = target.Summon; var rule = _stateCatalog.GetRule(stateId);
        var pulse = suppliedPulse ?? NewStatePulse(stateId, now, source, target.Owner);
        var removed = new List<ActiveBuff>(); ActiveBuff applied;
        lock (summon.BuffLock)
        {
            var decision = StateStacking.Decide(summon.ActiveBuffs, stateId, rule, level, end, _stateCatalog.GetRule);
            if (decision.Refused) return false;
            var handle = decision.RefreshIndex >= 0 ? summon.ActiveBuffs[decision.RefreshIndex].StateHandle : ++summon.NextStateHandle;
            var indices = decision.Removed.ToList();
            if (decision.RefreshIndex >= 0) indices.Add(decision.RefreshIndex);
            foreach (var i in indices.Distinct().OrderDescending())
            { if (i != decision.RefreshIndex) removed.Add(summon.ActiveBuffs[i]); summon.ActiveBuffs.RemoveAt(i); }
            applied = new ActiveBuff(handle, stateId, skillId, decision.Level, now, end, source, projection, pulse);
            summon.ActiveBuffs.Add(applied);
        }
        foreach (var state in removed) SendToSelfAndWatchers(target.Owner,
            GameSkillPackets.BuildStateRemoval(target.Handle, state.StateHandle, (uint)state.StateId));
        SendToSelfAndWatchers(target.Owner, GameSkillPackets.BuildState(target.Handle, applied.StateHandle,
            (uint)stateId, (ushort)applied.StateLevel, end, now));
        if (Casting.CastRules.InterruptsCasting(stateId, rule.EffectType, rule.Values))
            CancelSummonCast(target.Owner, summon.Handle, true);
        if ((Combat.AttackMechanics.Blocks(stateId, rule.EffectType, rule.Values) & Combat.ActionBlock.Move) != 0)
            _creatures?.StopSummon(target.Owner, summon.Handle);
        return true;
    }

    private void SendSupportFire(GameClient caster, GameActionPackets.SkillRequest request, IReadOnlyList<SkillHit> hits,
        IReadOnlyList<SupportTarget> targets, float radius, SkillPacketType type = SkillPacketType.Fire, bool? multiple = null)
    {
        var recipients = new HashSet<GameClient> { caster };
        foreach (var target in targets)
        {
            recipients.Add(target.Owner); if (_players is not null)
                foreach (var peer in _players.Observers(target.Owner)) recipients.Add(peer);
        }
        if (_players is not null) foreach (var peer in _players.Observers(caster)) recipients.Add(peer);
        // A buff reports no hit: its frame is the same for everyone who sees it, and sending never modifies it.
        if (hits.Count == 0)
        {
            var frame = Frame(Array.Empty<SkillHit>());
            foreach (var recipient in recipients) recipient.Connection.Send(frame);
            return;
        }

        foreach (var recipient in recipients)
        {
            // A result about the caster's own side (its creature given up) is for whoever sees the caster.
            var visible = hits.Where(h => ReferenceEquals(caster, recipient) || targets.All(t => t.Handle != h.TargetHandle) || targets.Any(t => t.Handle == h.TargetHandle
                && (ReferenceEquals(t.Owner, recipient) || SeesPlayer(recipient, t.Owner)))).ToArray();
            recipient.Connection.Send(Frame(visible));
        }

        byte[] Frame(SkillHit[] visible) => GameSkillPackets.BuildSkill((ushort)request.SkillId, request.SkillLevel,
            caster.ConnectionInfo.CharacterHandle, request.Target == 0 ? caster.ConnectionInfo.CharacterHandle : request.Target,
            request.X, request.Y, request.Z, caster.ConnectionInfo.Layer, type, 0, 0,
            caster.ConnectionInfo.CharacterHp, caster.ConnectionInfo.CharacterMp, hits: visible,
            multiple: multiple ?? targets.Count > 1, range: radius);
    }

    private static bool SeesPlayer(GameClient viewer, GameClient target)
    {
        lock (viewer.ConnectionInfo.PlayerVisibilityLock)
            return viewer.ConnectionInfo.SpawnedPlayers.ContainsKey(target.ConnectionInfo.CharacterHandle);
    }
}
