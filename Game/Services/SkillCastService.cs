using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets;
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

    private readonly IDonationRewardService _donationRewards;
    private readonly WorldEvents.WorldEventBook _worldEvents;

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
        Deathmatch.IDeathmatchEvents deathmatch = null, IDonationRewardService donationRewards = null,
        WorldEvents.WorldEventBook worldEvents = null)
    {
        _worldEvents = worldEvents;
        _deathmatch = deathmatch;
        _donationRewards = donationRewards;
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
            PeriodicLoop.Start("buffs", TimeSpan.FromMilliseconds(TickIntervalMs), () => ProcessBuffs(ServerClock.Now));
            PeriodicLoop.Start("casts", TimeSpan.FromMilliseconds(CastTickIntervalMs), () =>
            {
                var now = ServerClock.Now;
                PeriodicLoop.Step("casts", () => ProcessPeriodicStates(now));
                ProcessCasts(now);
            });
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
        // A learned spell paid in items is judged on the bag first, which only the database knows.
        if (_costs is not null && request.Caster == client.ConnectionInfo.CharacterHandle
            && _catalog.TryGet(request.SkillId, out var paid)
            && (paid.Kind == SkillCastKind.StateByItem || BagCost(paid, 1) is not null))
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
    /// <c>StructSkill::Cast</c> for a learned spell with a price in items: the level asked within the learned one, then
    /// <c>NOT_ENOUGH_ITEM</c> unless the bag holds the units (<c>cost_item</c>, or <c>var(level)</c> of item <c>var0</c> for
    /// an <c>EF_ADD_STATE_BY_USING_ITEM</c>); they are erased when the spell fires (<c>ProcSkill</c>).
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
                   or SkillCastKind.RespawnMonster or SkillCastKind.StateByItem or SkillCastKind.Taming
               || (fields.Kind is SkillCastKind.Buff or SkillCastKind.Heal && fields.DelayCast > 0);
    }

    public bool TryGetItemCost(int skillId, int skillLevel, out int itemCode, out long count)
    {
        itemCode = 0;
        count = 0;
        if (!_catalog.TryGet(skillId, out var fields)) return false;
        if (fields.Kind != SkillCastKind.StateByItem)
        {
            if (BagCost(fields, skillLevel) is not { } cost) return false;
            (itemCode, count) = cost;
            return true;
        }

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
        var cost = TryGetItemCost(skillId, level, out var costCode, out var count) ? new ItemCost(costCode, count) : null;
        TryCast(client, request, false, new ItemCast(level, itemHandle, onFire), out var failure, cost);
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
            _logger.Debug("{clientTag} cast of {skillId} (target {target}) refused: {code}",
                client.ClientTag, request.SkillId, request.Target, code);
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
            if (_casting.Contains(client) || info.IsUsingSkill)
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

        var castDelay = CastDelay(info, fields, skillLevel, item is not null);
        if (item is null)
        {
            castDelay = (uint)(castDelay * BoostOf(new EffectSource(client), fields)
                .CastingOf(BuffCurve.CastDelayTicks(fields, skillLevel)));
        }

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
        { PlayerTarget = ResolvePlayerTarget(targetInstanceId), Item = item }.Costing(cost);
        PlantCaster(client);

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
        if (item is null) SpendNeededState(client, null, fields);
        info.Vitals.TakeMp(mpCost);

        SendSkill(client, request, fields.Kind, targetInstanceId, SkillPacketType.Casting, mpCost, castDelay);
        if (fields is { IsHarmful: true, IsSpellAct: true } && targetInstanceId >= 0) _monsterState.AnswerCast(targetInstanceId, client);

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
        PeriodicLoop.Step("casts", () => ProcessSummonCasts(now));
        PeriodicLoop.Step("casts", () => ProcessTraps(now));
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
            EndRecovery(client, now);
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

    public bool CancelCast(GameClient client) => CancelCast(client, cast => cast.Fields.Cancelable);

    public void AbortItemCast(GameClient client, uint itemHandle) =>
        CancelCast(client, cast => cast.Item is { } item && item.ItemHandle == itemHandle);

    private bool CancelCast(GameClient client, Func<PendingCast, bool> may)
    {
        var info = client.ConnectionInfo;
        PendingCast cancelled;
        lock (info.CastLock)
        {
            cancelled = info.PendingCast;

            // StructSkill::Cancel refuses a skill that is not flagged cancellable.
            if (cancelled is null || !may(cancelled))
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

        // ProcSkill: a hand emptied or armed otherwise during the cast shoots nothing.
        if (cast.Item is null && (!HoldsTheWeapon(info, fields) || !HasArrowsFor(info, fields, skillLevel)))
        {
            SendSkill(client, request, fields.Kind, targetInstanceId, SkillPacketType.Cancel, 0, 0);
            return;
        }

        if (cast.Cost is not null && _costs is not null)
        {
            _ = FirePaidAsync(client, cast);
            return;
        }

        var energyCost = EnergyCost(fields, skillLevel);
        var beforeEnergy = info.Energy.Count;
        var retention = energyCost > 0 ? EnergyRetention(info, now) + (int)PassiveModifiers.EnergyKept(info.RulePassives) : 0;
        if (!info.Energy.Consume(energyCost, retention > 0 && _random.Next(100) < retention))
        { SendCastFailed(client, request, ResultCode.NotEnoughEnergy); return; }
        if (beforeEnergy != info.Energy.Count) EnergyCounter.Publish(client);

        if (cast.Item is null)
        {
            if (HpCost(fields, skillLevel, info.CharacterMaxHp) is > 0 and var hpCost)
            {
                info.Vitals.Change((hp, mp) => (AfterHpCost(hp, hpCost), mp));
                client.SendVitalProperty(GameStatPackets.BuildProperty(info.CharacterHandle, "hp", info.CharacterHp));
            }

            if (ArrowCost(fields, skillLevel) is > 0 and var arrows) _combatService.SpendArrows(client, arrows);
        }

        // Arm the spell cooldown when the cast actually fires so cancelled casts never lock the skill
        // and cast time does not eat into the cooldown (StructSkill::Cast, !m_hCastItem).
        if (cast.Item is null)
        {
            ArmCooldown(info, fields, skillLevel, now);
        }

        var caster = new EffectSource(client);
        Reveal(caster.Unit);
        var exhausted = ExhaustedBy(caster, fields, skillLevel);
        if (LandEffect(client, cast, now))
        {
            Exhaust(caster.Unit, exhausted);
        }
    }

    /// <summary>
    /// The effect of a spell whose price is paid, up to its <c>ST_Complete</c>; false when nothing was left to do and the
    /// cast was cancelled instead.
    /// </summary>
    private bool LandEffect(GameClient client, PendingCast cast, uint now)
    {
        var info = client.ConnectionInfo;
        var request = cast.Request;
        var fields = cast.Fields;
        var skillLevel = cast.SkillLevel;
        var targetInstanceId = cast.TargetInstanceId;

        // The area and multi-hit families run their own fires once the cast delay is over: the delay, the
        // cancel and the pushback above are the same as every other skill's.
        if (IsDamageSequence(fields))
        {
            CastDamageSequence(client, request, fields, targetInstanceId, skillLevel, now, cast.PlayerTarget,
                fromItem: cast.Item is not null);
            return true;
        }

        if (IsSupport(fields)) return FireSupport(client, cast, now);

        SkillHit? hit = null;
        var fireSent = false;
        var source = new EffectSource(client);
        // The effects that report a hit for each unit they touched send their own ST_Fire.
        void SendHits(List<(long, SkillHit)> hits)
        {
            cast.Item?.OnFire?.Invoke(client);
            SendDamageSkill(client, request, fields, targetInstanceId, SkillPacketType.Fire, hits);
            fireSent = true;
        }

        switch (fields.Kind)
        {
            case SkillCastKind.Energy:
                if (info.Energy.Add(skillLevel, EnergyCounter.Capacity(info), now) > 0) EnergyCounter.Publish(client);
                break;
            case SkillCastKind.Aura:
                var turnedOn = ToggleAura(client, fields, skillLevel, now);
                hit = SkillHit.Outcome(info.CharacterHandle, true,
                    turnedOn ? SkillResultType.TurnOn : SkillResultType.TurnOff);
                break;
            case SkillCastKind.Debuff:
            case SkillCastKind.StateByItem when fields.IsHarmful:
                SendHits(FireDebuff(source, fields, skillLevel, TargetOf(targetInstanceId), request, now));
                break;
            case SkillCastKind.PhysicalAttack:
            case SkillCastKind.MagicAttack:
                var struck = Blow(source, fields, skillLevel, TargetOf(targetInstanceId), request.X, request.Y, now);
                ProduceAttackEnergy(client, fields, skillLevel);
                SendHits(struck);
                break;
            case SkillCastKind.ActivateProp:
                ActivateProp(client, targetInstanceId);
                break;
            case SkillCastKind.PropHeal:
                // It sends its own ST_Fire: a region heal carries one hit per player healed.
                if (!FirePropHeal(client, request, fields, skillLevel, targetInstanceId, now))
                {
                    SendSkill(client, request, fields.Kind, targetInstanceId, SkillPacketType.Cancel, 0, 0);
                    return false;
                }

                fireSent = true;
                break;
            case SkillCastKind.RemoveBadState:
                SendHits(FireDispel(source, fields, skillLevel, TargetOf(targetInstanceId), request, now));
                break;
            case SkillCastKind.Hate:
                SendHits(FireHate(source, fields, skillLevel, TargetOf(targetInstanceId), request, now));
                break;
            case SkillCastKind.Trap:
                PlaceTrap(source, fields, skillLevel, request, now);
                break;
            case SkillCastKind.UnsummonWithState:
                if (MainSummonOf(info) is null)
                {
                    SendSkill(client, request, fields.Kind, targetInstanceId, SkillPacketType.Cancel, 0, 0);
                    return false;
                }

                FireUnsummonWithState(client, fields, skillLevel, now);
                break;
            case SkillCastKind.Corpse:
                SendHits(FireCorpse(source, fields, skillLevel, targetInstanceId, now));
                break;
            case SkillCastKind.CreateItem:
                FireCreateItem(client, fields);
                break;
            case SkillCastKind.Lotto:
                FireLotto(client, fields, skillLevel);
                break;
            case SkillCastKind.CastingCancel:
                SendHits(FireCastBreaker(source, fields, skillLevel, TargetOf(targetInstanceId), now));
                break;
            case SkillCastKind.RespawnMonster:
                RespawnMonsterAt(client, fields, skillLevel, now);
                break;
            case SkillCastKind.StateByItem:
                // STATE_SKILL_FUNCTOR lands on the target the spell has: the caster for a beneficial one (the Grace).
                ApplyBuff(client, fields, skillLevel, now);
                break;
            case SkillCastKind.Return:
                // TOWN_PORTAL / RETURN_FEATHER / RETURN_BACK_FEATHER: the item use carries the effect (the feather is
                // spent, the back feather written, the warp), since it knows the item and the character's bag.
                if (cast.Item?.OnFire is not { } onFire)
                {
                    SendSkill(client, request, fields.Kind, targetInstanceId, SkillPacketType.Cancel, 0, 0);
                    return false;
                }

                onFire(client);
                break;
            case SkillCastKind.InstanceGame:
                // Instance-game warp/exit spells judge again when they fire: a refusal cancels the cast.
                if (FireInstanceGameSkill(client, request.SkillId) != ResultCode.Success)
                {
                    SendSkill(client, request, fields.Kind, targetInstanceId, SkillPacketType.Cancel, 0, 0);
                    return false;
                }

                break;
            case SkillCastKind.Taming:
                if (_creatures?.StartTaming(client, targetInstanceId, skillLevel) != true)
                {
                    SendSkill(client, request, fields.Kind, targetInstanceId, SkillPacketType.Cancel, 0, 0);
                    return false;
                }

                // The taming scroll is spent by the taming it starts, not by a cast that failed.
                cast.Item?.OnFire?.Invoke(client);
                break;
            case SkillCastKind.Summon:
            case SkillCastKind.Unsummon:
                var done = fields.Kind == SkillCastKind.Summon
                    ? _creatures?.Summon(client, (uint)targetInstanceId)
                    : _creatures?.Unsummon(client, (uint)targetInstanceId);
                if (done != true)
                {
                    SendSkill(client, request, fields.Kind, targetInstanceId, SkillPacketType.Cancel, 0, 0);
                    return false;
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
                    return false;
                }

                break;
            default:
                // Every kind is handled above; a new one must not silently behave like a buff.
                _logger.Error("Skill {skillId} has unhandled kind {kind}", request.SkillId, fields.Kind);
                return false;
        }

        // The item's own part of the fire (a cost spent, StructSkill::ProcSkill), once the spell landed.
        if (fields.Kind != SkillCastKind.Return && !fireSent)
        {
            cast.Item?.OnFire?.Invoke(client);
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

        Complete(client, fields, () => SendSkill(client, request, fields.Kind, targetInstanceId, SkillPacketType.Complete, 0, 0));

        if (cast.Item is null)
        {
            var cooldown = Cooldown(info, fields, skillLevel);
            client.Connection.Send(GameCharacterPackets.BuildSkillList(info.CharacterHandle,
                new[] { new SkillListEntry(request.SkillId, skillLevel, cooldown, cooldown) }));
        }

        _logger.Debug("{clientTag} cast {kind} {skillId} level {level}", client.ClientTag, fields.Kind,
            request.SkillId, skillLevel);
        return true;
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
        var raised = info.Vitals.Change((oldHp, oldMp) => oldHp > 0 ? (oldHp, oldMp)
            : ResurrectionRules.VitalsBySkill(effect, fields.Vars, skillLevel, stats.MaxHp, stats.MaxMp, oldMp));
        if (!raised.Revived) return null;
        var (hp, mp, previousMp) = (raised.Hp, raised.Mp, raised.OldMp);
        SettleStatesAfterResurrection(target, restore: false);
        target.SendVitalProperty(GameStatPackets.BuildProperty(info.CharacterHandle, "hp", hp));
        target.SendVitalProperty(GameStatPackets.BuildProperty(info.CharacterHandle, "mp", mp));
        var exp = _leveling?.RestoreDeathExperience(target, ResurrectionRules.SkillExpRatio(effect, fields.Vars,
            skillLevel)) ?? 0;

        _logger.Debug("{clientTag} was resurrected by skill {skillId} with {hp} hp and {exp} exp back",
            target.ClientTag, fields.SkillId, hp, exp);
        return new SkillHit(SkillHitType.Rebirth, handle, hp, hp, IncMp: mp - previousMp,
            RecoveryExp: (int)Math.Min(exp, int.MaxValue), TargetMp: mp);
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
        var hit = fields.UseOnCharacter ? ResurrectPlayer(fields, level, targetHandle) : null;
        if (hit is null && fields.UseOnSummon)
        {
            hit = ResurrectSummon(client, fields, level, targetHandle);
        }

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
            default:
                return false;
        }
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
        CastableBuffFields fields, long targetId, int level, uint now, GameClient primaryPlayer = null, bool fromItem = false)
    {
        var info = client.ConnectionInfo;
        var source = new EffectSource(client);
        var primary = TargetOf(targetId);
        var layer = info.Layer;
        var caster = info.CharacterHandle;
        var ground = fields.EffectType == 271;
        var created = false;
        var targetLife = _monsterState.LifeVersion(targetId);
        uint startedAt = 0;
        float groundMagic = 0;
        var (fixedX, fixedY) = fields.RequiredTarget == 0 ? SkillCastRangeRules.PlayerPosition(info, now)
            : primary is not null ? DamagePosition(primary, now) : (request.X, request.Y);
        request = request with { X = fixedX, Y = fixedY, Target = fields.RequiredTarget == 0 ? caster : request.Target };
        // A rush runs first: its blow comes with the second fire, where it ends.
        var rushes = SkillAreaRules.IsRush(fields.EffectType);
        var rush = rushes ? PlanRush(source, fields, primary, now) : null;
        var ran = false;
        lock (_lock) _casting.Add(client);
        void SendComplete() => Complete(client, fields, () =>
            SendDamageSkill(client, request, fields, targetId, SkillPacketType.Complete, Array.Empty<(long, SkillHit)>()));
        void Finish()
        {
            if (!ground || !created) lock (_lock) _casting.Remove(client);
            if (info.CharacterHandle == caster && (!ground || !created)) SendComplete();
        }
        bool GoesOn(uint tick)
        {
            if (info.CharacterHandle != caster || info.CharacterHp <= 0 || info.Layer != layer) return false;
            if (_players is not null && (!_players.Registry.TryResolve(caster, out var current) || !ReferenceEquals(current, client))) return false;
            if (ground) return true;
            if (primaryPlayer is not null && (!TryHostilePlayer(client, PlayerTargetHandle(targetId), fields, out var active, out _)
                || !ReferenceEquals(active, primaryPlayer) || !ran && !PlayerCastInRange(info, fields, primaryPlayer, tick))) return false;
            return targetId < 0 || _monsterState.IsAlive(targetId) && _monsterState.GetHp(targetId) > 0
                && _monsterState.LifeVersion(targetId) == targetLife;
        }
        bool Fire(uint tick)
        {
            if (!GoesOn(tick)) return false;
            if (rushes && !ran)
            {
                ran = true;
                SendDamageSkill(client, request, fields, targetId, SkillPacketType.Fire, new[] { (-1L, StartRush(source, rush, tick)) },
                    multipleOverride: true);
                return rush is not null;
            }

            if (rush is not null) EndRush(source, rush, tick);
            if (ground)
            {
                if (!created)
                {
                    created = true;
                    startedAt = tick;
                    groundMagic = _statService.Compute(info).Total.MagicPoint * BoostOf(source, fields).Magic;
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
                    SendComplete();
                }
                if (unchecked((int)(tick - startedAt)) > SkillAreaRules.Duration(fields, level)) return false;
            }
            var (tx, ty) = !ground && primary is not null ? DamagePosition(primary, tick) : (fixedX, fixedY);
            var hits = Blow(source, fields, level, primary, tx, ty, tick, ground ? groundMagic : null, rush?.Damage ?? 0f);
            SendDamageSkill(client, request, fields, targetId, ground ? SkillPacketType.RegionFire : SkillPacketType.Fire,
                hits, SkillAreaRules.IsAtOnceMultiple(fields.EffectType) ? (byte)SkillAreaRules.FireCount(fields, level) : (byte)1,
                multipleOverride: rushes ? true : null);
            return true;
        }

        if (SkillEffectRules.IsChain(fields.EffectType))
        {
            RunDamageChain(source, fields, level, primary, now, tick => GoesOnChain(tick), (hits, from) =>
                SendDamageSkill(client, request, fields, hits[0].Item1, SkillPacketType.Fire, hits, multipleOverride: true,
                    chainFromId: from), Finish);
        }
        else if (rushes)
        {
            _effects.Schedule(now, rush?.Ticks ?? 1u, 2, Fire, Finish);
        }
        else
        {
            _effects.Schedule(now, SkillAreaRules.Interval(fields),
                SkillAreaRules.IsSequential(fields.EffectType) || ground ? SkillAreaRules.FireCount(fields, level) : 1, Fire, Finish);
        }

        // An item's cast (a bomb) arms no spell cool-down (StructSkill::Cast, !m_hCastItem).
        if (!fromItem)
        {
            var cooldown = Cooldown(info, fields, level);
            client.Connection.Send(GameCharacterPackets.BuildSkillList(info.CharacterHandle,
                new[] { new SkillListEntry(fields.SkillId, (byte)level, cooldown, cooldown) }));
        }

        _effects.Tick(now);

        // The chain goes on after its first target died: only its caster has to stand.
        bool GoesOnChain(uint tick)
        {
            if (!ran) return ran = GoesOn(tick);
            return info.CharacterHandle == caster && info.CharacterHp > 0 && info.Layer == layer;
        }
    }

    private void SendDamageSkill(GameClient client, GameActionPackets.SkillRequest request, CastableBuffFields fields,
        long targetId, SkillPacketType type, IReadOnlyList<(long InstanceId, SkillHit Hit)> hits, byte fireCount = 1,
        bool? multipleOverride = null, long chainFromId = -1, SupportTarget casterUnit = null, float? radius = null)
    {
        if (type == SkillPacketType.Complete) _ethereal?.SkillUsed(client);
        var unit = casterUnit ?? new SupportTarget(client);
        byte[] Frame(GameClient recipient)
        {
            // A hit without an instance already carries the handle everyone knows: the caster, or its creature.
            var mapped = hits.Select(h => (h.Hit, Handle: h.InstanceId == -1 ? h.Hit.TargetHandle : DamageHandle(recipient, h.InstanceId)))
                .Where(h => h.Handle != 0).Select(h => h.Hit with { TargetHandle = h.Handle }).ToArray();
            for (var i = 0; i < mapped.Length; i++)
            {
                if (mapped[i].Type is SkillHitType.ChainDamage or SkillHitType.ChainMagicDamage)
                {
                    var from = i == 0
                        ? (chainFromId != -1 ? DamageHandle(recipient, chainFromId) : client.ConnectionInfo.CharacterHandle)
                        : mapped[i - 1].TargetHandle;
                    if (from == 0) from = client.ConnectionInfo.CharacterHandle;
                    mapped[i] = mapped[i] with { From = from };
                }
            }
            var target = targetId != -1 ? DamageHandle(recipient, targetId) : request.Target;
            return GameSkillPackets.BuildSkill(request.SkillId, request.SkillLevel, unit.Handle,
                target, request.X, request.Y, request.Z, (byte)request.Layer, type, 0, 0,
                unit.Hp, unit.Summon?.Mp ?? client.ConnectionInfo.CharacterMp, hits: mapped,
                multiple: multipleOverride ?? SkillAreaRules.IsSequential(fields.EffectType),
                range: radius ?? SkillAreaRules.Area(fields, request.SkillLevel).Radius, fireCount: fireCount);
        }
        client.Connection.Send(Frame(client));
        if (_players is not null)
        {
            var recipients = new HashSet<GameClient>(_players.Observers(client));
            // One who sees a monster that is hit stands within a view of it, and it within a view of the caster.
            foreach (var other in _players.Registry.Clients)
                if (IsAround(client.ConnectionInfo, other.ConnectionInfo) && hits.Any(h => h.InstanceId != -1 && DamageHandle(other, h.InstanceId) != 0)) recipients.Add(other);
            recipients.Remove(client);
            foreach (var other in recipients)
                if (other.ConnectionInfo.Layer == client.ConnectionInfo.Layer) other.Connection.Send(Frame(other));
        }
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
        if (type == SkillPacketType.Complete) _ethereal?.SkillUsed(client);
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
            case SkillCastKind.Hate or SkillCastKind.RemoveBadState or SkillCastKind.CastingCancel or SkillCastKind.Corpse
                when targetInstanceId >= 0:
                ObserverFrames.SendMonsterFrame(_players, client, targetInstanceId, (_, handle) => Frame(handle, hit));
                break;
            case SkillCastKind.Buff or SkillCastKind.Aura or SkillCastKind.Heal or SkillCastKind.Resurrection
                or SkillCastKind.Summon or SkillCastKind.Unsummon or SkillCastKind.Hate or SkillCastKind.RemoveBadState
                or SkillCastKind.Trap or SkillCastKind.UnsummonWithState or SkillCastKind.CreateItem or SkillCastKind.Lotto:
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

        info.CharacterMaxHp = SupportAmount(stats.Total.MaxHp);
        info.Vitals.Cap(info.CharacterMaxHp, SupportAmount(stats.Total.MaxMp));

        client.Connection.Send(GameStatPackets.BuildStatInfo(handle, stats.Total, StatInfoType.Total));
        client.Connection.Send(GameStatPackets.BuildStatInfo(handle, stats.ByItem, StatInfoType.ByItem));
        SendToSelfAndWatchers(client, GameStatPackets.BuildProperty(handle, "max_hp", info.CharacterMaxHp));
        SendToSelfAndWatchers(client, GameStatPackets.BuildProperty(handle, "max_mp", SupportAmount(stats.Total.MaxMp)));
        SendToSelfAndWatchers(client, GameStatPackets.BuildProperty(handle, "hp", info.CharacterHp));
        SendToSelfAndWatchers(client, GameStatPackets.BuildProperty(handle, "mp", info.CharacterMp));
        ReviewWalk(client, stats.Total);
    }
}
