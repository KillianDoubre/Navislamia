using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Pets;
using Navislamia.Game.Services.Stats;
using Serilog;

namespace Navislamia.Game.Services;

/// <summary>
/// Handles <c>TM_CS_USE_ITEM</c> (253): checks the resource and cooldown, consumes one unit,
/// answers the request, then applies supported instant effects. Pet cages use the pet service.
/// </summary>
public class ItemUseService : IItemUseService
{
    private const ushort UseItemRequestId = (ushort)GamePackets.TM_CS_USE_ITEM;

    private readonly ILogger _logger = Log.ForContext<ItemUseService>();
    private readonly ICharacterService _characterService;
    private readonly IItemUseCatalog _catalog;
    private readonly IPetSummonService _petSummon;
    private readonly ISkillCastService _states;
    private readonly IStatService _stats;
    private readonly IRecallFeatherService _recall;

    private readonly Progression.ITitleService _titles;
    private readonly Huntaholic.IHuntaholicCatalog _huntaholics;
    private readonly Deathmatch.IDeathmatchCatalog _deathmatch;
    private readonly Stats.IStateCatalog _stateCatalog;
    private readonly IEquipmentService _equipment;
    private readonly IPkFieldService _pkFields;
    private readonly Auction.IAuctionCatalog _names;
    private readonly IMonsterDropCatalog _drops;
    private readonly IItemWearCatalog _wear;
    private readonly Dungeons.DungeonRooms _rooms;
    private readonly IItemEffectService _effects;

    public ItemUseService(ICharacterService characterService, IItemUseCatalog catalog,
        IPetSummonService petSummon, ISkillCastService states, IStatService stats,
        Progression.ITitleService titles = null, Huntaholic.IHuntaholicCatalog huntaholics = null,
        IRecallFeatherService recall = null, Stats.IStateCatalog stateCatalog = null,
        IEquipmentService equipment = null, IPkFieldService pkFields = null,
        Auction.IAuctionCatalog names = null, IMonsterDropCatalog drops = null,
        Deathmatch.IDeathmatchCatalog deathmatch = null, IItemWearCatalog wear = null,
        Dungeons.DungeonRooms rooms = null, IItemEffectService effects = null)
    {
        _effects = effects;
        _wear = wear;
        _rooms = rooms;
        _deathmatch = deathmatch;
        _names = names;
        _drops = drops;
        _stateCatalog = stateCatalog;
        _equipment = equipment;
        _pkFields = pkFields;
        _huntaholics = huntaholics;
        _titles = titles;
        _characterService = characterService;
        _catalog = catalog;
        _petSummon = petSummon;
        _states = states;
        _stats = stats;
        _recall = recall;
    }

    /// <summary>The cool-time groups <c>TS_SC_ITEM_COOL_TIME</c> carries at Epic 7.3 (<c>&gt;= EPIC_6_2</c>).</summary>
    private const int MaxCoolTimeGroup = 40;

    public async Task UseAsync(GameClient client, GameActionPackets.UseItemRequest request)
    {
        var info = client.ConnectionInfo;
        await info.ItemUseLock.WaitAsync();
        try
        {
            await UseLockedAsync(client, request);
        }
        finally
        {
            info.ItemUseLock.Release();
        }
    }

    private async Task UseLockedAsync(GameClient client, GameActionPackets.UseItemRequest request)
    {
        var info = client.ConnectionInfo;
        var value = unchecked((int)request.ItemHandle);
        using var settlement = info.Settle();
        if (settlement is null) return;

        // IsItemUseable: alive, not casting, neither fallen from a mount nor stunned, frozen or feared.
        if (info.CharacterHp <= 0 || info.IsUsingSkill
            || Creatures.SummonFall.IsActive(info, ServerClock.Now) || _states.Blocks(info, Combat.ActionBlock.Item))
        {
            client.SendResult(UseItemRequestId, (ushort)ResultCode.NotActable, value);
            return;
        }

        ItemEntity item;
        try
        {
            item = await _characterService.GetItemByHandleAsync(info.CharacterName, request.ItemHandle);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not read item {itemHandle} for {clientTag}", request.ItemHandle,
                client.ClientTag);
            client.SendResult(UseItemRequestId, (ushort)ResultCode.DBError, value);
            return;
        }

        // The handler only ever looks the handle up in the character's own items, so an item that
        // resolves is owned; anything else is unknown to this client.
        if (item is null)
        {
            client.SendResult(UseItemRequestId, (ushort)ResultCode.NotExist, value);
            return;
        }

        var useFlags = _catalog.UseFlags((int)item.ItemResourceId);
        var gated = CheckUsable(info, client, item, useFlags);
        if (gated is not null)
        {
            // An item worn, stored or on sale is dropped without a word, like the official.
            if (gated != ResultCode.Success) client.SendResult(UseItemRequestId, (ushort)gated.Value, value);
            return;
        }

        // A resource the catalog does not know cannot be judged: refusing it would be an unproven
        // refusal, so the use is left ungated.
        if (_catalog.TryGetLevels((int)item.ItemResourceId, out var levels))
        {
            var gate = ItemUseRules.CheckUseLevel(info.CharacterLevel, levels);
            if (gate != ResultCode.Success)
            {
                client.SendResult(UseItemRequestId, (ushort)gate, value);
                return;
            }
        }

        var inHuntaholic = _huntaholics is not null && _huntaholics.GetHuntaholicId(info.X, info.Y) != 0;
        var huntaholicGate = ItemUseRules.CheckHuntaholic(useFlags, inHuntaholic);
        if (huntaholicGate != ResultCode.Success)
        {
            client.SendResult(UseItemRequestId, (ushort)huntaholicGate, value);
            return;
        }

        var inDeathmatch = _deathmatch is not null && _deathmatch.IsInDeathmatch(info.X, info.Y);
        var deathmatchGate = ItemUseRules.CheckDeathmatch(useFlags, inDeathmatch);
        if (deathmatchGate != ResultCode.Success)
        {
            client.SendResult(UseItemRequestId, (ushort)deathmatchGate, value);
            return;
        }

        // The cool-down is per group and only for groups 1..40, the 40 slots of TS_SC_ITEM_COOL_TIME (217):
        // NGemity Player::IsUseableItem / UseItem (Player.cpp:2091-2092, 2165-2166) ignore cool_time when
        // cool_time_group is 0. A per-item delay the client cannot display would refuse a use it shows ready.
        var hasFields = _catalog.TryGetUseFields((int)item.ItemResourceId, out var fields);
        var grouped = hasFields && fields.CoolTimeGroup is >= 1 and <= MaxCoolTimeGroup;
        var cooldownKey = grouped ? -fields.CoolTimeGroup : 0;
        var now = ServerClock.Now;
        if (grouped && info.ItemCooldowns.TryGetValue(cooldownKey, out var readyAt)
            && unchecked((int)(now - readyAt)) < 0)
        {
            // The client believed it ready: it gets the real clock back before the refusal.
            client.Connection.Send(GameCharacterPackets.BuildItemCoolTime(info.ItemCooldowns, now));
            client.SendResult(UseItemRequestId, (ushort)ResultCode.CoolTime, value);
            return;
        }

        // A pet rename item (effect RenamePet) needs a pet out; refused before anything is consumed.
        if (_catalog.RenamesPet((int)item.ItemResourceId) && !_petSummon.HasPetOut(client))
        {
            _logger.Debug("{clientTag} used pet rename item {resourceId} with no pet out: refused",
                client.ClientTag, item.ItemResourceId);
            client.SendResult(UseItemRequestId, (ushort)ResultCode.NotActable, value);
            return;
        }

        // An item whose skill needs a particular target (the Resurrection Scroll: a dead player in sight) is judged
        // before anything is spent.
        if (hasFields)
        {
            foreach (var count in RecallSlots(fields))
            {
                var check = _recall?.Check(client, request.TargetHandle, count) ?? ResultCode.NotActable;
                if (check != ResultCode.Success)
                {
                    client.SendResult(UseItemRequestId, (ushort)check, value);
                    return;
                }
            }
            var targeted = CheckEffectsAndTarget(client, fields, useFlags, request.TargetHandle);
            if (targeted != ResultCode.Success)
            {
                client.SendResult(UseItemRequestId, (ushort)targeted, value);
                return;
            }

            foreach (var skillId in SkillSlots(fields))
            {
                var check = _states.CheckItemSkillTarget(client, skillId, request.TargetHandle);
                if (check != ResultCode.Success)
                {
                    client.SendResult(UseItemRequestId, (ushort)check, value);
                    return;
                }
            }
        }

        // GENERATE_ITEM is drawn before anything is spent: a bag whose content does not exist here is refused and kept.
        var generated = new List<(int Code, long Count)>();
        long generatedGold = 0;
        if (hasFields && !TryPlanGenerated(fields, generated, out generatedGold))
        {
            _logger.Warning("Item {resourceId} of {clientTag} generates an item this server does not have: refused",
                item.ItemResourceId, client.ClientTag);
            client.SendResult(UseItemRequestId, (ushort)ResultCode.NotActable, value);
            return;
        }

        // The effects that touch the account, the name, the job, the look or the place are judged before anything is spent.
        var effects = ItemEffectPlan.Nothing;
        if (hasFields && _effects is not null)
        {
            effects = await _effects.PlanAsync(client, fields, request.TargetHandle, request.Parameter);
            if (effects.Refusal != ResultCode.Success)
            {
                client.SendResult(UseItemRequestId, (ushort)effects.Refusal, value);
                return;
            }

            generatedGold += effects.Gold;
        }

        // TOGGLE_STATE (a ride item): on, off, or refused before anything else happens.
        if (hasFields && fields.StateId is > 0 && HasEffect(fields, ItemEffectInstant.ToggleState))
        {
            var toggle = await ToggleStateAsync(client, item, request.ItemHandle, (int)fields.StateId.Value,
                fields.StateLevel);
            if (toggle != ResultCode.Success)
            {
                client.SendResult(UseItemRequestId, (ushort)toggle, value);
                return;
            }
        }

        // ITEM_EFFECT_INSTANT::SKILL with a spell cast for real (the Return Scroll and the return feathers): CastSkill
        // runs inside UseItem, before the item is erased, and its refusal is the use's (nothing is spent then).
        var spentByTaming = false;
        if (hasFields && CastSkillSlot(fields) is { } castSkill)
        {
            var itemHandle = request.ItemHandle;
            Action<GameClient> onFire = null;
            if (castSkill.SkillId == Buffs.BuffCatalog.TamingSkill)
            {
                spentByTaming = true;
                onFire = caster => _ = SpendOnTamingAsync(caster, itemHandle);
            }
            else if (castSkill.SkillId is Buffs.BuffCatalog.TownPortalSkill or Buffs.BuffCatalog.ReturnFeatherSkill
                or Buffs.BuffCatalog.ReturnBackFeatherSkill)
            {
                onFire = caster => _ = ReturnOnFireAsync(caster, castSkill.SkillId, itemHandle);
            }
            else if (_states.TryGetItemCost(castSkill.SkillId, castSkill.Level, out var costCode, out var costCount))
            {
                // StructSkill::Cast: NOT_ENOUGH_ITEM without var(level) units of item var0; the spell spends them as it fires.
                if (await CountCarriedAsync(info.CharacterName, costCode) < costCount)
                {
                    client.SendResult(UseItemRequestId, (ushort)ResultCode.NotEnoughItem, value);
                    return;
                }
            }

            var started = _states.CastItemSkill(client, castSkill.SkillId, castSkill.Level, request.TargetHandle,
                itemHandle, onFire);
            if (started != ResultCode.Success)
            {
                client.SendResult(UseItemRequestId, (ushort)started, value);
                return;
            }
        }

        if (generatedGold > 0 && !info.TryExpectGold(generatedGold, GoldRules.MaxCarried))
        {
            client.SendResult(UseItemRequestId, (ushort)ResultCode.TooMuchMoney, value);
            return;
        }

        // NGemity erases the unit inside Player::UseItem, so the stack update (TS_SC_UPDATE_ITEM_COUNT,
        // or TS_SC_DESTROY_ITEM for the last unit) leaves before the result. A return feather is spent when its
        // spell fires instead (StructPlayer::UseItem's item code list, StructPlayer.cpp:3836-3852).
        var consumed = _catalog.IsConsumedOnUse((int)item.ItemResourceId)
            && !spentByTaming && !ReturnItems.IsSpentWhenCast((int)item.ItemResourceId)
            && !(hasFields && HasEffect(fields, ItemEffectInstant.WarpToSpecialPosition));
        // The bag and what comes out of it go in one save, unless an effect to be carried out stands between the two.
        var pays = generated.Count > 0 || generatedGold > 0;
        var atOnce = consumed && pays && effects.Commit is null;
        IReadOnlyList<ItemEntity> obtained = Array.Empty<ItemEntity>();
        if (consumed)
        {
            long? remaining;
            try
            {
                if (atOnce)
                {
                    var deal = await _characterService.DealAsync(info.CharacterName,
                        Payment(info, generated, generatedGold) with { TakenHandle = request.ItemHandle, TakenCount = _ => 1 });
                    remaining = deal.Done ? deal.Taken.Remaining : null;
                    obtained = deal.Given;
                }
                else
                {
                    remaining = await _characterService.ConsumeItemAsync(info.CharacterName, request.ItemHandle, 1);
                }
            }
            catch (Exception exception)
            {
                _logger.Error(exception, "Could not consume item {itemHandle} for {clientTag}",
                    request.ItemHandle, client.ClientTag);
                // Not paid for: the spell it started stops there.
                _states.AbortItemCast(client, request.ItemHandle);
                info.ForgetExpectedGold(generatedGold);
                client.SendResult(UseItemRequestId, (ushort)ResultCode.DBError, value);
                return;
            }

            // The item can vanish between the read and the consumption (a concurrent erase).
            if (remaining is null)
            {
                _states.AbortItemCast(client, request.ItemHandle);
                info.ForgetExpectedGold(generatedGold);
                client.SendResult(UseItemRequestId, (ushort)ResultCode.NotExist, value);
                return;
            }

            TellSpent(client, request.ItemHandle, remaining.Value);
        }

        // Spent first, then carried out: an item dropped or traded in the same burst never gives its effect for free.
        if (effects.Commit is not null && !await CommitAsync(client, effects))
        {
            info.ForgetExpectedGold(generatedGold);
            if (consumed) await GiveBackAsync(client, item);
            client.SendResult(UseItemRequestId, (ushort)ResultCode.Unknown, value);
            return;
        }

        if (pays && !atOnce)
        {
            try
            {
                obtained = (await _characterService.DealAsync(info.CharacterName, Payment(info, generated, generatedGold))).Given;
            }
            catch (Exception exception)
            {
                _logger.Error(exception, "Could not give what item {resourceId} of {clientTag} generates", item.ItemResourceId,
                    client.ClientTag);
            }
        }

        info.ReceiveExpectedGold(generatedGold);

        // A successful use answers twice, in the order of NGemity's WorldSession::onUseItem
        // (Chihiro/src/Network/GameNetwork/WorldSession.cpp:1336 then :1375): the generic
        // acknowledgement, then the use result echoing the item and target handles of the request.
        client.SendResult(UseItemRequestId, (ushort)ResultCode.Success, value);
        client.Connection.Send(GameCharacterPackets.BuildUseItemResult(request.ItemHandle, request.TargetHandle));
        if (hasFields)
        {
            if (grouped && fields.CoolTime > 0)
            {
                lock (info.ItemCooldowns)
                {
                    info.ItemCooldowns[cooldownKey] = unchecked(now + ServerClock.FromSeconds(fields.CoolTime));
                }

                client.Connection.Send(GameCharacterPackets.BuildItemCoolTime(info.ItemCooldowns, now));
            }
            ApplyEffects(client, fields, request.TargetHandle, useFlags);
            if (effects.After is not null) await effects.After();
        }

        if (generatedGold > 0)
        {
            // ChangeGold tells the player alone, by TS_SC_GOLD_UPDATE: the client has no "gold" property.
            client.Connection.Send(GameCharacterPackets.BuildGoldUpdate(info.CharacterGold, info.CharacterChaos));
        }

        TellObtained(client, obtained);
        _logger.Debug("{clientTag} used item {resourceId} (handle {itemHandle}, target {targetHandle})",
            client.ClientTag, item.ItemResourceId, request.ItemHandle, request.TargetHandle);
        // UpdateTitleConditionByItemUse (StructPlayer::UseItem).
        _ = _titles?.RecordAsync(client, Progression.TitleEvents.ItemUsed((int)item.ItemResourceId));

        // A cage is a reusable item (type Use): the use is acknowledged like any other, then the pet comes
        // out, goes away or is swapped. The pet frames follow the acknowledgement.
        if (await _petSummon.TryUseCageAsync(client, item.ItemResourceId, request.ItemHandle))
        {
            return;
        }

        if (_catalog.RenamesPet((int)item.ItemResourceId))
        {
            _petSummon.OfferRename(client);
        }
    }

    /// <summary>
    /// An item whose effect this server cannot carry out is refused and kept rather than spent for nothing; one used on
    /// somebody is judged on them (<c>target_min_level</c>, <c>target_max_level</c>, the reach of a recovery scroll).
    /// </summary>
    private ResultCode CheckEffectsAndTarget(GameClient client, DataAccess.Repositories.Interfaces.ItemUseFields fields,
        int useFlags, uint target)
    {
        var slots = System.Linq.Enumerable.ToArray(ItemEffects.Slots(fields));
        var recovers = false;
        foreach (var slot in slots)
        {
            if (_effects is null && ItemEffects.NeedsService(slot.Effect)) return Unsupported($"effect {(int)slot.Effect}");
            if (slot.Effect != ItemEffectInstant.Skill || slot.Var1 <= 0) continue;
            if (IsRecoverySkill(fields, (int)slot.Var1)) recovers = true;
            else if (_states.IsUnknownItemSkill((int)slot.Var1)) return Unsupported($"skill {(int)slot.Var1}");
        }

        if (slots.Length == 0 && fields.Script is null) return Unsupported("no effect at all");

        if (!ItemUseRules.HasFlag(useFlags, ItemUseFlag.TargetUse)) return ResultCode.Success;
        if (fields.TargetMinLevel > 0 || fields.TargetMaxLevel > 0)
        {
            if (_states.TargetLevel(client, target) is not { } level) return ResultCode.NotExist;
            if (fields.TargetMaxLevel > 0 && level > fields.TargetMaxLevel) return ResultCode.LimitMax;
            if (level < fields.TargetMinLevel) return ResultCode.LimitMin;
        }

        return recovers && IsSomebodyElse(client, target) ? _states.CheckRecoveryTarget(client, target) : ResultCode.Success;

        ResultCode Unsupported(string what)
        {
            _logger.Warning("Item {resourceId} of {clientTag} asks for {effect}, which this server does not have: refused",
                fields.Id, client.ClientTag, what);
            return ResultCode.NotActable;
        }
    }

    private static bool IsSomebodyElse(GameClient client, uint target) =>
        target != 0 && target != client.ConnectionInfo.CharacterHandle;

    private static bool IsRecoverySkill(DataAccess.Repositories.Interfaces.ItemUseFields fields, int skillId) =>
        fields.RecoverySkills is not null && Array.Exists(System.Linq.Enumerable.ToArray(fields.RecoverySkills), skill => skill.SkillId == skillId);

    private async Task<bool> CommitAsync(GameClient client, ItemEffectPlan effects)
    {
        try
        {
            return await effects.Commit();
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "The effect of an item of {clientTag} could not be saved", client.ClientTag);
            return false;
        }
    }

    /// <summary>The unit spent on an effect that failed comes back to the bag, as it was.</summary>
    private async Task GiveBackAsync(GameClient client, ItemEntity spent)
    {
        try
        {
            var item = await _characterService.AddCopyAsync(client.ConnectionInfo.CharacterName, spent, 1);
            if (item is null) return;
            foreach (var frame in GameCharacterPackets.BuildInventory(new[] { item })) client.Connection.Send(frame);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Item {code} could not be given back to {clientTag}", spent.ItemResourceId, client.ClientTag);
        }
    }

    /// <summary>The taming scroll pays for the taming that just started; one that left the bag meanwhile tames nothing.</summary>
    private async Task SpendOnTamingAsync(GameClient client, uint itemHandle)
    {
        try
        {
            if (await SpendAsync(client, itemHandle)) return;
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "The taming scroll of {clientTag} could not be spent", client.ClientTag);
        }

        _effects?.AbandonTaming(client);
    }

    private const short EventMapLocationType = 7;
    private const short SecretDungeonLocationType = 12;

    /// <summary>
    /// The gates of <c>onUseItem</c> and <c>IsUseableItem</c> between the item found and its levels: null when it may be
    /// used, <see cref="ResultCode.Success"/> when the request is dropped without an answer.
    /// </summary>
    private ResultCode? CheckUsable(ConnectionInfo info, GameClient client, ItemEntity item, int useFlags)
    {
        // The worn ride item is the exception: using it again gets off the mount.
        if (item.WearInfo is not (ItemWearType.None or ItemWearType.RideItem) || item.EquippedBySummonId is not null
            || item.StorageId is not null || item.AuctionId is not null)
        {
            return ResultCode.Success;
        }

        if (ItemPeriod.IsExpired(item, DateTime.UtcNow))
        {
            return ResultCode.NotActable;
        }

        if (_catalog.TryGetUseFields((int)item.ItemResourceId, out var fields) && !ItemUseRules.IsUsableType(fields.BaseType)
            && !ItemUseRules.IsHiddenVillagePass(fields))
        {
            return ResultCode.AccessDenied;
        }

        var place = _pkFields?.LocationType(info) ?? 0;
        var situation = ItemUseRules.CheckSituation(useFlags, new ItemUseSituation(
            Moving: Buffs.SkillCastRangeRules.IsPlayerMoving(info, ServerClock.Now),
            Sitting: info.IsSitting,
            InSecroute: info.LocationId is 130100 or 130101 or 130107,
            InSiegeOrRaid: _rooms?.RoomOf(client)?.Key.Kind is Dungeons.DungeonRoomKind.Raid or Dungeons.DungeonRoomKind.Siege,
            InEventMap: place == EventMapLocationType,
            InSecretDungeon: place == SecretDungeonLocationType));
        if (situation != ResultCode.Success) return situation;

        if ((info.RideHandle != 0 || Riding.ItemRiding.IsRiding(info)) && ItemUseRules.HasFlag(useFlags, ItemUseFlag.CantUseRiding))
        {
            return ResultCode.LimitRiding;
        }

        if (_wear is not null && _wear.TryGetWearFields(item.ItemResourceId, out var limits) && limits.JobDepth != 0
            && (limits.JobDepth & (1 << Math.Min(3, info.PreviousJobs?.Count ?? 0))) == 0)
        {
            return ResultCode.LimitJob;
        }

        return null;
    }

    /// <summary>
    /// <c>ITEM_EFFECT_INSTANT::TOGGLE_STATE</c> (<c>StructCreature.cpp:4601-4645</c>): the state on while the ride item
    /// that carries it is worn goes off; otherwise a riding state is refused to a rider or where riding is refused,
    /// the item goes to <c>WEAR_RIDE_ITEM</c> (22) and the state goes on without end. ACCESS_DENIED on a refusal.
    /// </summary>
    private async Task<ResultCode> ToggleStateAsync(GameClient client, ItemEntity item, uint itemHandle, int stateId,
        int stateLevel)
    {
        var info = client.ConnectionInfo;
        var worn = item.WearInfo == ItemWearType.RideItem && item.EquippedBySummonId is null;
        bool active;
        lock (info.BuffLock)
        {
            active = info.ActiveBuffs.Exists(buff => buff.StateId == stateId);
        }

        if (active && worn)
        {
            _states.RemoveState(client, stateId);
            return ResultCode.Success;
        }

        RidingStateValues riding = default;
        var isRiding = _stateCatalog?.TryGetRiding(stateId, out riding) == true;
        if (isRiding)
        {
            var (x, y) = info.PositionAt(ServerClock.Now);
            if (info.RideHandle != 0 || Riding.ItemRiding.IsRiding(info)
                || !Riding.ItemRiding.IsMountablePlace(x, y, _pkFields?.LocationType(info) ?? (short)0))
            {
                return ResultCode.AccessDenied;
            }
        }

        if (!worn && (_equipment is null || !await _equipment.EquipRideItemAsync(client, itemHandle)))
        {
            return ResultCode.AccessDenied;
        }

        if (!_states.ApplyPermanentState(client, stateId, stateLevel))
        {
            return ResultCode.AccessDenied;
        }

        if (isRiding)
        {
            info.ItemRide = new Riding.ItemRide(stateId, riding, itemHandle);
            _states.RevealRider(client);
        }

        return ResultCode.Success;
    }

    /// <summary>
    /// <c>ITEM_EFFECT_INSTANT::GENERATE_ITEM</c> (<c>StructCreature.cpp:4648</c>): <c>var2</c> units of item <c>var1</c>,
    /// <c>var2</c> draws of drop group <c>var1</c> when it is negative (a blank draw gives nothing), <c>var2</c> rupees
    /// when it is 0. False when an item or a group is not in this server's data.
    /// </summary>
    private bool TryPlanGenerated(Navislamia.Game.DataAccess.Repositories.Interfaces.ItemUseFields fields,
        List<(int Code, long Count)> items, out long gold)
    {
        gold = 0;
        foreach (var (types, codes, counts) in new[] { (fields.BaseTypes, fields.BaseVar1, fields.BaseVar2),
                     (fields.OptTypes, fields.OptVar1, fields.OptVar2) })
        {
            if (types is null || codes is null || counts is null) continue;
            for (var i = 0; i < Math.Min(types.Length, Math.Min(codes.Length, counts.Length)); i++)
            {
                if ((ItemEffectInstant)types[i] != ItemEffectInstant.GenerateItem || counts[i] < 1) continue;
                var code = (int)codes[i];
                var count = (long)counts[i];
                if (code == 0)
                {
                    gold += count;
                }
                else if (code > 0)
                {
                    if (!IsKnown(code)) return false;
                    items.Add((code, count));
                }
                else
                {
                    if (_drops?.Groups.ContainsKey(code) != true) return false;
                    for (var draw = 0; draw < count; draw++)
                    {
                        if (DropRoll.TryResolveGroup(code, _drops.Groups, Random.Shared, out var drawn, out var drawnCount)
                            && drawnCount > 0 && IsKnown(drawn))
                        {
                            // PushItem joins the draws of a joinable item into one pile.
                            var pile = ItemObtainedNotice.IsJoinable(_catalog.UseFlags(drawn), ItemFlag.None)
                                ? items.FindIndex(item => item.Code == drawn) : -1;
                            if (pile < 0) items.Add((drawn, drawnCount));
                            else items[pile] = (drawn, items[pile].Count + drawnCount);
                        }
                    }
                }
            }
        }

        return true;

        bool IsKnown(int code) => _names?.TryGetItem(code, out _) == true;
    }

    /// <summary>The official answers each item by a TM_CS_TAKE_ITEM success, which is the client's "obtained" line.</summary>
    private static void TellObtained(GameClient client, IReadOnlyList<ItemEntity> obtained)
    {
        foreach (var added in obtained)
        {
            foreach (var frame in GameCharacterPackets.BuildInventory(new[] { added }))
            {
                client.Connection.Send(frame);
            }

            client.SendResult((ushort)GamePackets.TM_CS_TAKE_ITEM, (ushort)ResultCode.Success, unchecked((int)added.Id));
        }
    }

    private static ItemDeal Payment(ConnectionInfo info, IEnumerable<(int Code, long Count)> items, long gold) => new()
    {
        Given = items.Select(item => new ItemGrant(item.Code, item.Count)).ToArray(),
        Purse = gold > 0 ? () => new Purse(info.CharacterGold + gold) : null
    };

    private static bool HasEffect(Navislamia.Game.DataAccess.Repositories.Interfaces.ItemUseFields fields,
        ItemEffectInstant effect)
    {
        return (fields.BaseTypes is not null && Array.IndexOf(fields.BaseTypes, (short)effect) >= 0)
               || (fields.OptTypes is not null && Array.IndexOf(fields.OptTypes, (short)effect) >= 0);
    }

    private void ApplyEffects(GameClient client,
        Navislamia.Game.DataAccess.Repositories.Interfaces.ItemUseFields fields, uint targetHandle, int useFlags)
    {
        ApplySlots(client, fields.BaseTypes, fields.BaseVar1, fields.BaseVar2, fields, targetHandle, useFlags);
        ApplySlots(client, fields.OptTypes, fields.OptVar1, fields.OptVar2, fields, targetHandle, useFlags);
    }

    private static System.Collections.Generic.IEnumerable<int> RecallSlots(
        Navislamia.Game.DataAccess.Repositories.Interfaces.ItemUseFields fields)
    {
        foreach (var (types, values) in new[] { (fields.BaseTypes, fields.BaseVar1), (fields.OptTypes, fields.OptVar1) })
            if (types is not null && values is not null)
                for (var i = 0; i < Math.Min(types.Length, values.Length); i++)
                    if (types[i] == (short)ItemEffectInstant.Recall) yield return (int)values[i];
    }

    /// <summary>The skill ids an item's <c>Skill</c> slots cast.</summary>
    private static System.Collections.Generic.IEnumerable<int> SkillSlots(Navislamia.Game.DataAccess.Repositories.Interfaces.ItemUseFields fields)
    {
        foreach (var (types, values) in new[] { (fields.BaseTypes, fields.BaseVar1), (fields.OptTypes, fields.OptVar1) })
        {
            if (types is null || values is null)
            {
                continue;
            }

            for (var i = 0; i < Math.Min(types.Length, values.Length); i++)
            {
                if ((ItemEffectInstant)types[i] == ItemEffectInstant.Skill && values[i] > 0)
                {
                    yield return (int)values[i];
                }
            }
        }
    }

    private void ApplySlots(GameClient client, short[] types, decimal[] values, decimal[] levels,
        Navislamia.Game.DataAccess.Repositories.Interfaces.ItemUseFields fields, uint targetHandle, int useFlags)
    {
        if (types is null || values is null) return;
        var info = client.ConnectionInfo;
        for (var i = 0; i < Math.Min(types.Length, values.Length); i++)
        {
            var amount = (int)values[i];
            switch ((ItemEffectInstant)types[i])
            {
                case ItemEffectInstant.Recall:
                    _recall?.Offer(client, targetHandle, amount);
                    break;
                case ItemEffectInstant.WarpToSpecialPosition when levels is not null && i < levels.Length:
                    _states.ReturnTo(client, (float)values[i], (float)levels[i], 0);
                    break;
                case ItemEffectInstant.AddImmoralPoint:
                    MoralityRules.Set(client, Math.Max(0m, info.ImmoralPoint + values[i]));
                    break;
                case ItemEffectInstant.SetImmoralPoint:
                    MoralityRules.Set(client, Math.Max(0m, values[i]));
                    break;
                case ItemEffectInstant.IncHp:
                case ItemEffectInstant.IncHpPercent:
                    if (info.CharacterHp <= 0) break;
                    var maxHp = Math.Max(1, (int)_stats.Compute(info).Total.MaxHp);
                    var hpAdd = (ItemEffectInstant)types[i] == ItemEffectInstant.IncHpPercent
                        ? (int)(maxHp * values[i]) : amount;
                    info.Vitals.Change((hp, mp) => (hp <= 0 ? hp : Math.Min(maxHp, Math.Max(0, hp + hpAdd)), mp));
                    client.SendVitalProperty(GameStatPackets.BuildProperty(info.CharacterHandle, "hp", info.CharacterHp));
                    break;
                case ItemEffectInstant.IncMp:
                case ItemEffectInstant.IncMpPercent:
                    var maxMp = Math.Max(0, (int)_stats.Compute(info).Total.MaxMp);
                    var mpAdd = (ItemEffectInstant)types[i] == ItemEffectInstant.IncMpPercent
                        ? (int)(maxMp * values[i]) : amount;
                    info.Vitals.Change((hp, mp) => (hp, Math.Min(maxMp, Math.Max(0, mp + mpAdd))));
                    client.SendVitalProperty(GameStatPackets.BuildProperty(info.CharacterHandle, "mp", info.CharacterMp));
                    break;
                case ItemEffectInstant.AddState when fields.StateId is > 0 && fields.StateTime > 0:
                    _states.ApplyState(client, (int)fields.StateId.Value, fields.StateLevel,
                        ServerClock.FromSeconds(fields.StateTime));
                    break;
                case ItemEffectInstant.Skill when amount > 0:
                    // A spell cast for real was started before the use was acknowledged (CastItemSkill).
                    if (_states.IsCastItemSkill(amount)) break;
                    if (!ApplyRecoverySkill(client, fields, amount,
                            ItemUseRules.HasFlag(useFlags, ItemUseFlag.TargetUse) ? targetHandle : 0))
                        _states.ApplyItemSkill(client, amount,
                            levels is not null && i < levels.Length ? (int)levels[i] : 1, targetHandle);
                    break;
            }
        }
    }

    /// <summary>The first skill slot whose spell is cast for real (<see cref="ISkillCastService.IsCastItemSkill"/>).</summary>
    private (int SkillId, int Level)? CastSkillSlot(Navislamia.Game.DataAccess.Repositories.Interfaces.ItemUseFields fields)
    {
        foreach (var (types, values, levels) in new[] { (fields.BaseTypes, fields.BaseVar1, fields.BaseVar2),
                     (fields.OptTypes, fields.OptVar1, fields.OptVar2) })
        {
            if (types is null || values is null) continue;
            for (var i = 0; i < Math.Min(types.Length, values.Length); i++)
            {
                var skillId = (int)values[i];
                if ((ItemEffectInstant)types[i] == ItemEffectInstant.Skill && skillId > 0 && _states.IsCastItemSkill(skillId))
                {
                    var level = levels is not null && i < levels.Length ? (int)levels[i] : 1;
                    return (skillId, Math.Max(1, level));
                }
            }
        }

        return null;
    }

    /// <summary>
    /// What a return spell does when it fires (<c>StructSkill::TOWN_PORTAL</c>, <c>RETURN_FEATHER</c>,
    /// <c>RETURN_BACK_FEATHER</c>, StructSkill.cpp:6908-7020). The feather is spent then, not at the use.
    /// </summary>
    private async Task ReturnOnFireAsync(GameClient client, int skillId, uint itemHandle)
    {
        var info = client.ConnectionInfo;
        try
        {
            switch (skillId)
            {
                case Buffs.BuffCatalog.ReturnFeatherSkill:
                {
                    // The position the player left, kept by the Return Back Feather the feather leaves.
                    var (x, y) = info.PositionAt(ServerClock.Now);
                    var layer = info.Layer;
                    var deal = await _characterService.DealAsync(info.CharacterName, new ItemDeal
                    {
                        TakenHandle = itemHandle,
                        TakenCount = _ => 1,
                        Given = new[] { new ItemGrant(ReturnItems.ReturnBackFeather, 1, new long[] { (long)x, (long)y, layer, 0 }) }
                    });
                    if (!deal.Done)
                    {
                        return;
                    }

                    TellSpent(client, itemHandle, deal.Taken.Remaining);
                    foreach (var frame in GameCharacterPackets.BuildInventory(deal.Given.ToArray()))
                    {
                        client.Connection.Send(frame);
                    }

                    _states.TownPortal(client);
                    break;
                }
                case Buffs.BuffCatalog.ReturnBackFeatherSkill:
                {
                    var feather = await _characterService.GetItemByHandleAsync(info.CharacterName, itemHandle);
                    if (feather?.SocketItemIds is not { Length: >= 3 } sockets)
                    {
                        return;
                    }

                    // Spent first: the feather that left the bag meanwhile takes nobody anywhere.
                    if (!await SpendAsync(client, itemHandle)) return;
                    _states.ReturnTo(client, sockets[0], sockets[1], (byte)sockets[2]);
                    break;
                }
                default:
                    _states.TownPortal(client);
                    break;
            }
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Return spell {skillId} of {clientTag} failed when it fired", skillId,
                client.ClientTag);
        }
    }

    private Task<long> CountCarriedAsync(string characterName, int itemCode) =>
        new ItemCostLedger(_characterService).CountAsync(characterName, itemCode);

    /// <summary>One unit of the item spent, its stack update sent; false when it is gone.</summary>
    private async Task<bool> SpendAsync(GameClient client, uint itemHandle)
    {
        var remaining = await _characterService.ConsumeItemAsync(client.ConnectionInfo.CharacterName, itemHandle, 1);
        if (remaining is null)
        {
            return false;
        }

        TellSpent(client, itemHandle, remaining.Value);
        return true;
    }

    private static void TellSpent(GameClient client, uint itemHandle, long remaining) => client.Connection.Send(remaining == 0
        ? GameCharacterPackets.BuildDestroyItem(itemHandle)
        : GameCharacterPackets.BuildUpdateItemCount(itemHandle, remaining));

    private bool ApplyRecoverySkill(GameClient client,
        Navislamia.Game.DataAccess.Repositories.Interfaces.ItemUseFields fields, int skillId, uint target)
    {
        if (fields.RecoverySkills is null) return false;
        foreach (var skill in fields.RecoverySkills)
        {
            if (skill.SkillId != skillId) continue;
            if (IsSomebodyElse(client, target))
            {
                var givesHp = skill.EffectType == (int)SkillEffectType.AddHpByItem;
                _states.Recover(client, target, givesHp ? skill.Amount : 0, givesHp ? 0 : skill.Amount);
                return true;
            }

            var info = client.ConnectionInfo;
            if (info.CharacterHp <= 0) return true;
            if (skill.EffectType == (int)SkillEffectType.AddHpByItem)
            {
                var max = Math.Max(1, (int)_stats.Compute(info).Total.MaxHp);
                info.Vitals.Change((hp, mp) => (hp <= 0 ? hp : Math.Min(max, hp + skill.Amount), mp));
                client.SendVitalProperty(GameStatPackets.BuildProperty(info.CharacterHandle, "hp", info.CharacterHp));
            }
            else if (skill.EffectType == (int)SkillEffectType.AddMpByItem)
            {
                var max = Math.Max(0, (int)_stats.Compute(info).Total.MaxMp);
                info.Vitals.Change((hp, mp) => (hp, Math.Min(max, mp + skill.Amount)));
                client.SendVitalProperty(GameStatPackets.BuildProperty(info.CharacterHandle, "mp", info.CharacterMp));
            }
            return true;
        }
        return false;
    }
}
