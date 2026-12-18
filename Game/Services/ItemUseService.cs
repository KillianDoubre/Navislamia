using System;
using System.Collections.Generic;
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

    public ItemUseService(ICharacterService characterService, IItemUseCatalog catalog,
        IPetSummonService petSummon, ISkillCastService states, IStatService stats,
        Progression.ITitleService titles = null, Huntaholic.IHuntaholicCatalog huntaholics = null,
        IRecallFeatherService recall = null, Stats.IStateCatalog stateCatalog = null,
        IEquipmentService equipment = null, IPkFieldService pkFields = null,
        Auction.IAuctionCatalog names = null, IMonsterDropCatalog drops = null,
        Deathmatch.IDeathmatchCatalog deathmatch = null)
    {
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

        // A fall from a mount takes STATUS_ITEM_USABLE away like a stun (CalculateStat.cpp, FALL_FROM_SUMMON).
        if (Creatures.SummonFall.IsActive(info, ServerClock.Now))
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
        var huntaholicGate = ItemUseRules.CheckHuntaholic(_catalog.UseFlags((int)item.ItemResourceId), inHuntaholic);
        if (huntaholicGate != ResultCode.Success)
        {
            client.SendResult(UseItemRequestId, (ushort)huntaholicGate, value);
            return;
        }

        var inDeathmatch = _deathmatch is not null && _deathmatch.IsInDeathmatch(info.X, info.Y);
        var deathmatchGate = ItemUseRules.CheckDeathmatch(_catalog.UseFlags((int)item.ItemResourceId), inDeathmatch);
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
        if (hasFields && CastSkillSlot(fields) is { } castSkill)
        {
            var itemHandle = request.ItemHandle;
            Action<GameClient> onFire = null;
            if (castSkill.SkillId is Buffs.BuffCatalog.TownPortalSkill or Buffs.BuffCatalog.ReturnFeatherSkill
                or Buffs.BuffCatalog.ReturnBackFeatherSkill)
            {
                onFire = caster => _ = ReturnOnFireAsync(caster, castSkill.SkillId, itemHandle);
            }
            else if (_states.TryGetItemCost(castSkill.SkillId, castSkill.Level, out var costCode, out var costCount))
            {
                // StructSkill::Cast: NOT_ENOUGH_ITEM without var(level) units of item var0; ProcSkill spends them.
                if (await CountCarriedAsync(info.CharacterName, costCode) < costCount)
                {
                    client.SendResult(UseItemRequestId, (ushort)ResultCode.NotEnoughItem, value);
                    return;
                }

                onFire = caster => _ = SpendCostAsync(caster, costCode, costCount);
            }

            var started = _states.CastItemSkill(client, castSkill.SkillId, castSkill.Level, request.TargetHandle,
                itemHandle, onFire);
            if (started != ResultCode.Success)
            {
                client.SendResult(UseItemRequestId, (ushort)started, value);
                return;
            }
        }

        if (generatedGold > 0 && !info.TryCreditGold(generatedGold, GoldRules.MaxCarried))
        {
            client.SendResult(UseItemRequestId, (ushort)ResultCode.TooMuchMoney, value);
            return;
        }

        // NGemity erases the unit inside Player::UseItem, so the stack update (TS_SC_UPDATE_ITEM_COUNT,
        // or TS_SC_DESTROY_ITEM for the last unit) leaves before the result. A return feather is spent when its
        // spell fires instead (StructPlayer::UseItem's item code list, StructPlayer.cpp:3836-3852).
        if (_catalog.IsConsumedOnUse((int)item.ItemResourceId)
            && !ReturnItems.IsSpentWhenCast((int)item.ItemResourceId)
            && !(hasFields && HasEffect(fields, ItemEffectInstant.WarpToSpecialPosition)))
        {
            long? remaining;
            try
            {
                remaining = await _characterService.ConsumeItemAsync(info.CharacterName, request.ItemHandle, 1);
            }
            catch (Exception exception)
            {
                _logger.Error(exception, "Could not consume item {itemHandle} for {clientTag}",
                    request.ItemHandle, client.ClientTag);
                info.AddGold(-generatedGold);
                client.SendResult(UseItemRequestId, (ushort)ResultCode.DBError, value);
                return;
            }

            // The item can vanish between the read and the consumption (a concurrent erase).
            if (remaining is null)
            {
                info.AddGold(-generatedGold);
                client.SendResult(UseItemRequestId, (ushort)ResultCode.NotExist, value);
                return;
            }

            client.Connection.Send(remaining == 0
                ? GameCharacterPackets.BuildDestroyItem(request.ItemHandle)
                : GameCharacterPackets.BuildUpdateItemCount(request.ItemHandle, remaining.Value));
        }

        // A successful use answers twice, in the order of NGemity's WorldSession::onUseItem
        // (Chihiro/src/Network/GameNetwork/WorldSession.cpp:1336 then :1375): the generic
        // acknowledgement, then the use result echoing the item and target handles of the request.
        client.SendResult(UseItemRequestId, (ushort)ResultCode.Success, value);
        client.Connection.Send(GameCharacterPackets.BuildUseItemResult(request.ItemHandle, request.TargetHandle));
        if (hasFields)
        {
            if (grouped && fields.CoolTime > 0)
            {
                info.ItemCooldowns[cooldownKey] = unchecked(now + ServerClock.FromSeconds(fields.CoolTime));
                client.Connection.Send(GameCharacterPackets.BuildItemCoolTime(info.ItemCooldowns, now));
            }
            ApplyEffects(client, fields, request.TargetHandle);
        }

        if (generatedGold > 0)
        {
            client.SendVitalProperty(GameStatPackets.BuildProperty(info.CharacterHandle, "gold", info.CharacterGold));
        }

        await GiveGeneratedAsync(client, generated);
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
    private async Task GiveGeneratedAsync(GameClient client, List<(int Code, long Count)> items)
    {
        foreach (var (code, count) in items)
        {
            try
            {
                var added = await _characterService.AddItemAsync(client.ConnectionInfo.CharacterName, code, count);
                if (added is null) continue;
                foreach (var frame in GameCharacterPackets.BuildInventory(new[] { added }))
                {
                    client.Connection.Send(frame);
                }

                client.SendResult((ushort)GamePackets.TM_CS_TAKE_ITEM, (ushort)ResultCode.Success, unchecked((int)added.Id));
            }
            catch (Exception exception)
            {
                _logger.Error(exception, "Could not give {count} of generated item {code} to {clientTag}", count, code,
                    client.ClientTag);
            }
        }
    }

    private static bool HasEffect(Navislamia.Game.DataAccess.Repositories.Interfaces.ItemUseFields fields,
        ItemEffectInstant effect)
    {
        return (fields.BaseTypes is not null && Array.IndexOf(fields.BaseTypes, (short)effect) >= 0)
               || (fields.OptTypes is not null && Array.IndexOf(fields.OptTypes, (short)effect) >= 0);
    }

    private void ApplyEffects(GameClient client,
        Navislamia.Game.DataAccess.Repositories.Interfaces.ItemUseFields fields, uint targetHandle = 0)
    {
        ApplySlots(client, fields.BaseTypes, fields.BaseVar1, fields.BaseVar2, fields, targetHandle);
        ApplySlots(client, fields.OptTypes, fields.OptVar1, fields.OptVar2, fields, targetHandle);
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
        Navislamia.Game.DataAccess.Repositories.Interfaces.ItemUseFields fields, uint targetHandle = 0)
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
                    info.CharacterHp = Math.Min(maxHp, Math.Max(0, info.CharacterHp + hpAdd));
                    client.SendVitalProperty(GameStatPackets.BuildProperty(info.CharacterHandle, "hp", info.CharacterHp));
                    break;
                case ItemEffectInstant.IncMp:
                case ItemEffectInstant.IncMpPercent:
                    var maxMp = Math.Max(0, (int)_stats.Compute(info).Total.MaxMp);
                    var mpAdd = (ItemEffectInstant)types[i] == ItemEffectInstant.IncMpPercent
                        ? (int)(maxMp * values[i]) : amount;
                    info.CharacterMp = Math.Min(maxMp, Math.Max(0, info.CharacterMp + mpAdd));
                    client.SendVitalProperty(GameStatPackets.BuildProperty(info.CharacterHandle, "mp", info.CharacterMp));
                    break;
                case ItemEffectInstant.AddState when fields.StateId is > 0 && fields.StateTime > 0:
                    _states.ApplyState(client, (int)fields.StateId.Value, fields.StateLevel,
                        ServerClock.FromSeconds(fields.StateTime));
                    break;
                case ItemEffectInstant.Skill when amount > 0:
                    // A spell cast for real was started before the use was acknowledged (CastItemSkill).
                    if (_states.IsCastItemSkill(amount)) break;
                    if (!ApplyRecoverySkill(client, fields, amount))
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
                    if (!await SpendAsync(client, itemHandle))
                    {
                        return;
                    }

                    var back = await _characterService.AddItemAsync(info.CharacterName, ReturnItems.ReturnBackFeather, 1,
                        new long[] { (long)x, (long)y, layer, 0 });
                    if (back is not null)
                    {
                        foreach (var frame in GameCharacterPackets.BuildInventory(new[] { back }))
                        {
                            client.Connection.Send(frame);
                        }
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

                    _states.ReturnTo(client, sockets[0], sockets[1], (byte)sockets[2]);
                    await SpendAsync(client, itemHandle);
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

    /// <summary><c>ProcSkill</c>'s <c>EraseItem( costItem, requiredItemCount )</c>, stack by stack.</summary>
    private Task SpendCostAsync(GameClient client, int itemCode, long count) =>
        new ItemCostLedger(_characterService).SpendAsync(client, itemCode, count);

    /// <summary>One unit of the item spent, its stack update sent; false when it is gone.</summary>
    private async Task<bool> SpendAsync(GameClient client, uint itemHandle)
    {
        var remaining = await _characterService.ConsumeItemAsync(client.ConnectionInfo.CharacterName, itemHandle, 1);
        if (remaining is null)
        {
            return false;
        }

        client.Connection.Send(remaining == 0
            ? GameCharacterPackets.BuildDestroyItem(itemHandle)
            : GameCharacterPackets.BuildUpdateItemCount(itemHandle, remaining.Value));
        return true;
    }

    private bool ApplyRecoverySkill(GameClient client,
        Navislamia.Game.DataAccess.Repositories.Interfaces.ItemUseFields fields, int skillId)
    {
        if (fields.RecoverySkills is null) return false;
        foreach (var skill in fields.RecoverySkills)
        {
            if (skill.SkillId != skillId) continue;
            var info = client.ConnectionInfo;
            if (info.CharacterHp <= 0) return true;
            if (skill.EffectType == (int)SkillEffectType.AddHpByItem)
            {
                var max = Math.Max(1, (int)_stats.Compute(info).Total.MaxHp);
                info.CharacterHp = Math.Min(max, info.CharacterHp + skill.Amount);
                client.SendVitalProperty(GameStatPackets.BuildProperty(info.CharacterHandle, "hp", info.CharacterHp));
            }
            else if (skill.EffectType == (int)SkillEffectType.AddMpByItem)
            {
                var max = Math.Max(0, (int)_stats.Compute(info).Total.MaxMp);
                info.CharacterMp = Math.Min(max, info.CharacterMp + skill.Amount);
                client.SendVitalProperty(GameStatPackets.BuildProperty(info.CharacterHandle, "mp", info.CharacterMp));
            }
            return true;
        }
        return false;
    }
}
