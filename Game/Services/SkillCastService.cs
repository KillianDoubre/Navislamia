using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Buffs;
using Navislamia.Game.Services.Casting;
using Navislamia.Game.Services.Interfaces;
using Navislamia.Game.Services.Props;
using Navislamia.Game.Services.Stats;
using Serilog;

namespace Navislamia.Game.Services;

/// <summary>
/// Casting skills on players, their parties and summons, or monsters: states, auras, healing and damage.
/// <c>SkillService</c> is the one that <em>learns</em> them.
/// </summary>
/// <remarks>
/// The cast sequence mirrors the reference server's <c>Skill::ProcSkill</c> and is the same for every
/// kind: <c>ST_Casting</c> carrying the mp cost and the cast delay, then the effect and <c>ST_Fire</c>,
/// then <c>ST_Complete</c>, then the skill list so the client learns the cooldown. A failure answers a
/// single <c>ST_Casting</c> with an error code, which is what <c>SendSkillCastFailMessage</c> does. Only
/// the kind-specific effect differs, which is why <c>BuffCatalog</c> resolves the kind once at startup.
/// <para>
/// Damage goes through <see cref="ICombatService"/> so that an auto-attack and an attack skill share one
/// damage rule and one death path; this service must never reimplement either.
/// </para>
/// <para>
/// Like <c>GroundItemService</c>, this must not depend on <c>NetworkService</c>: that is a DI cycle which
/// builds fine and only throws at runtime.
/// </para>
/// </remarks>
public partial class SkillCastService : ISkillCastService
{
    private const int TickIntervalMs = 500;

    /// <summary>How often the casts in progress are looked at: a cast fires at most this late.</summary>
    private const int CastTickIntervalMs = 50;

    /// <summary>An aura never expires; it stays until the player toggles it off.</summary>
    private const uint NeverExpires = uint.MaxValue;

    private readonly ILogger _logger = Log.ForContext<SkillCastService>();
    private readonly IBuffCatalog _catalog;
    private readonly IStatService _statService;
    private readonly IStateCatalog _stateCatalog;
    private readonly MonsterWorldState _monsterState;
    private readonly ICombatService _combatService;
    private readonly IFieldPropCatalog _fieldPropCatalog;
    private readonly IWarpService _warpService;
    private readonly Dungeons.IDungeonService _dungeons;
    private readonly IPlayerVisibilityService _players;
    private readonly SkillEffectScheduler _effects;
    private readonly HashSet<GameClient> _casting = new();
    private readonly ICombatRandom _random;
    private readonly ILevelingService _leveling;

    /// <summary>Taming (4003), summoning (4001) and sending back (4002).</summary>
    private readonly Creatures.ICreatureService _creatures;
    private readonly IBuffPersistence _buffPersistence;
    private readonly Huntaholic.IHuntaholicEvents _huntaholic;
    private readonly Deathmatch.IDeathmatchEvents _deathmatch;

    /// <summary>The props created on a layer at run time: the HuntaHolic healing props (<see cref="SkillCastKind.PropHeal"/>).</summary>
    private readonly IDynamicFieldProps _dynamicProps;
    private readonly IEtherealWear _ethereal;
    private readonly IFieldPropUse _propUse;
    private readonly IEventAreaWorldEffects _worldEffects;
    private readonly IItemCostLedger _costs;

    /// <summary>How long past its casting time a prop stays held by a cast that never ended.</summary>
    private const uint PropCastGrace = 200;
    private readonly Compete.ICompeteService _compete;
    private readonly System.Threading.Lock _lock = new();
    private readonly List<GameClient> _clients = new();

    public SkillCastService(IBuffCatalog catalog, IStatService statService, IStateCatalog stateCatalog,
        MonsterWorldState monsterState,
        ICombatService combatService, IFieldPropCatalog fieldPropCatalog, IWarpService warpService,
        IPlayerVisibilityService players = null, SkillEffectScheduler effects = null,
        CastInterrupts interrupts = null, ICombatRandom random = null, bool runTicks = true,
        ILevelingService leveling = null, IBuffPersistence buffPersistence = null,
        Creatures.ICreatureService creatures = null, Dungeons.IDungeonService dungeons = null,
        Huntaholic.IHuntaholicEvents huntaholic = null, IDynamicFieldProps dynamicProps = null, IEtherealWear ethereal = null,
        Compete.ICompeteService compete = null, IFieldPropUse propUse = null,
        IEventAreaWorldEffects worldEffects = null, IItemCostLedger costs = null,
        Deathmatch.IDeathmatchEvents deathmatch = null)
    {
        _deathmatch = deathmatch;
        _costs = costs;
        _worldEffects = worldEffects;
        _propUse = propUse;
        _compete = compete;
        _ethereal = ethereal;
        _dynamicProps = dynamicProps;
        _dungeons = dungeons;
        _huntaholic = huntaholic;
        _creatures = creatures;
        _leveling = leveling;
        _buffPersistence = buffPersistence;
        _players = players;
        _effects = effects ?? new SkillEffectScheduler(runTicks);
        _random = random ?? CombatRandom.Shared;
        interrupts?.Attach(this);
        _catalog = catalog;
        _statService = statService;
        _stateCatalog = stateCatalog;
        _monsterState = monsterState;
        _combatService = combatService;
        _fieldPropCatalog = fieldPropCatalog;
        _warpService = warpService;

        if (_catalog.Count == 0)
        {
            _logger.Warning("The skill catalog is empty; casting will be unavailable");
        }

        if (runTicks)
        {
            _ = RunAsync();
            _ = RunCastsAsync();
        }
    }

    public void Register(GameClient client)
    {
        lock (_lock)
        {
            if (!_clients.Contains(client))
            {
                _clients.Add(client);
            }
        }
    }

    public void Unregister(GameClient client)
    {
        CancelAllSummonCasts(client);
        RemoveAllAuraProjections(client);
        ClearTrapsFor(client);
        lock (_lock)
        {
            _clients.Remove(client);
            _casting.Remove(client);
        }

        lock (client.ConnectionInfo.CastLock)
        {
            client.ConnectionInfo.PendingCast = null;
        }
    }

    public void Cast(GameClient client, GameActionPackets.SkillRequest request)
    {
        // A learned spell paid in items (the Grace, 50401) is judged on the bag first, which only the database knows.
        if (_costs is not null && request.Caster == client.ConnectionInfo.CharacterHandle
            && _catalog.TryGet(request.SkillId, out var paid) && paid.Kind == SkillCastKind.StateByItem)
        {
            _ = CastPaidAsync(client, request);
            return;
        }

        // A prop whose conditions need the bag or the quests (IsUsable) is judged before the cast starts.
        if (_propUse is not null && _catalog.TryGet(request.SkillId, out var asked) && asked.Kind == SkillCastKind.ActivateProp
            && client.ConnectionInfo.TryResolveProp(request.Target, out var propId) && TryGetPropTemplate(propId, out var prop)
            && _propUse.NeedsConditions(prop))
        {
            _ = CastAfterPropConditionsAsync(client, request, prop);
            return;
        }

        TryCast(client, request, false);
    }

    /// <summary>
    /// <c>StructSkill::Cast</c> for a learned <c>EF_ADD_STATE_BY_USING_ITEM</c> spell: the level asked (1 to 19, within
    /// the learned one), then <c>NOT_ENOUGH_ITEM</c> unless the bag holds <c>var(level)</c> units of item <c>var0</c>; the
    /// units are erased when the spell fires (<c>ProcSkill</c>). Before, a learned 314 was refused outright.
    /// </summary>
    private async Task CastPaidAsync(GameClient client, GameActionPackets.SkillRequest request)
    {
        try
        {
            var info = client.ConnectionInfo;
            var learned = Belt.BeltRules.EffectiveSkillLevel(info, request.SkillId);
            if (learned == 0)
            {
                SendCastFailed(client, request, ResultCode.AccessDenied);
                return;
            }

            var level = request.SkillLevel >= 1 && request.SkillLevel < learned ? request.SkillLevel : learned;
            if (!TryGetItemCost(request.SkillId, level, out var itemCode, out var count))
            {
                SendCastFailed(client, request, ResultCode.NotActable);
                return;
            }

            if (await _costs.CountAsync(info.CharacterName, itemCode) < count)
            {
                SendCastFailed(client, request, ResultCode.NotEnoughItem);
                return;
            }

            TryCast(client, request with { SkillLevel = (byte)level }, false, null, out _, new ItemCost(itemCode, count));
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "{clientTag} paid spell {skillId} could not be judged", client.ClientTag, request.SkillId);
            SendCastFailed(client, request, ResultCode.DBError);
        }
    }

    private async Task CastAfterPropConditionsAsync(GameClient client, GameActionPackets.SkillRequest request,
        FieldPropTemplate prop)
    {
        try
        {
            if (await _propUse.CheckConditionsAsync(client, prop))
            {
                TryCast(client, request, false);
                return;
            }
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "{clientTag} prop conditions could not be read", client.ClientTag);
        }

        SendCastFailed(client, request, ResultCode.NotActable);
    }

    public ResultCode CastInstanceGameSkill(GameClient client, int skillId)
    {
        var info = client.ConnectionInfo;
        var (x, y) = info.PositionAt(ServerClock.Now);
        var request = new GameActionPackets.SkillRequest((ushort)skillId, info.CharacterHandle, info.CharacterHandle,
            x, y, info.Z, (sbyte)info.Layer, 1);
        return TryCast(client, request, true) ? ResultCode.Success : ResultCode.NotActable;
    }

    /// <summary>
    /// <c>onItemUseEffect</c> casts every item spell through <c>CastSkill</c>. Here the ones <see cref="ApplyItemSkill"/>
    /// cannot apply at once go through the real cast: those with a casting time, those landing on a target (harmful
    /// states, damage, the cast breaker) and those the instant path does not know (return, cure, monster summon).
    /// </summary>
    public bool IsCastItemSkill(int skillId)
    {
        if (!_catalog.TryGet(skillId, out var fields)) return false;
        return fields.Kind is SkillCastKind.Return or SkillCastKind.Debuff or SkillCastKind.PhysicalAttack
                   or SkillCastKind.MagicAttack or SkillCastKind.RemoveBadState or SkillCastKind.CastingCancel
                   or SkillCastKind.RespawnMonster or SkillCastKind.StateByItem
               || (fields.Kind is SkillCastKind.Buff or SkillCastKind.Heal && fields.DelayCast > 0);
    }

    public bool TryGetItemCost(int skillId, int skillLevel, out int itemCode, out long count)
    {
        itemCode = 0;
        count = 0;
        if (!_catalog.TryGet(skillId, out var fields) || fields.Kind != SkillCastKind.StateByItem) return false;
        if (skillLevel is < 1 or >= 20 || fields.Vars is null || fields.Vars.Length <= skillLevel) return false;
        itemCode = (int)fields.Vars[0];
        count = (long)fields.Vars[skillLevel];
        return itemCode > 0;
    }

    /// <summary>The tries <c>TOWN_PORTAL</c> makes around a blocked return point before staying where it is.</summary>
    public const int TownPortalTries = 300;

    /// <summary>How far around a blocked return point <c>TOWN_PORTAL</c> looks (<c>XRandom( pos.x - 60, pos.x + 60 )</c>).</summary>
    public const int TownPortalSpread = 60;

    public void TownPortal(GameClient client)
    {
        var info = client.ConnectionInfo;
        if (info.RespawnX == 0 && info.RespawnY == 0)
        {
            return;
        }

        float x = info.RespawnX, y = info.RespawnY;
        var tries = 0;
        while (_monsterState.IsBlockedPoint(x, y))
        {
            x = info.RespawnX + Random.Shared.Next(-TownPortalSpread, TownPortalSpread + 1);
            y = info.RespawnY + Random.Shared.Next(-TownPortalSpread, TownPortalSpread + 1);
            if (++tries > TownPortalTries)
            {
                // "Fail To Warp With Given Position": the warp stays where the player stands.
                (x, y) = info.PositionAt(ServerClock.Now);
                break;
            }
        }

        info.IsSitting = false;
        // The channels are not modelled: the open world's layer (the return point's own, RespawnLayer).
        _warpService.Warp(client, x, y, info.RespawnLayer);
    }

    public void ReturnTo(GameClient client, float x, float y, byte layer)
    {
        client.ConnectionInfo.IsSitting = false;
        _warpService.Warp(client, x, y, layer);
    }

    public ResultCode CastItemSkill(GameClient client, int skillId, int skillLevel, uint targetHandle, uint itemHandle,
        Action<GameClient> onFire)
    {
        var info = client.ConnectionInfo;
        var (x, y) = info.PositionAt(ServerClock.Now);
        var level = (byte)Math.Clamp(skillLevel, 1, byte.MaxValue);
        // onItemUseEffect: the return feathers target the item itself (its position travels with it), the rest the user.
        var target = skillId is BuffCatalog.ReturnFeatherSkill or BuffCatalog.ReturnBackFeatherSkill
            ? itemHandle
            : targetHandle == 0 ? info.CharacterHandle : targetHandle;
        // A ground spell from an item (a bomb) lands where its target stands, else at the user's feet: the 253 carries
        // no position (CastSkill gets ArPosition()).
        if (target != info.CharacterHandle && info.TryResolveMonster(target, out var targetId)
            && _monsterState.TryGetInstance(targetId, out _))
        {
            (x, y) = _monsterState.GetPosition(targetId);
        }

        var request = new GameActionPackets.SkillRequest((ushort)skillId, info.CharacterHandle, target, x, y, info.Z,
            (sbyte)info.Layer, level);
        TryCast(client, request, false, new ItemCast(level, itemHandle, onFire), out var failure);
        return failure;
    }

    private bool TryCast(GameClient client, GameActionPackets.SkillRequest request, bool serverInitiated) =>
        TryCast(client, request, serverInitiated, null, out _);

    private bool TryCast(GameClient client, GameActionPackets.SkillRequest request, bool serverInitiated, ItemCast item,
        out ResultCode failure, ItemCost cost = null)
    {
        // An item's cast answers its 253 instead (UseItem returns CastSkill's code): no failed ST_Casting then.
        bool Refuse(ResultCode code, out ResultCode reason)
        {
            reason = code;
            if (item is null) SendCastFailed(client, request, code);
            return false;
        }

        failure = ResultCode.Success;
        var info = client.ConnectionInfo;
        if (item is null && request.Caster != info.CharacterHandle && request.Caster != 0)
        { CastSummon(client, request); return false; }
        var now = ServerClock.Now;

        // The instance game spells are never learned: only the server casts them (4250/4251), never a 400.
        if (!serverInitiated && _catalog.TryGet(request.SkillId, out var asked) && asked.Kind == SkillCastKind.InstanceGame)
        {
            return Refuse(ResultCode.AccessDenied, out failure);
        }

        lock (_lock)
            if (_casting.Contains(client))
            { return Refuse(ResultCode.NotActable, out failure); }

        if (!TryValidate(client, request, now, out var fields, out var targetInstanceId, out var skillLevel,
                out var error, item, cost))
        {
            return Refuse(error, out failure);
        }

        if (!InCastRange(info, fields, targetInstanceId, now))
        {
            return Refuse(ResultCode.TooFar, out failure);
        }

        var castDelay = BuffCurve.CastDelayTicks(fields, skillLevel);
        var holdsProp = false;
        if (fields.Kind == SkillCastKind.ActivateProp && _propUse is not null && TryGetPropTemplate(targetInstanceId, out var castProp))
        {
            // StructSkill: a prop's cast lasts its own casting time, and one player at a time casts at it.
            castDelay = (uint)Math.Max(0, castProp.CastingTime);
            if (!_propUse.TryBeginCast(targetInstanceId, client, unchecked(now + castDelay + PropCastGrace)))
            {
                return Refuse(ResultCode.NotActable, out failure);
            }

            holdsProp = true;
        }

        request = request with { SkillLevel = skillLevel };
        var pending = new PendingCast(request, fields, skillLevel, targetInstanceId, now, unchecked(now + castDelay))
        { PlayerTarget = ResolvePlayerTarget(targetInstanceId), Item = item, Cost = cost };

        // One cast at a time: a second request while one is being cast is refused, never queued.
        lock (info.CastLock)
        {
            if (info.PendingCast is not null)
            {
                if (holdsProp) _propUse.EndCast(targetInstanceId, client);
                return Refuse(ResultCode.NotActable, out failure);
            }

            if (castDelay > 0)
            {
                info.PendingCast = pending;
            }
        }

        var mpCost = EffectiveMpCost(info, fields, skillLevel);
        info.CharacterMp -= mpCost;
        var cooldown = BuffCurve.CooldownTicks(fields, skillLevel);
        // StructSkill::Cast: an item's cast neither waits for nor arms the spell's cool-down (!m_hCastItem).
        if (cooldown > 0 && item is null)
        {
            info.SkillCooldowns[request.SkillId] = unchecked(now + cooldown);
        }

        SendSkill(client, request, fields.Kind, targetInstanceId, SkillPacketType.Casting, mpCost, castDelay);

        if (castDelay == 0)
        {
            Fire(client, pending);
        }

        return true;
    }

    /// <summary>
    /// Fires every cast whose time has come. The tick calls it; the tests call it with their own clock.
    /// </summary>
    public void ProcessCasts(uint now)
    {
        ProcessSummonCasts(now);
        ProcessTraps(now);
        GameClient[] clients;
        lock (_lock)
        {
            if (_clients.Count == 0)
            {
                return;
            }

            clients = _clients.ToArray();
        }

        foreach (var client in clients)
        {
            PendingCast due;
            lock (client.ConnectionInfo.CastLock)
            {
                due = client.ConnectionInfo.PendingCast;
                if (due is null || unchecked((int)(now - due.FireTick)) < 0)
                {
                    continue;
                }

                client.ConnectionInfo.PendingCast = null;
            }

            try
            {
                Fire(client, due);
            }
            catch (Exception exception)
            {
                _logger.Error(exception, "Skill {skillId} of {clientTag} failed to fire", due.Request.SkillId,
                    client.ClientTag);
            }
        }
    }

    public bool CancelCast(GameClient client)
    {
        var info = client.ConnectionInfo;
        PendingCast cancelled;
        lock (info.CastLock)
        {
            cancelled = info.PendingCast;

            // StructSkill::Cancel refuses a skill that is not flagged cancellable.
            if (cancelled is null || !cancelled.Fields.Cancelable)
            {
                return false;
            }

            info.PendingCast = null;
        }

        if (cancelled.Fields.Kind == SkillCastKind.ActivateProp)
        {
            _propUse?.EndCast(cancelled.TargetInstanceId, client);
        }

        SendSkill(client, cancelled.Request, cancelled.Fields.Kind, cancelled.TargetInstanceId,
            SkillPacketType.Cancel, 0, 0);
        _logger.Debug("{clientTag} cast of {skillId} was cancelled", client.ClientTag, cancelled.Request.SkillId);
        return true;
    }

    public void OnCasterDamaged(GameClient client, int damage)
    {
        var info = client.ConnectionInfo;
        PendingCast pending;
        lock (info.CastLock)
        {
            pending = info.PendingCast;
        }

        if (pending is null)
        {
            return;
        }

        var castingSpeed = (int)_statService.Compute(info).Total.CastingSpeed;
        var disturbance = CastRules.DamageDisturbance(pending.Fields.CastingType, pending.Fields.CastingLevel,
            damage, info.CharacterMaxHp, castingSpeed);
        if (disturbance <= 0)
        {
            return;
        }

        if (pending.Fields.CastingType == CastRules.Breakable)
        {
            if (_random.Next(100) < disturbance)
            {
                CancelCast(client);
            }

            return;
        }

        uint total;
        lock (info.CastLock)
        {
            if (!ReferenceEquals(info.PendingCast, pending))
            {
                return;
            }

            pending.FireTick = unchecked(pending.FireTick + (uint)disturbance);
            total = unchecked(pending.FireTick - pending.StartTick);
        }

        // ST_CastingUpdate goes to the caster alone (PendMessage in StructSkill::onDamage).
        client.Connection.Send(GameSkillPackets.BuildSkill((ushort)pending.Request.SkillId,
            pending.Request.SkillLevel, info.CharacterHandle, pending.Request.Target, pending.Request.X,
            pending.Request.Y, pending.Request.Z, (byte)pending.Request.Layer, SkillPacketType.CastingUpdate, 0, 0,
            info.CharacterHp, info.CharacterMp, total, 0));
    }

    /// <summary>
    /// The effect, <c>ST_Fire</c>, <c>ST_Complete</c> and the cooldown in the skill list. A caster who died, or
    /// a monster target that died while the spell was being cast, drops it instead.
    /// </summary>
    private void Fire(GameClient client, PendingCast cast)
    {
        var info = client.ConnectionInfo;
        var request = cast.Request;
        var fields = cast.Fields;
        var skillLevel = cast.SkillLevel;
        var targetInstanceId = cast.TargetInstanceId;
        var now = ServerClock.Now;

        if (info.CharacterHp <= 0 || Creatures.SummonFall.IsActive(info, now))
        {
            return;
        }

        if (IsPlayerTarget(targetInstanceId) && (!TryHostilePlayer(client, PlayerTargetHandle(targetInstanceId), fields, out var currentTarget, out _)
            || !ReferenceEquals(currentTarget, cast.PlayerTarget) || !PlayerCastInRange(info, fields, currentTarget, now)))
        {
            SendSkill(client, request, fields.Kind, targetInstanceId, SkillPacketType.Cancel, 0, 0);
            return;
        }

        // A ground area has no monster target (-1): only a cast at a monster is dropped with it.
        if (TargetsAMonster(fields.Kind) && targetInstanceId >= 0 && !_monsterState.IsAlive(targetInstanceId))
        {
            SendSkill(client, request, fields.Kind, targetInstanceId, SkillPacketType.Cancel, 0, 0);
            return;
        }

        var energyCost = EnergyCost(fields, skillLevel);
        var beforeEnergy = info.Energy.Count;
        var retention = energyCost > 0 ? EnergyRetention(info, now) + (int)PassiveModifiers.EnergyKept(info.RulePassives) : 0;
        if (!info.Energy.Consume(energyCost, retention > 0 && _random.Next(100) < retention))
        { SendCastFailed(client, request, ResultCode.NotEnoughEnergy); return; }
        if (beforeEnergy != info.Energy.Count) EnergyCounter.Publish(client);

        if (IsChainDamage(fields.EffectType))
        {
            FireChainDamage(client, request, fields, targetInstanceId, skillLevel, now, cast.PlayerTarget,
                fromItem: cast.Item is not null);
            return;
        }

        // The area and multi-hit families run their own fires once the cast delay is over: the delay, the
        // cancel and the pushback above are the same as every other skill's.
        if (IsDamageSequence(fields))
        {
            CastDamageSequence(client, request, fields, targetInstanceId, skillLevel, now, 0, cast.PlayerTarget,
                fromItem: cast.Item is not null);
            return;
        }

        if (IsSupport(fields)) { FireSupport(client, cast, now); return; }

        SkillHit? hit = null;
        var fireSent = false;
        switch (fields.Kind)
        {
            case SkillCastKind.Energy:
                if (info.Energy.Add(skillLevel, EnergyCounter.Capacity(info), now) > 0) EnergyCounter.Publish(client);
                break;
            case SkillCastKind.Buff:
                ApplyBuff(client, fields, skillLevel, now);
                break;
            case SkillCastKind.Aura:
                ToggleAura(client, fields, skillLevel, now);
                break;
            case SkillCastKind.Heal:
                hit = ApplyHeal(client, fields, skillLevel);
                break;
            case SkillCastKind.Debuff:
                ApplyExtendedDebuff(client, request, fields, skillLevel, now, targetInstanceId);
                break;
            case SkillCastKind.PhysicalAttack:
            case SkillCastKind.MagicAttack:
                hit = ApplyAttack(client, fields, skillLevel, request.Target, targetInstanceId);
                break;
            case SkillCastKind.ActivateProp:
                ActivateProp(client, targetInstanceId);
                break;
            case SkillCastKind.PropHeal:
                // It sends its own ST_Fire: a region heal carries one hit per player healed.
                if (!FirePropHeal(client, request, fields, skillLevel, targetInstanceId, now))
                {
                    SendSkill(client, request, fields.Kind, targetInstanceId, SkillPacketType.Cancel, 0, 0);
                    return;
                }

                fireSent = true;
                break;
            case SkillCastKind.RemoveBadState:
                ApplyDispel(client, request, fields, skillLevel, now, targetInstanceId);
                break;
            case SkillCastKind.Hate:
                ApplyHateSkill(client, fields, skillLevel, now, targetInstanceId);
                break;
            case SkillCastKind.Trap:
                PlaceTrap(client, fields, skillLevel, now);
                break;
            case SkillCastKind.RecallSummon:
                FireRecallSummon(client, fields, skillLevel, now);
                break;
            case SkillCastKind.CorpseExplosion:
                FireCorpseExplosion(client, request, fields, skillLevel, now, targetInstanceId);
                fireSent = true;
                break;
            case SkillCastKind.CreateItem:
                FireCreateItem(client, fields);
                break;
            case SkillCastKind.CastingCancel:
                BreakMonsterCast(client, fields, skillLevel, now, targetInstanceId);
                break;
            case SkillCastKind.RespawnMonster:
                RespawnMonsterAt(client, fields, skillLevel, now);
                break;
            case SkillCastKind.StateByItem:
                // STATE_SKILL_FUNCTOR lands on the target the spell has: the caster for a beneficial one (the Grace),
                // a monster or a player for a harmful one (the lunar chip).
                if (fields.IsHarmful) ApplyDebuff(client, fields, skillLevel, now, targetInstanceId);
                else ApplyBuff(client, fields, skillLevel, now);
                break;
            case SkillCastKind.Return:
                // TOWN_PORTAL / RETURN_FEATHER / RETURN_BACK_FEATHER: the item use carries the effect (the feather is
                // spent, the back feather written, the warp), since it knows the item and the character's bag.
                if (cast.Item?.OnFire is not { } onFire)
                {
                    SendSkill(client, request, fields.Kind, targetInstanceId, SkillPacketType.Cancel, 0, 0);
                    return;
                }

                onFire(client);
                break;
            case SkillCastKind.InstanceGame:
                // Instance-game warp/exit spells judge again when they fire: a refusal cancels the cast.
                if (FireInstanceGameSkill(client, request.SkillId) != ResultCode.Success)
                {
                    SendSkill(client, request, fields.Kind, targetInstanceId, SkillPacketType.Cancel, 0, 0);
                    return;
                }

                break;
            case SkillCastKind.Taming:
                if (_creatures?.StartTaming(client, targetInstanceId, skillLevel) != true)
                {
                    SendSkill(client, request, fields.Kind, targetInstanceId, SkillPacketType.Cancel, 0, 0);
                    return;
                }

                break;
            case SkillCastKind.Summon:
            case SkillCastKind.Unsummon:
                var done = fields.Kind == SkillCastKind.Summon
                    ? _creatures?.Summon(client, (uint)targetInstanceId)
                    : _creatures?.Unsummon(client, (uint)targetInstanceId);
                if (done != true)
                {
                    SendSkill(client, request, fields.Kind, targetInstanceId, SkillPacketType.Cancel, 0, 0);
                    return;
                }

                break;
            case SkillCastKind.Resurrection:
                hit = targetInstanceId > 0
                    ? ResurrectPlayer(fields, skillLevel, (uint)targetInstanceId)
                    : null;
                if (hit is null && fields.UseOnSummon)
                {
                    hit = ResurrectSummon(client, fields, skillLevel, request.Target);
                }
                if (hit is null)
                {
                    // The target came back, or left, while the spell was being cast.
                    SendSkill(client, request, fields.Kind, targetInstanceId, SkillPacketType.Cancel, 0, 0);
                    return;
                }

                break;
            default:
                // Every kind is handled above; a new one must not silently behave like a buff.
                _logger.Error("Skill {skillId} has unhandled kind {kind}", request.SkillId, fields.Kind);
                return;
        }

        // The item's own part of the fire (a cost spent, StructSkill::ProcSkill), once the spell landed.
        if (fields.Kind != SkillCastKind.Return)
        {
            cast.Item?.OnFire?.Invoke(client);
        }

        // ProcSkill: a learned spell's price leaves the bag once the spell has landed.
        if (cast.Cost is { } cost && _costs is not null)
        {
            _ = _costs.SpendAsync(client, cost.ItemCode, cost.Count);
        }

        if (!fireSent)
        {
            SendSkill(client, request, fields.Kind, targetInstanceId, SkillPacketType.Fire, 0, 0, hit);
        }

        // Only a buff or an aura moves the caster's stat block. A heal changes HP, which travels as a
        // property; a debuff and an attack land on a monster.
        if (fields.Kind is SkillCastKind.Buff or SkillCastKind.Aura
            || fields.Kind == SkillCastKind.StateByItem && !fields.IsHarmful)
        {
            SendStatRefresh(client, info);
        }

        SendSkill(client, request, fields.Kind, targetInstanceId, SkillPacketType.Complete, 0, 0);

        if (cast.Item is null)
        {
            var cooldown = BuffCurve.CooldownTicks(fields, skillLevel);
            client.Connection.Send(GameCharacterPackets.BuildSkillList(info.CharacterHandle,
                new[] { new SkillListEntry(request.SkillId, skillLevel, cooldown, cooldown) }));
        }

        _logger.Debug("{clientTag} cast {kind} {skillId} level {level}", client.ClientTag, fields.Kind,
            request.SkillId, skillLevel);
    }

    /// <summary>
    /// <c>StructCreature::CastSkill</c>'s range: only a cast on a monster is measured, from body to body,
    /// against <c>cast_range</c> (<see cref="CastRules.InRange"/>). A prop's activation keeps its own checks.
    /// </summary>
    private bool InCastRange(ConnectionInfo info, CastableBuffFields fields, long targetInstanceId, uint now)
    {
        if (IsPlayerTarget(targetInstanceId))
            return ResolvePlayerTarget(targetInstanceId) is { } player && PlayerCastInRange(info, fields, player, now);
        if (fields.Kind == SkillCastKind.Resurrection)
        {
            if (targetInstanceId < 0 && fields.UseOnSummon)
            {
                return true;
            }
            if (_players is null || !_players.Registry.TryResolve((uint)targetInstanceId, out var target))
            {
                return false;
            }

            var (px, py) = info.PositionAt(now);
            var (tx2, ty2) = target.ConnectionInfo.PositionAt(now);
            return CastRules.InRange(fields.CastRange, _statService.Compute(info).Total.AttackRange, px, py,
                CombatRange.PlayerUnitSize, tx2, ty2, CombatRange.PlayerUnitSize, false);
        }

        if (!TargetsAMonster(fields.Kind) || SkillCastRangeRules.AppliesTo(fields.EffectType)
            || !_monsterState.TryGetInstance(targetInstanceId, out var instance))
        {
            return true;
        }

        var (cx, cy) = info.PositionAt(now);
        var (tx, ty) = _monsterState.GetPosition(targetInstanceId);
        var attackRange = _statService.Compute(info).Total.AttackRange;
        return CastRules.InRange(fields.CastRange, attackRange, cx, cy, CombatRange.PlayerUnitSize, tx, ty,
            CombatRange.UnitSize(instance.Size, instance.Scale), _monsterState.IsMoving(targetInstanceId));
    }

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
            SendToSelfAndWatchers(client, GameSkillPackets.BuildAura(handle, (ushort)removed.SkillId, false));
        }

        SendToSelfAndWatchers(client, GameSkillPackets.BuildStateRemoval(handle, removed.StateHandle,
            (uint)removed.StateId));
        SendStatRefresh(client, info);
        client.SendResult(requestId, (ushort)ResultCode.Success);
        AfterPlayerStatesRemoved(client, new[] { removed });

        _logger.Debug("{clientTag} cancelled state {stateCode} through the state window", client.ClientTag,
            request.StateCode);
    }

    /// <summary>
    /// Carries out a prop's script. Validation has already resolved the prop and proven the action is
    /// supported, so this only has to move the player.
    /// </summary>
    private void ActivateProp(GameClient client, long instanceId)
    {
        if (!TryGetPropTemplate(instanceId, out var template))
        {
            return;
        }

        // UseProp: a use taken first (a prop gone or used up meanwhile does nothing), the drops and the script.
        if (_propUse is not null && _fieldPropCatalog.TryGetInstance(instanceId, out _)
            && !_propUse.Use(client, instanceId, template))
        {
            return;
        }

        var action = template.Action;

        // A Vulcanus floor gate opens its window on the gate's own handle.
        if (action.Kind == PropActionKind.EnterOtherInstanceDungeon)
        {
            uint gateHandle;
            lock (client.ConnectionInfo.PropVisibilityLock)
            {
                client.ConnectionInfo.SpawnedProps.TryGetValue(instanceId, out gateHandle);
            }

            _dungeons?.ShowFloorWindow(client, gateHandle, action);
            return;
        }

        if (_dungeons is not null && Dungeons.DungeonService.Handles(action.Kind))
        {
            _ = ActivateDungeonAsync(client, action);
            return;
        }

        switch (action.Kind)
        {
            case PropActionKind.CommonWarpGate:
            case PropActionKind.RunTeleport:
                // The reference scatters arrivals so a crowd does not stack on one point.
                _warpService.Warp(client,
                    action.X + Random.Shared.Next(0, 11),
                    action.Y + Random.Shared.Next(0, 11));
                break;

            case PropActionKind.HuntaholicLobby:
                uint propHandle;
                lock (client.ConnectionInfo.PropVisibilityLock)
                {
                    client.ConnectionInfo.SpawnedProps.TryGetValue(instanceId, out propHandle);
                }

                _huntaholic?.ShowLobbyWindow(client, propHandle);
                break;

            case PropActionKind.EnterDungeon:
            case PropActionKind.ExitDungeon:
                if (_fieldPropCatalog.TryGetDungeonStart(action.DungeonId, out var x, out var y))
                {
                    _warpService.Warp(client, x, y);
                }

                break;
        }
    }

    private async Task ActivateDungeonAsync(GameClient client, PropAction action)
    {
        var result = await _dungeons.ConfirmAsync(client, action);
        if (result != ResultCode.Success) client.SendResult(400, (ushort)result);
    }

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
        if (Combat.StateCombatModifiers.IsSkillBlocked(casterStates, request.SkillId))
        {
            error = ResultCode.NotActable;
            return false;
        }

        if (!_catalog.TryGet(request.SkillId, out fields))
        {
            error = ResultCode.AccessDenied;
            return false;
        }

        if (item is null)
        {
            fields = SkillEnchantCatalog.Apply(fields, info.LearnedSkills);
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
                var bonusLevel = Combat.StateCombatModifiers.BonusSkillLevel(casterStates, request.SkillId);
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
                error = _creatures?.CheckSummon(info, request.Target, fields.Kind == SkillCastKind.Summon)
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

        if (item is null && info.SkillCooldowns.TryGetValue(request.SkillId, out var readyAt)
            && unchecked((int)(now - readyAt)) < 0)
        {
            error = ResultCode.CoolTime;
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

    private static int EffectiveMpCost(ConnectionInfo info, CastableBuffFields fields, int skillLevel)
    {
        var baseCost = BuffCurve.MpCost(fields, skillLevel);
        return info.RulePassives.Count == 0 ? baseCost : PassiveModifiers.CostOf(info.RulePassives, fields.SkillId).Mp(baseCost);
    }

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

            if (fields.EffectType == BuffCatalog.RemoveBadStateWithStateEffect)
            {
                if (SupportAnchor(client, request.Target) is null) { error = ResultCode.NotExist; return false; }
                error = ResultCode.Success; return true;
            }
        }

        if (kind == SkillCastKind.Hate)
        {
            if (fields.EffectType is 901 or 903)
            {
                error = ResultCode.Success;
                return true;
            }
            if (!info.TryResolveMonster(request.Target, out targetInstanceId))
            {
                error = ResultCode.NotExist;
                return false;
            }
            if (!_monsterState.IsAlive(targetInstanceId))
            {
                error = ResultCode.NotActable;
                return false;
            }
            error = ResultCode.Success;
            return true;
        }

        if (kind is SkillCastKind.Trap or SkillCastKind.RecallSummon or SkillCastKind.CreateItem)
        {
            error = ResultCode.Success;
            return true;
        }

        if (kind == SkillCastKind.CorpseExplosion)
        {
            if (request.Target != 0 && info.TryResolveMonster(request.Target, out var corpseId))
            {
                targetInstanceId = corpseId;
            }
            error = ResultCode.Success;
            return true;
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
                if (kind is SkillCastKind.PhysicalAttack or SkillCastKind.MagicAttack or SkillCastKind.Debuff)
                {
                    if (!TryHostilePlayer(client, request.Target, fields, out var player, out error)) return false;
                    targetInstanceId = PlayerTargetId(player.ConnectionInfo.CharacterHandle);
                    return true;
                }
                error = ResultCode.NotExist;
                return false;
            }

            if (!_monsterState.IsAlive(targetInstanceId))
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

    /// <summary>
    /// <c>SKILL_RESURRECTION</c> / <c>SKILL_RESURRECTION_WITH_RECOVER</c> on a dead player: HP and MP from the
    /// skill's variables (<see cref="ResurrectionRules.VitalsBySkill"/>), a share of the death's experience back
    /// (<see cref="ResurrectionRules.SkillExpRatio"/>), where they fell. The hit is <c>SHT_REBIRTH</c>. Null when
    /// the target is no longer there or no longer dead.
    /// </summary>
    private SkillHit? ResurrectPlayer(CastableBuffFields fields, int skillLevel, uint handle)
    {
        if (_players is null || !_players.Registry.TryResolve(handle, out var target)
            || target.ConnectionInfo.CharacterHp > 0)
        {
            return null;
        }

        var info = target.ConnectionInfo;
        var stats = _statService.Compute(info).Total;
        var effect = (Navislamia.Game.DataAccess.Entities.Enums.SkillEffectType)fields.EffectType;
        var previousMp = info.CharacterMp;
        var (hp, mp) = ResurrectionRules.VitalsBySkill(effect, fields.Vars, skillLevel, stats.MaxHp, stats.MaxMp,
            info.CharacterMp);

        info.CharacterHp = hp;
        info.CharacterMp = mp;
        target.SendVitalProperty(GameStatPackets.BuildProperty(info.CharacterHandle, "hp", hp));
        target.SendVitalProperty(GameStatPackets.BuildProperty(info.CharacterHandle, "mp", mp));
        var exp = _leveling?.RestoreDeathExperience(target, ResurrectionRules.SkillExpRatio(effect, fields.Vars,
            skillLevel)) ?? 0;

        _logger.Debug("{clientTag} was resurrected by skill {skillId} with {hp} hp and {exp} exp back",
            target.ClientTag, fields.SkillId, hp, exp);
        return new SkillHit(SkillHitType.Rebirth, handle, hp, hp, IncMp: mp - previousMp,
            RecoveryExp: (int)Math.Min(exp, int.MaxValue), TargetMp: mp);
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

        return TryResolveDeadPlayer(client.ConnectionInfo, targetHandle, out _, out var error)
            ? ResultCode.Success
            : error;
    }

    public bool ApplyItemSkill(GameClient client, int skillId, int skillLevel, uint targetHandle)
    {
        if (_catalog.TryGet(skillId, out var support) && IsSupport(support))
            return ApplySupportItem(client, support, skillLevel, targetHandle);
        if (!_catalog.TryGet(skillId, out var fields) || fields.Kind != SkillCastKind.Resurrection)
        {
            return ApplyItemSkill(client, skillId, skillLevel);
        }

        var level = Math.Max(1, skillLevel);
        var hit = ResurrectPlayer(fields, level, targetHandle);
        if (hit is null)
        {
            return false;
        }

        var info = client.ConnectionInfo;
        var request = new GameActionPackets.SkillRequest((ushort)skillId, info.CharacterHandle, targetHandle,
            info.X, info.Y, info.Z, (sbyte)info.Layer, (byte)level);
        SendSkill(client, request, fields.Kind, targetHandle, SkillPacketType.Fire, 0, 0, hit);
        SendSkill(client, request, fields.Kind, targetHandle, SkillPacketType.Complete, 0, 0);
        return true;
    }

    /// <summary>
    /// Resolves the cast target to a prop this client can see, and applies the reference server's
    /// FieldProp::IsUsable checks.
    /// </summary>
    private bool TryValidateProp(ConnectionInfo info, GameActionPackets.SkillRequest request, SkillCastKind kind,
        out long instanceId, out ResultCode error)
    {
        if (!info.TryResolveProp(request.Target, out instanceId)
            || !TryGetPropTemplate(instanceId, out var template))
        {
            error = ResultCode.NotExist;
            return false;
        }

        // A healing prop has no script: its skill is the effect (REGION_HEAL_BY_FIELD_PROP and friends), either a
        // dynamic prop created on this layer (HuntaHolic) or a static world healing prop (Deathmatch 126001 / 64815).
        if (kind == SkillCastKind.PropHeal
            && (_dynamicProps is null || !_dynamicProps.TryGet(instanceId, out _))
            && !_fieldPropCatalog.TryGetInstance(instanceId, out _))
        {
            error = ResultCode.NotActable;
            return false;
        }

        if (template.ActivateSkillId != request.SkillId
            || !FieldPropUsage.IsUsable(template, info, conditionsJudgedElsewhere: _propUse is not null)
            || _propUse is not null && !_propUse.IsPresent(instanceId)
            || (kind != SkillCastKind.PropHeal && !FieldPropUsage.CanAct(template, _fieldPropCatalog)
                && !(_dungeons is not null && Dungeons.DungeonService.Handles(template.Action.Kind))
                && _propUse?.HasEffects(template) != true))
        {
            error = ResultCode.NotActable;
            return false;
        }

        error = ResultCode.Success;
        return true;
    }

    private bool TryGetPropTemplate(long instanceId, out FieldPropTemplate template)
    {
        if (_fieldPropCatalog.TryGetInstance(instanceId, out var instance))
        {
            return _fieldPropCatalog.TryGetTemplate(instance.PropId, out template);
        }

        if (_dynamicProps is not null && _dynamicProps.TryGet(instanceId, out var dynamic))
        {
            template = dynamic.Template;
            return true;
        }

        template = default;
        return false;
    }

    /// <summary>
    /// The kinds whose target is a monster rather than the caster. Taming is one of them since step 0 of
    /// the socle: the creature spell 4003 is cast at a monster, so an unresolvable handle must answer
    /// <c>NotExist</c> rather than land on the caster.
    /// </summary>
    private static bool TargetsAMonster(SkillCastKind kind)
    {
        return kind is SkillCastKind.Debuff or SkillCastKind.PhysicalAttack or SkillCastKind.MagicAttack
            or SkillCastKind.Taming or SkillCastKind.CastingCancel or SkillCastKind.StateByItem;
    }

    /// <summary>The area and multi-hit damage families, which <see cref="CastDamageSequence"/> resolves.</summary>
    private static bool IsDamageSequence(CastableBuffFields fields) =>
        fields.Kind is SkillCastKind.PhysicalAttack or SkillCastKind.MagicAttack
        && fields.EffectType is not (0 or 125 or 231 or 30001 or 30003);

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

    public bool ApplyItemSkill(GameClient client, int skillId, int skillLevel)
    {
        if (client.ConnectionInfo.CharacterHp <= 0 || !_catalog.TryGet(skillId, out var fields))
            return false;

        var level = Math.Max(1, skillLevel);
        if (IsSupport(fields)) return ApplySupportItem(client, fields, level);
        switch (fields.Kind)
        {
            case SkillCastKind.Energy:
                if (client.ConnectionInfo.Energy.Add(level, EnergyCounter.Capacity(client.ConnectionInfo), ServerClock.Now) > 0) EnergyCounter.Publish(client);
                return true;
            case SkillCastKind.Buff:
                ApplyBuff(client, fields, level, ServerClock.Now);
                SendStatRefresh(client, client.ConnectionInfo);
                return true;
            case SkillCastKind.Heal:
                ApplyHeal(client, fields, level);
                return true;
            default:
                return false;
        }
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
                var (hp, mp) = ResurrectionRules.VitalsByAutoResurrection(rule.Values, buff.StateLevel,
                    info.CharacterMp, maxHp);
                info.CharacterHp = hp;
                info.CharacterMp = mp;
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

    private ResultCode CheckInstanceGameSkill(GameClient client, int skillId)
    {
        if (Deathmatch.DeathmatchRules.IsWarpSkill(skillId)
            || (skillId == Deathmatch.DeathmatchRules.ExitSkill && _deathmatch?.IsInDeathmatch(client) == true))
        {
            return _deathmatch?.CheckInstanceSkill(client, skillId) ?? ResultCode.NotActable;
        }

        return _huntaholic?.CheckInstanceSkill(client, skillId) ?? ResultCode.NotActable;
    }

    private ResultCode FireInstanceGameSkill(GameClient client, int skillId)
    {
        if (Deathmatch.DeathmatchRules.IsWarpSkill(skillId)
            || (skillId == Deathmatch.DeathmatchRules.ExitSkill && _deathmatch?.IsInDeathmatch(client) == true))
        {
            return _deathmatch?.FireInstanceSkill(client, skillId) ?? ResultCode.NotActable;
        }

        return _huntaholic?.FireInstanceSkill(client, skillId) ?? ResultCode.NotActable;
    }

    private void ApplyBuff(GameClient client, CastableBuffFields fields, int skillLevel, uint now)
    {
        var duration = BuffCurve.DurationTicks(fields, skillLevel);
        var stateLevel = BuffCurve.StateLevel(fields, skillLevel);
        ApplyState(client, fields.StateId, fields.SkillId, stateLevel, now, unchecked(now + duration));
    }

    private void ToggleAura(GameClient client, CastableBuffFields fields, int skillLevel, uint now)
    {
        var info = client.ConnectionInfo;
        int activeSkillId;
        lock (info.BuffLock)
        {
            info.ActiveAuras.TryGetValue(fields.ToggleGroup, out activeSkillId);
        }

        var action = AuraToggle.Resolve(activeSkillId, fields.SkillId);
        if (action is AuraAction.TurnOff or AuraAction.Swap)
        {
            RemoveAura(client, activeSkillId, fields.ToggleGroup);
        }

        if (action == AuraAction.TurnOff)
        {
            return;
        }

        var stateLevel = BuffCurve.StateLevel(fields, skillLevel);
        lock (info.BuffLock)
        {
            info.ActiveAuras[fields.ToggleGroup] = fields.SkillId;
        }

        SendToSelfAndWatchers(client, GameSkillPackets.BuildAura(info.CharacterHandle, (ushort)fields.SkillId,
            true));
        if (SelectSupportTargets(client, info.CharacterHandle, fields, now)
            .Any(t => t.Summon is null && ReferenceEquals(t.Owner, client)))
            ApplyState(client, fields.StateId, fields.SkillId, stateLevel, now, NeverExpires);
        PulseSupportAura(client, fields, now);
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
        ActiveBuff? state = null;

        lock (info.BuffLock)
        {
            info.ActiveAuras.Remove(toggleGroup);

            var index = info.ActiveBuffs.FindIndex(buff => buff.SkillId == skillId);
            if (index >= 0)
            {
                state = info.ActiveBuffs[index];
                info.ActiveBuffs.RemoveAt(index);
            }
        }

        SendToSelfAndWatchers(client, GameSkillPackets.BuildAura(info.CharacterHandle, (ushort)skillId, false));
        if (state.HasValue)
        {
            SendToSelfAndWatchers(client, GameSkillPackets.BuildStateRemoval(info.CharacterHandle,
                state.Value.StateHandle, (uint)state.Value.StateId));
        }
    }

    private SkillHit ApplyHeal(GameClient client, CastableBuffFields fields, int skillLevel)
    {
        var info = client.ConnectionInfo;
        var stats = _statService.Compute(info).Total;
        var maxHp = (int)stats.MaxHp;

        var baseHeal = HealCurve.Amount(fields.Vars, skillLevel, stats.MagicPoint, maxHp);
        var casterStates = ActiveStatesOf(info);
        var (stateHealMult, stateHealFlat) = Combat.StateCombatModifiers.HealBonus(casterStates, casterStates);
        var heal = (int)((baseHeal * PassiveModifiers.Heals(info.RulePassives).Hp + stateHealFlat) * stateHealMult);
        var healed = Math.Min(heal, Math.Max(0, maxHp - info.CharacterHp));
        info.CharacterHp += healed;

        // AddHateToEnemyList: the healed player's enemies now hate the healer too.
        var hateMult = Combat.StateCombatModifiers.HateMultiplier(casterStates);
        _monsterState.AddHateFromHelp(client, client,
            (int)(HateRules.SkillHate(fields.HateMod, fields.HateBasic, fields.HatePerSkl, skillLevel, healed) * hateMult));

        client.SendVitalProperty(GameStatPackets.BuildProperty(info.CharacterHandle, "hp", info.CharacterHp));
        return new SkillHit(SkillHitType.AddHp, info.CharacterHandle, info.CharacterHp, healed);
    }

    /// <summary>
    /// An offensive skill computes its own base damage and bonuses (<see cref="SkillDamageCurve"/>), then
    /// rolls through the same <see cref="ICombatService.RollHit"/> as a swing and lands through
    /// <see cref="ICombatService.ApplyDamage"/>, so death, drops, reward and respawn stay in one place.
    /// </summary>
    private SkillHit ApplyAttack(GameClient client, CastableBuffFields fields, int skillLevel,
        uint targetHandle, long instanceId)
    {
        var info = client.ConnectionInfo;
        var stats = _statService.Compute(info).Total;
        var magical = fields.Kind == SkillCastKind.MagicAttack;
        var targetLevel = _monsterState.TryGetInstance(instanceId, out var instance) ? instance.Level : 0;

        var now = ServerClock.Now;
        var baseDamage = SkillDamageCurve.BaseDamage(fields, skillLevel, stats.AttackPointRight, stats.MagicPoint);
        if (ResolvePlayerTarget(instanceId) is { } player)
        {
            var mult = ExtendedDamageMultiplier(fields, skillLevel, player, -1);
            var playerHit = _combatService.RollPlayerHit(client, player, baseDamage * mult,
                magical ? DamageKind.Magical : DamageKind.Physical,
                SkillDamageCurve.HitBonus(fields, info.CharacterLevel, player.ConnectionInfo.CharacterLevel),
                SkillDamageCurve.CriticalBonus(fields, skillLevel), fields.ElementalType);
            _ethereal?.Hit(client, true, playerHit.Damage, EtherealHit.Skill,
                competing: WearsAsInCompetition(client, player));
            var hp = _combatService.DamagePlayerByPlayer(client, player, playerHit.Damage, magical);
            ProduceAttackEnergy(client, fields, skillLevel);
            SkillHitProcs(client, player, instanceId, playerHit, fields);
            ApplyExtendedAttackEffects(client, fields, skillLevel, playerHit, player, -1, hp, now);
            return new SkillHit(magical ? SkillHitType.MagicDamage : SkillHitType.Damage, targetHandle, hp,
                playerHit.Damage, (byte)playerHit.Flags, ElementalType: (byte)fields.ElementalType);
        }
        var monsterMult = ExtendedDamageMultiplier(fields, skillLevel, null, instanceId);
        var hit = _combatService.RollElementalHit(client, instanceId, baseDamage * monsterMult,
            magical ? DamageKind.Magical : DamageKind.Physical,
            SkillDamageCurve.HitBonus(fields, info.CharacterLevel, targetLevel),
            SkillDamageCurve.CriticalBonus(fields, skillLevel), fields.ElementalType);

        ProduceAttackEnergy(client, fields, skillLevel);
        var hate = HateRules.SkillHate(fields.HateMod, fields.HateBasic, fields.HatePerSkl, skillLevel, hit.Damage);
        var targetHp = _combatService.ApplyDamage(client, instanceId, targetHandle, hit.Damage, hate);
        _ethereal?.Hit(client, true, hit.Damage, EtherealHit.Skill);
        SkillHitProcs(client, null, instanceId, hit, fields);
        ApplyExtendedAttackEffects(client, fields, skillLevel, hit, null, instanceId, targetHp, now);
        var type = magical ? SkillHitType.MagicDamage : SkillHitType.Damage;

        return new SkillHit(type, targetHandle, targetHp, hit.Damage, (byte)hit.Flags, ElementalType: (byte)fields.ElementalType);
    }

    /// <summary><c>StructSkill::ProcSkill</c> calls <c>OnAttack</c> for each damage result that did not miss.</summary>
    private void SkillHitProcs(GameClient client, GameClient victim, long monster, HitResult hit, CastableBuffFields fields) =>
        NotifySkillHit(new Combat.CombatActor(client), victim is null
            ? new Combat.CombatActor(client, MonsterId: monster) : new Combat.CombatActor(victim), fields, hit);

    private static void ProduceAttackEnergy(GameClient client, CastableBuffFields fields, int skillLevel)
    {
        var info = client.ConnectionInfo;
        if (fields.EffectType is 125 or 30003)
        {
            var count = fields.EffectType == 30003
                ? (int)(SupportVar(fields, 4) + SupportVar(fields, 5) * skillLevel)
                : (int)Math.Ceiling(SupportVar(fields, 6) + SupportVar(fields, 7) * skillLevel);
            if (info.Energy.Add(count, EnergyCounter.Capacity(info), ServerClock.Now) > 0) EnergyCounter.Publish(client);
        }
    }

    /// <summary>A hit in a duel or in the arena wears the gear at the reduced competition rate.</summary>
    private bool WearsAsInCompetition(GameClient client, GameClient opponent) =>
        _compete?.AreCompeting(client, opponent) == true || _deathmatch?.IsInDeathmatch(opponent) == true;

    private void CastDamageSequence(GameClient client, GameActionPackets.SkillRequest request,
        CastableBuffFields fields, long targetId, int level, uint now, uint castDelay, GameClient primaryPlayer = null,
        bool fromItem = false)
    {
        var info = client.ConnectionInfo;
        var layer = info.Layer;
        var caster = info.CharacterHandle;
        var area = SkillAreaRules.Area(fields);
        var count = SkillAreaRules.FireCount(fields, level);
        var ground = fields.EffectType == 271;
        var created = false;
        var targetLife = _monsterState.LifeVersion(targetId);
        uint startedAt = 0;
        float groundMagic = 0;
        var (fixedX, fixedY) = fields.RequiredTarget == 0 ? SkillCastRangeRules.PlayerPosition(info, now)
            : primaryPlayer is not null ? SkillCastRangeRules.PlayerPosition(primaryPlayer.ConnectionInfo, now)
            : targetId >= 0 ? _monsterState.GetPosition(targetId) : (request.X, request.Y);
        request = request with { X = fixedX, Y = fixedY, Target = fields.RequiredTarget == 0 ? caster : request.Target };
        lock (_lock) _casting.Add(client);
        void Finish()
        {
            if (!ground || !created) lock (_lock) _casting.Remove(client);
            if (info.CharacterHandle == caster && (!ground || !created))
                SendDamageSkill(client, request, fields, targetId, SkillPacketType.Complete, Array.Empty<(long, SkillHit)>());
        }
        bool Fire(uint tick)
        {
            if (info.CharacterHandle != caster || info.CharacterHp <= 0 || info.Layer != layer) return false;
            if (_players is not null && (!_players.Registry.TryResolve(caster, out var current) || !ReferenceEquals(current, client))) return false;
            if (!ground && primaryPlayer is not null && (!TryHostilePlayer(client, PlayerTargetHandle(targetId), fields, out var active, out _)
                || !ReferenceEquals(active, primaryPlayer) || !PlayerCastInRange(info, fields, primaryPlayer, tick))) return false;
            if (!ground && targetId >= 0 && (!_monsterState.IsAlive(targetId) || _monsterState.GetHp(targetId) <= 0
                || _monsterState.LifeVersion(targetId) != targetLife)) return false;
            if (ground)
            {
                if (!created)
                {
                    created = true;
                    startedAt = tick;
                    groundMagic = _statService.Compute(info).Total.MagicPoint;
                    _effects.Track(new GroundSkillProp(fixedX, fixedY, request.Z, layer, tick,
                        SkillAreaRules.Duration(fields, level), fields.SkillId,
                        () => _players?.Registry.Clients ?? new[] { client },
                        recipient =>
                        {
                            if (ReferenceEquals(recipient, client)) return caster;
                            lock (recipient.ConnectionInfo.PlayerVisibilityLock)
                                return recipient.ConnectionInfo.SpawnedPlayers.ContainsKey(caster) ? caster : 0;
                        },
                        () => info.CharacterHandle == caster && info.CharacterHp > 0 && info.Layer == layer
                            && (_players is null || (_players.Registry.TryResolve(caster, out var owner) && ReferenceEquals(owner, client)))), tick);
                    SendDamageSkill(client, request, fields, targetId, SkillPacketType.Fire, Array.Empty<(long, SkillHit)>());
                    lock (_lock) _casting.Remove(client);
                    SendDamageSkill(client, request, fields, targetId, SkillPacketType.Complete, Array.Empty<(long, SkillHit)>());
                }
                if (unchecked((int)(tick - startedAt)) > SkillAreaRules.Duration(fields, level)) return false;
            }
            var (tx, ty) = ground ? (fixedX, fixedY)
                : primaryPlayer is not null ? SkillCastRangeRules.PlayerPosition(primaryPlayer.ConnectionInfo, tick)
                : targetId < 0 ? (fixedX, fixedY) : _monsterState.GetPosition(targetId);
            if (IsChargeSkill(fields.EffectType))
            {
                ApplyChargeMovement(client, tx, ty, tick);
            }
            var stats = _statService.Compute(info).Total;
            var damage = SkillAreaRules.Damage(fields, level, stats.AttackPointRight, ground ? groundMagic : stats.MagicPoint);
            var targets = new List<DamageTarget>();
            if (SkillAreaRules.IsArea(fields.EffectType))
            {
                var (cx, cy) = SkillCastRangeRules.PlayerPosition(info, tick);
                var (ox, oy) = area.TargetOrigin ? (tx, ty) : (cx, cy);
                var candidates = _monsterState.WithinCurrentRange(ox, oy, area.Radius)
                    .Where(m => m.Layer == layer).Select(m => new DamageTarget(m.InstanceId, m))
                    .Concat(HostileDamagePlayers(client, fields));
                targets = SkillAreaRules.Select(candidates, area,
                    cx, cy, tx, ty, t => DamagePosition(t, tick), ref damage, _random);
            }
            else if (primaryPlayer is not null) targets.Add(new DamageTarget(targetId, Player: primaryPlayer));
            else if (_monsterState.TryGetInstance(targetId, out var single)) targets.Add(new DamageTarget(targetId, single));
            var hits = new List<(long, SkillHit)>();
            foreach (var target in targets.Take(255))
            {
                var handle = DamageHandle(client, target.Id);
                if (!DamageTargetAlive(client, fields, target)) continue;
                var repetitions = SkillAreaRules.IsAtOnceMultiple(fields.EffectType) ? count : 1;
                for (var i = 0; i < repetitions && DamageTargetAlive(client, fields, target); i++)
                {
                    var magical = fields.Kind == SkillCastKind.MagicAttack;
                    var kind = magical ? DamageKind.Magical : DamageKind.Physical;
                    var accuracy = SkillDamageCurve.HitBonus(fields, info.CharacterLevel, target.Level);
                    var critical = SkillDamageCurve.CriticalBonus(fields, level);
                    var mult = ExtendedDamageMultiplier(fields, level, target.Player, target.Id);
                    var hit = target.Player is { } player
                        ? _combatService.RollPlayerHit(client, player, damage * mult, kind, accuracy, critical, fields.ElementalType)
                        : _combatService.RollElementalHit(client, target.Id, damage * mult, kind, accuracy, critical, fields.ElementalType);
                    _ethereal?.Hit(client, true, hit.Damage, EtherealHit.Skill,
                        competing: target.Player is { } opponent && WearsAsInCompetition(client, opponent));
                    var hp = target.Player is { } victim
                        ? _combatService.DamagePlayerByPlayer(client, victim, hit.Damage, magical)
                        : _combatService.ApplyDamage(client, target.Id, handle, hit.Damage,
                            HateRules.SkillHate(fields.HateMod, fields.HateBasic, fields.HatePerSkl, level, hit.Damage));
                    SkillHitProcs(client, target.Player, target.Id, hit, fields);
                    ApplyExtendedAttackEffects(client, fields, level, hit, target.Player, target.Id, hp, tick);
                    hits.Add((target.Id, new SkillHit(magical ? SkillHitType.MagicDamage : SkillHitType.Damage,
                        handle, hp, hit.Damage, (byte)hit.Flags, ElementalType: (byte)fields.ElementalType)));
                    if (hp <= 0) break;
                }
            }
            SendDamageSkill(client, request, fields, targetId, ground ? SkillPacketType.RegionFire : SkillPacketType.Fire,
                hits, SkillAreaRules.IsAtOnceMultiple(fields.EffectType) ? (byte)count : (byte)1);
            return true;
        }
        var sequential = SkillAreaRules.IsSequential(fields.EffectType) || ground;
        _effects.Schedule(unchecked(now + castDelay), SkillAreaRules.Interval(fields), sequential ? count : 1, Fire, Finish);
        // An item's cast (a bomb) arms no spell cool-down (StructSkill::Cast, !m_hCastItem).
        if (!fromItem)
        {
            var cooldown = BuffCurve.CooldownTicks(fields, level);
            client.Connection.Send(GameCharacterPackets.BuildSkillList(info.CharacterHandle,
                new[] { new SkillListEntry(fields.SkillId, (byte)level, cooldown, cooldown) }));
        }

        if (castDelay == 0) _effects.Tick(now);
    }

    private void SendDamageSkill(GameClient client, GameActionPackets.SkillRequest request, CastableBuffFields fields,
        long targetId, SkillPacketType type, IReadOnlyList<(long InstanceId, SkillHit Hit)> hits, byte fireCount = 1)
    {
        byte[] Frame(GameClient recipient)
        {
            var mapped = hits.Select(h => (h.Hit, Handle: DamageHandle(recipient, h.InstanceId)))
                .Where(h => h.Handle != 0).Select(h => h.Hit with { TargetHandle = h.Handle }).ToArray();
            for (var i = 0; i < mapped.Length; i++)
            {
                if (mapped[i].Type is SkillHitType.ChainDamage or SkillHitType.ChainMagicDamage)
                    mapped[i] = mapped[i] with { From = i == 0 ? client.ConnectionInfo.CharacterHandle : mapped[i - 1].TargetHandle };
            }
            var target = targetId != -1 ? DamageHandle(recipient, targetId) : request.Target;
            return GameSkillPackets.BuildSkill(request.SkillId, request.SkillLevel, client.ConnectionInfo.CharacterHandle,
                target, request.X, request.Y, request.Z, (byte)request.Layer, type, 0, 0,
                client.ConnectionInfo.CharacterHp, client.ConnectionInfo.CharacterMp, hits: mapped,
                multiple: SkillAreaRules.IsSequential(fields.EffectType), range: SkillAreaRules.Area(fields).Radius, fireCount: fireCount);
        }
        client.Connection.Send(Frame(client));
        if (_players is not null)
        {
            var recipients = new HashSet<GameClient>(_players.Observers(client));
            foreach (var other in _players.Registry.Clients)
                if (hits.Any(h => DamageHandle(other, h.InstanceId) != 0)) recipients.Add(other);
            recipients.Remove(client);
            foreach (var other in recipients)
                if (other.ConnectionInfo.Layer == client.ConnectionInfo.Layer) other.Connection.Send(Frame(other));
        }
    }

    /// <summary>
    /// <c>REMOVE_BAD_STATE_SKILL_FUNCTOR</c> (StructSkill.cpp:513-532): state var0, then var4..var8 until a zero, each
    /// removed when its level is at most var1 + var2 x level (+ var3 x enhance, none here). On the caster: the target
    /// was validated as the caster.
    /// </summary>
    private void RemoveBadStates(GameClient client, CastableBuffFields fields, int skillLevel)
    {
        var vars = fields.Vars ?? Array.Empty<decimal>();
        decimal Var(int i) => i < vars.Length ? vars[i] : 0m;
        var cap = (int)(Var(1) + Var(2) * skillLevel);
        var codes = new List<int> { (int)Var(0) };
        for (var i = 4; i < 9 && Var(i) != 0; i++) codes.Add((int)Var(i));
        var info = client.ConnectionInfo;
        foreach (var code in codes.Where(c => c > 0))
        {
            bool removable;
            lock (info.BuffLock)
            {
                removable = info.ActiveBuffs.Exists(b => b.StateId == code && b.StateLevel <= cap);
            }

            if (removable) RemoveState(client, code);
        }
    }

    /// <summary>
    /// <c>StructSkill::CASTING_CANCEL_WITH_ADD_STATE</c> (StructSkill.cpp:7032-7062): the monster's cast breaks when its
    /// family matches var0 (1 physical, 2 magical, 99 any) and a draw under var1 + var2 x level comes up; then, under
    /// var11 + var12 x level, state var4 at level var5 + var6 x level for var8 seconds (read as seconds, like every
    /// duration column: not established for this field).
    /// </summary>
    private void BreakMonsterCast(GameClient client, CastableBuffFields fields, int skillLevel, uint now, long instanceId)
    {
        if (IsPlayerTarget(instanceId)) return;
        var vars = fields.Vars ?? Array.Empty<decimal>();
        decimal Var(int i) => i < vars.Length ? vars[i] : 0m;
        var rate = (int)(Var(1) + Var(2) * skillLevel);
        if (_random.Next(100) >= rate || !_monsterState.TryInterruptCast(instanceId, (int)Var(0)))
        {
            return;
        }

        var stateId = (int)Var(4);
        if (stateId <= 0 || _random.Next(100) >= (int)(Var(11) + Var(12) * skillLevel)) return;
        // The state lands as a debuff would (icon to the watchers, stacking), at the breaker's own level and time.
        var level = (int)(Var(5) + Var(6) * skillLevel);
        ApplyDebuff(client, fields with
        {
            StateId = stateId, StateSecond = Var(8), StateSecondPerLevel = 0m, StateLevelBase = level,
            StateLevelPerSkill = 0m, ProbabilityOnHit = 100, ProbabilityIncBySlv = 0
        }, skillLevel, now, instanceId);
    }

    /// <summary>
    /// <c>StructSkill::RESPAWN_MONSTER</c>, <c>EF_RESPAWN_MONSTER_WITH_DIFF_CODE</c> (StructSkill.cpp:7155-7202): monster
    /// var(level - 1), level 1 to 20, appears where the caster stands unless it is blocked, for good (no respawn).
    /// </summary>
    private void RespawnMonsterAt(GameClient client, CastableBuffFields fields, int skillLevel, uint now)
    {
        if (skillLevel is < 1 or > 20 || fields.Vars is null || fields.Vars.Length < skillLevel) return;
        var monsterId = (int)fields.Vars[skillLevel - 1];
        var info = client.ConnectionInfo;
        var (x, y) = info.PositionAt(now);
        if (monsterId <= 0 || _monsterState.IsBlockedPoint(x, y) || _worldEffects is null) return;
        _worldEffects.SpawnMonsters(monsterId, 1, x, y, info.Layer, 0);
    }

    private void ApplyDebuff(GameClient client, CastableBuffFields fields, int skillLevel, uint now,
        long instanceId)
    {
        if (IsPlayerTarget(instanceId))
        {
            if (ResolvePlayerTarget(instanceId) is { } player) ApplyPlayerDebuff(client, player, fields, skillLevel, now);
            return;
        }
        var info = client.ConnectionInfo;

        // STATE_SKILL_FUNCTOR::onCreature: a harmful state has to land first (CastRules.StateLandingChance).
        var targetLevel = _monsterState.TryGetInstance(instanceId, out var instance) ? instance.Level : 0;
        var chance = CastRules.StateLandingChance(fields.EffectType, _statService.Compute(info).Total.MagicAccuracy,
            _combatService.GetMonsterStats(instanceId)?.MagicAvoid ?? 0f,
            SkillDamageCurve.HitBonus(fields, info.CharacterLevel, targetLevel), fields.ProbabilityOnHit,
            fields.ProbabilityIncBySlv, skillLevel);
        if (!CastRules.StateLands(chance, _random.Next(100)))
        {
            _logger.Debug("{clientTag} debuff {skillId} was resisted (chance {chance})", client.ClientTag,
                fields.SkillId, chance);
            return;
        }

        // The state skill draws the monster's attention whether or not the state then stacks.
        _monsterState.AddHate(instanceId, client,
            HateRules.SkillHate(fields.HateMod, fields.HateBasic, fields.HatePerSkl, skillLevel, 0));

        var duration = BuffCurve.DurationTicks(fields, skillLevel);
        var stateLevel = BuffCurve.StateLevel(fields, skillLevel);
        if (!_monsterState.TryAddState(instanceId, fields.StateId, fields.SkillId, stateLevel, now,
                unchecked(now + duration), _stateCatalog.GetRule(fields.StateId), _stateCatalog.GetRule,
                out var state, out var displaced, info.CharacterHandle, NewStatePulse(fields.StateId, now, info.CharacterHandle, client)))
        {
            return;
        }

        stateLevel = state.StateLevel;
        var handle = info.GetMonsterHandle(instanceId);
        if (handle != 0)
        {
            foreach (var old in displaced)
            {
                client.Connection.Send(GameSkillPackets.BuildStateRemoval(handle, old.StateHandle, (uint)old.StateId));
            }

            client.Connection.Send(GameSkillPackets.BuildState(handle, state.StateHandle,
                (uint)state.StateId, (ushort)stateLevel, state.EndTick, now));
        }

        // The players watching see the debuff on the monster too, under their own handle for it.
        foreach (var old in displaced)
        {
            ObserverFrames.SendMonsterFrame(_players, client, instanceId, (_, watcherHandle) =>
                GameSkillPackets.BuildStateRemoval(watcherHandle, old.StateHandle, (uint)old.StateId));
        }

        ObserverFrames.SendMonsterFrame(_players, client, instanceId, (_, watcherHandle) =>
            GameSkillPackets.BuildState(watcherHandle, state.StateHandle, (uint)state.StateId, (ushort)stateLevel,
                state.EndTick, now));
    }

    /// <summary>
    /// Puts a state on the player under the official stacking rule (<see cref="StateStacking"/>, result 9
    /// on a refusal): the states it displaces are taken off on the wire, the same state is refreshed in place,
    /// and a stun-like state breaks the cast in progress (<see cref="CastRules.InterruptsCasting"/>).
    /// </summary>
    private bool ApplyState(GameClient client, int stateId, int skillId, int stateLevel, uint now,
        uint endTick, uint sourceHandle = 0, bool projection = false, StatePulse suppliedPulse = null)
    {
        var info = client.ConnectionInfo;
        var rule = _stateCatalog.GetRule(stateId);
        if (_deathmatch?.IsInDeathmatch(client) == true && Deathmatch.DeathmatchRules.IsStateBlockedInDeathmatch(rule.TimeType))
        {
            return false;
        }

        if (info.RulePassives.Count > 0)
        {
            var resist = PassiveModifiers.ResistChance(info.RulePassives, stateId);
            if (resist > 0f && _random.Next(100) < (int)resist)
            {
                return false;
            }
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

            info.ActiveBuffs.Add(new ActiveBuff(stateHandle, stateId, skillId, level, now, endTick, sourceHandle, projection, pulse));
        }

        foreach (var state in displaced)
        {
            SendToSelfAndWatchers(client, GameSkillPackets.BuildStateRemoval(info.CharacterHandle, state.StateHandle,
                (uint)state.StateId));
        }

        // An aura has no deadline: the wire wants -1, which is what uint.MaxValue writes.
        SendToSelfAndWatchers(client, GameSkillPackets.BuildState(info.CharacterHandle, stateHandle,
            (uint)stateId, (ushort)level, endTick, now));

        if (CastRules.InterruptsCasting(stateId, rule.EffectType, rule.Values))
        {
            CancelCast(client);
        }

        return true;
    }

    /// <summary>
    /// A frame about the player's own states (505) or auras (407), for the player and every player who sees
    /// them (icons): NGemity broadcasts them to the region. Always called outside <c>BuffLock</c>: the
    /// visibility takes an observer's lock and then that lock.
    /// </summary>
    private void SendToSelfAndWatchers(GameClient client, byte[] frame)
    {
        if (_players is null)
        {
            client.Connection.Send(frame);
            return;
        }

        _players.SendToObservers(client, frame, includeSelf: true);
    }

    /// <summary>
    /// One step of a cast, to the caster and to the players who see them: a cast on the caster goes out as is,
    /// a cast on a monster is rebuilt with each observer's handle for it, and a prop activation stays the
    /// caster's (a prop's handle is per client too, and nothing tracks which observer streams which prop).
    /// </summary>
    private void SendSkill(GameClient client, GameActionPackets.SkillRequest request, SkillCastKind kind,
        long targetInstanceId, SkillPacketType type, int mpCost, uint castDelay, SkillHit? hit = null)
    {
        var info = client.ConnectionInfo;
        byte[] Frame(uint target, SkillHit? frameHit) => GameSkillPackets.BuildSkill((ushort)request.SkillId,
            request.SkillLevel, info.CharacterHandle, target, request.X, request.Y, request.Z, (byte)request.Layer,
            type, 0, mpCost, info.CharacterHp, info.CharacterMp, castDelay, 0, frameHit);

        client.Connection.Send(Frame(request.Target, hit));

        if (IsPlayerTarget(targetInstanceId))
        {
            var recipients = _players is null ? new HashSet<GameClient>() : new HashSet<GameClient>(_players.Observers(client));
            if (ResolvePlayerTarget(targetInstanceId) is { } player) recipients.Add(player);
            recipients.Remove(client);
            foreach (var recipient in recipients)
                if (recipient.ConnectionInfo.Layer == info.Layer)
                    recipient.Connection.Send(Frame(DamageHandle(recipient, targetInstanceId), hit));
            return;
        }

        switch (kind)
        {
            case SkillCastKind.PhysicalAttack or SkillCastKind.MagicAttack or SkillCastKind.Debuff
                or SkillCastKind.Taming:
                ObserverFrames.SendMonsterFrame(_players, client, targetInstanceId, (_, handle) =>
                    Frame(handle, hit is { } monsterHit ? monsterHit with { TargetHandle = handle } : null));
                break;
            case SkillCastKind.Buff or SkillCastKind.Aura or SkillCastKind.Heal or SkillCastKind.Resurrection
                or SkillCastKind.Summon or SkillCastKind.Unsummon:
                _players?.SendToObservers(client, Frame(request.Target, hit));
                break;
        }
    }

    private static void SendCastFailed(GameClient client, GameActionPackets.SkillRequest request,
        ResultCode error)
    {
        var info = client.ConnectionInfo;
        client.Connection.Send(GameSkillPackets.BuildSkill((ushort)request.SkillId, request.SkillLevel,
            request.Caster, request.Target, request.X, request.Y, request.Z, (byte)request.Layer,
            SkillPacketType.Casting, 0, 0, info.CharacterHp, info.CharacterMp, 0, (ushort)error));
    }

    private void SendStatRefresh(GameClient client, ConnectionInfo info)
    {
        _statService.RefreshBuffs(info);
        var stats = _statService.Compute(info);
        var handle = info.CharacterHandle;

        lock (info.ProgressLock)
        {
            info.CharacterMaxHp = SupportAmount(stats.Total.MaxHp);
            info.CharacterHp = Math.Min(info.CharacterHp, info.CharacterMaxHp);
            info.CharacterMp = Math.Min(info.CharacterMp, SupportAmount(stats.Total.MaxMp));
        }

        client.Connection.Send(GameStatPackets.BuildStatInfo(handle, stats.Total, StatInfoType.Total));
        client.Connection.Send(GameStatPackets.BuildStatInfo(handle, stats.ByItem, StatInfoType.ByItem));
        SendToSelfAndWatchers(client, GameStatPackets.BuildProperty(handle, "max_hp", info.CharacterMaxHp));
        SendToSelfAndWatchers(client, GameStatPackets.BuildProperty(handle, "max_mp", SupportAmount(stats.Total.MaxMp)));
        SendToSelfAndWatchers(client, GameStatPackets.BuildProperty(handle, "hp", info.CharacterHp));
        SendToSelfAndWatchers(client, GameStatPackets.BuildProperty(handle, "mp", info.CharacterMp));
    }

    private async Task RunAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(TickIntervalMs));
        while (await timer.WaitForNextTickAsync())
        {
            try
            {
                using var _ = Navislamia.Game.Network.ServerMetrics.Tick("buffs");
                var now = ServerClock.Now;
                ProcessBuffs(now);
            }
            catch (Exception exception)
            {
                _logger.Error(exception, "The buff expiry tick failed");
            }
        }
    }

    private async Task RunCastsAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(CastTickIntervalMs));
        while (await timer.WaitForNextTickAsync())
        {
            try
            {
                using var _ = Navislamia.Game.Network.ServerMetrics.Tick("casts");
                var now = ServerClock.Now;
                ProcessPeriodicStates(now);
                ProcessCasts(now);
            }
            catch (Exception exception)
            {
                _logger.Error(exception, "The cast tick failed");
            }
        }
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

        foreach (var client in clients)
        {
            var info = client.ConnectionInfo;
            List<ActiveBuff> expired = null;

            lock (info.BuffLock)
            {
                for (var i = info.ActiveBuffs.Count - 1; i >= 0; i--)
                {
                    var buff = info.ActiveBuffs[i];
                    if (buff.EndTick == NeverExpires || unchecked((int)(now - buff.EndTick)) < 0
                        || (now == buff.EndTick && _stateCatalog.Periodic(buff.StateId).Supported))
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
                continue;
            }

            foreach (var buff in expired)
            {
                SendToSelfAndWatchers(client, GameSkillPackets.BuildStateRemoval(info.CharacterHandle,
                    buff.StateHandle, (uint)buff.StateId));
            }

            SendStatRefresh(client, info);
            AfterPlayerStatesRemoved(client, expired);
        }
    }

    private void ExpireMonsterStates(uint now)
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
                    SendToSelfAndWatchers(client, GameSkillPackets.BuildStateRemoval(handle, state.StateHandle,
                        (uint)state.StateId));
                }
            }
        }
    }
}
