using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Interfaces;
using Serilog;

namespace Navislamia.Game.Services;

public class EquipmentService : IEquipmentService
{
    private const ushort EquipRequestId = (ushort)GamePackets.TM_CS_PUTON_ITEM;
    private const ushort UnequipRequestId = (ushort)GamePackets.TM_CS_PUTOFF_ITEM;
    private const ushort EquipSetRequestId = (ushort)GamePackets.TM_CS_PUTON_ITEM_SET;

    private readonly ILogger _logger = Log.ForContext<EquipmentService>();
    private readonly ICharacterService _characterService;
    private readonly IStatService _statService;
    private readonly IItemWearCatalog _wearCatalog;
    private readonly IPlayerVisibilityService _visibility;
    private readonly Weight.ICarriedWeightService _weights;
    private readonly Casting.ICastInterrupts _casts;
    private readonly IItemMatchCatalog _itemMatch;
    private readonly FrozenDictionary<int, JobWearFields> _jobs;
    private readonly bool _depthFlags;

    public EquipmentService(ICharacterService characterService, IStatService statService,
        IItemWearCatalog wearCatalog, IPlayerVisibilityService visibility,
        IJobResourceRepository jobs, Weight.ICarriedWeightService weights = null, Casting.ICastInterrupts casts = null,
        IItemMatchCatalog itemMatch = null)
    {
        _itemMatch = itemMatch;
        _weights = weights;
        _casts = casts;
        _characterService = characterService;
        _statService = statService;
        _wearCatalog = wearCatalog;
        _visibility = visibility;
        _jobs = jobs.GetWearFields().ToFrozenDictionary(j => j.Job);
        _depthFlags = JobDepths.AreFlags(_jobs.Values.Select(j => j.JobDepth));
    }

    public async Task EquipAsync(GameClient client, GameActionPackets.PutonItemRequest request)
    {
        var info = client.ConnectionInfo;
        if (request.TargetHandle != 0 && request.TargetHandle != info.CharacterHandle)
        {
            client.SendResult(EquipRequestId, (ushort)ResultCode.NotExist, 0);
            return;
        }

        if (info.CharacterHp <= 0)
        {
            client.SendResult(EquipRequestId, (ushort)ResultCode.NotActable, 0);
            return;
        }

        // A spare slot (24..27) takes the item of its main twin unjudged: StructPlayer::TranslateWearPosition judges
        // a spare item when the swap (223) brings it to the main slot, not before. Twohand (99) and TwofingerRing (94)
        // fold onto Weapon (0) and Ring (8) just like on TM_CS_PUTON_ITEM_SET (281).
        var spare = IsSpare(request.Position);
        ItemWearType slot;
        if (spare)
        {
            slot = (ItemWearType)request.Position;
        }
        else if (!ItemWearRules.TryResolveSlot((ItemWearType)request.Position, out slot))
        {
            client.SendResult(EquipRequestId, (ushort)ResultCode.InvalidArgument, 0);
            return;
        }

        var belt = slot == ItemWearType.Belt;
        await info.EquipmentLock.WaitAsync();
        try
        {
            if (belt)
            {
                await info.BeltGate.WaitAsync();
            }

            try
            {
                var placement = spare
                    ? new Placement(await JudgeSpareAsync(info, request.ItemHandle, slot), slot, Array.Empty<ItemWearType>())
                    : await PlaceAsync(info, request.ItemHandle, (ItemWearType)request.Position, slot);
                if (placement.Code != (ushort)ResultCode.Success)
                {
                    client.SendResult(EquipRequestId, placement.Code, 0);
                    return;
                }

                var step = await EquipAtSlotAsync(client, info, request.ItemHandle, placement.Slot, placement.Cleared);
                if (!step.Succeeded)
                {
                    client.SendResult(EquipRequestId, step.Code, 0);
                    return;
                }

                var handle = info.CharacterHandle;
                SendStatInfo(client, info, handle, step.Character);
                client.SendResult(EquipRequestId, (ushort)ResultCode.Success, 0);
                PublishWear(client, step.Character);
            }
            finally
            {
                if (belt)
                {
                    info.BeltGate.Release();
                }
            }
        }
        finally
        {
            info.EquipmentLock.Release();
        }
    }

    /// <summary>
    /// <c>TM_CS_PUTON_ITEM_SET</c> (281): a whole set of equipment in one request. The rank of a handle is the slot
    /// it is meant for (<c>onPutonItemSet</c>), kept when the item can go there; otherwise the item goes to the slot
    /// its own resource declares. A zero handle
    /// means "nothing in this slot" and is left untouched — this request never unequips — and a handle
    /// that fails does not stop the following ones. The answer is a single result, because the client
    /// has one handler for id 281.
    /// </summary>
    public async Task EquipSetAsync(GameClient client, uint[] handles)
    {
        var info = client.ConnectionInfo;
        if (info.CharacterHp <= 0)
        {
            client.SendResult(EquipSetRequestId, (ushort)ResultCode.NotActable, 0);
            return;
        }

        await info.EquipmentLock.WaitAsync();
        try
        {
            var equipped = 0;
            var firstError = (ushort)ResultCode.Success;
            CharacterEntity character = null;

            for (var index = 0; index < handles.Length; index++)
            {
                var itemHandle = handles[index];
                if (itemHandle == 0)
                {
                    continue;
                }

                EquipStep step;
                try
                {
                    var own = await ResolveSlotAsync(info.CharacterName, itemHandle);
                    var placement = own.Code != (ushort)ResultCode.Success
                        ? new Placement(own.Code, ItemWearType.None, null)
                        : await PlaceAsync(info, itemHandle, (ItemWearType)index, own.Slot);
                    if (placement.Code == (ushort)ResultCode.NotActable && index != (int)own.Slot)
                    {
                        placement = await PlaceAsync(info, itemHandle, own.Slot, own.Slot);
                    }

                    step = placement.Code != (ushort)ResultCode.Success
                        ? new EquipStep(placement.Code, null)
                        : await EquipAtSlotAsync(client, info, itemHandle, placement.Slot, placement.Cleared);
                }
                catch (Exception exception)
                {
                    _logger.Error(exception, "Could not equip item {itemHandle} of an equipment set for {clientTag}",
                        itemHandle, client.ClientTag);
                    step = new EquipStep((ushort)ResultCode.DBError, null);
                }

                if (step.Succeeded)
                {
                    equipped++;
                    character = step.Character;
                    continue;
                }

                if (firstError == (ushort)ResultCode.Success)
                {
                    firstError = step.Code;
                }
            }

            if (equipped == 0)
            {
                // Nothing was equipped: report the first refusal. A frame that carried no handle at all has
                // no refusal to report and is answered like a frame that cannot be acted on, the same
                // InvalidArgument the truncated frame receives.
                client.SendResult(EquipSetRequestId,
                    firstError == (ushort)ResultCode.Success ? (ushort)ResultCode.InvalidArgument : firstError, 0);
                return;
            }

            var handle = info.CharacterHandle;
            SendStatInfo(client, info, handle, character);
            client.SendResult(EquipSetRequestId, (ushort)ResultCode.Success, 0);
            PublishWear(client, character);
        }
        finally
        {
            info.EquipmentLock.Release();
        }
    }

    private static bool IsSpare(sbyte position) =>
        position is >= (sbyte)ItemWearType.SpareWeapon and <= (sbyte)ItemWearType.SpareDecoShield;

    public async Task UnequipAsync(GameClient client, GameActionPackets.PutoffItemRequest request)
    {
        var info = client.ConnectionInfo;
        if (request.TargetHandle != 0 && request.TargetHandle != info.CharacterHandle)
        {
            client.SendResult(UnequipRequestId, (ushort)ResultCode.NotExist, 0);
            return;
        }

        if (!ItemWearRules.IsWearableSlot(request.Position) && !IsSpare(request.Position))
        {
            client.SendResult(UnequipRequestId, (ushort)ResultCode.InvalidArgument, 0);
            return;
        }

        if (info.CharacterHp <= 0)
        {
            client.SendResult(UnequipRequestId, (ushort)ResultCode.NotActable, 0);
            return;
        }

        // StructPlayer::putoffItem on WEAR_ARMULET: a necklace keeps the lak it carries ("a necklace holding lak cannot
        // be taken off"), otherwise one necklace would fill every character in turn.
        if ((ItemWearType)request.Position == ItemWearType.Armulet && info.CharacterChaos > 0)
        {
            client.SendResult(UnequipRequestId, (ushort)ResultCode.AccessDenied, 0);
            return;
        }

        var belt = request.Position == (sbyte)ItemWearType.Belt;
        await info.EquipmentLock.WaitAsync();
        try
        {
            if (belt)
            {
                await info.BeltGate.WaitAsync();
            }

            try
            {
                // Unit::putoffItem on WEAR_BAG_SLOT: TooHeavy while overloaded, or if the load would pass the
                // maximum without the bag's own capacity.
                if ((ItemWearType)request.Position == ItemWearType.BagSlot && _weights is not null)
                {
                    var bag = (await _characterService.GetWornItemsAsync(info.CharacterName))
                        .FirstOrDefault(carried => ItemWearRules.IsWornByPlayerAt(carried, ItemWearType.BagSlot));
                    if (bag is not null && !_weights.CanTakeOffBag(info, (int)bag.ItemResourceId))
                    {
                        client.SendResult(UnequipRequestId, (ushort)ResultCode.TooHeavy, 0);
                        return;
                    }
                }

                var character = await TakeOffSlotAsync(client, info, (ItemWearType)request.Position);
                if (character is null)
                {
                    client.SendResult(UnequipRequestId, (ushort)ResultCode.NotExist, 0);
                    return;
                }

                SendStatInfo(client, info, info.CharacterHandle, character);
                client.SendResult(UnequipRequestId, (ushort)ResultCode.Success, 0);
                PublishWear(client, character);
            }
            catch (Exception exception)
            {
                _logger.Error(exception, "Could not unequip slot {position} for {clientTag}", request.Position,
                    client.ClientTag);
                client.SendResult(UnequipRequestId, (ushort)ResultCode.DBError, 0);
            }
            finally
            {
                if (belt)
                {
                    info.BeltGate.Release();
                }
            }
        }
        finally
        {
            info.EquipmentLock.Release();
        }
    }

    /// <summary>The item of <paramref name="slot"/> goes back to the bag; null when there is none.</summary>
    private async Task<CharacterEntity> TakeOffSlotAsync(GameClient client, ConnectionInfo info, ItemWearType slot)
    {
        var item = await _characterService.UnequipItemAsync(info.CharacterName, slot);
        if (item is null)
        {
            return null;
        }

        // StructPlayer::putoffItem: taking the ride item off ends the ride.
        if (slot == ItemWearType.RideItem)
        {
            EndItemRide(client);
        }

        SendItemWear(client, info.CharacterHandle, item);
        await TakeOffWithAsync(client, info, item, slot);
        return item.Character;
    }

    public async Task TakeOffAsync(GameClient client, IReadOnlyCollection<ItemWearType> slots)
    {
        if (slots.Count == 0)
        {
            return;
        }

        var info = client.ConnectionInfo;
        await info.EquipmentLock.WaitAsync();
        try
        {
            await info.BeltGate.WaitAsync();
            try
            {
                CharacterEntity character = null;
                foreach (var slot in slots)
                {
                    character = await TakeOffSlotAsync(client, info, slot) ?? character;
                }

                if (character is not null)
                {
                    SendStatInfo(client, info, info.CharacterHandle, character);
                    PublishWear(client, character);
                }
            }
            finally
            {
                info.BeltGate.Release();
            }
        }
        finally
        {
            info.EquipmentLock.Release();
        }
    }

    /// <summary>
    /// The slot a handle of 281 must be placed in: the <c>wear_type</c> of its item resource. An item
    /// the character does not own is <c>AccessDenied</c>, the code 200 answers for an unknown handle. A
    /// resource the catalog does not know, or one whose wear type is not a slot <c>TM_SC_WEAR_INFO</c>
    /// can report, is <c>InvalidArgument</c>: the index of the handle in the request is never used as a
    /// fallback, since that reading is not established. The port requirements come back with the
    /// slot, so the caller judges them without a second read of the item.
    /// </summary>
    private async Task<(ushort Code, ItemWearType Slot, ItemWearFields? Fields)> ResolveSlotAsync(
        string characterName, uint itemHandle)
    {
        var item = await _characterService.GetItemByHandleAsync(characterName, itemHandle);
        if (item is null)
        {
            return ((ushort)ResultCode.AccessDenied, ItemWearType.None, null);
        }

        if (!_wearCatalog.TryGetWearFields(item.ItemResourceId, out var fields) ||
            !ItemWearRules.TryResolveSlot(fields.WearType, out var slot))
        {
            return ((ushort)ResultCode.InvalidArgument, ItemWearType.None, null);
        }

        return ((ushort)ResultCode.Success, slot, fields);
    }

    /// <summary>
    /// The refusal the port requirements of an item handle give (<c>NotActable</c>, the code the
    /// official server answers for an unmet requirement), or <c>Success</c> when the item may be judged
    /// and passes. A handle the character does not own, and a resource no catalog knows, are left to
    /// the equip path itself: that is where the code for an unknown handle lives, and an unreadable
    /// resource must not be refused by a rule that could not be read (the same choice as
    /// <c>ICharacterService.UnbindSkillCardAsync</c>). A read that throws is answered <c>DBError</c>,
    /// the code the equip path already sends for a database failure, so the request is never left
    /// unanswered.
    /// </summary>
    private async Task<Placement> PlaceAsync(ConnectionInfo info, uint itemHandle, ItemWearType requested,
        ItemWearType fallback)
    {
        try
        {
            var item = await _characterService.GetItemByHandleAsync(info.CharacterName, itemHandle);
            if (item is null || !_wearCatalog.TryGetWearFields(item.ItemResourceId, out var fields))
            {
                return new Placement((ushort)ResultCode.Success, fallback, Array.Empty<ItemWearType>());
            }

            if (!IsInState(item))
            {
                return Placement.Refused(ResultCode.AccessDenied);
            }

            if (!IsWearAllowed(fields, info) || Creatures.SummonWearRules.IsCardForm(item.Flag))
            {
                return Placement.Refused(ResultCode.NotActable);
            }

            var worn = WornBy(await _characterService.GetWornItemsAsync(info.CharacterName));
            if (!WearPlacement.TryPlace(WearPlacement.PieceOf(fields), requested, slot => PieceAt(worn, slot),
                    Combat.DualWield.Levels(info.LearnedSkills), out var place, out var cleared)
                || (cleared.Contains(ItemWearType.Armulet) && info.CharacterChaos > 0)
                || (place == ItemWearType.BagSlot && worn.TryGetValue(place, out var bag) && _weights is not null
                    && !_weights.CanReplaceBag(info, (int)bag.ItemResourceId, (int)item.ItemResourceId)))
            {
                return Placement.Refused(ResultCode.NotActable);
            }

            return new Placement((ushort)ResultCode.Success, place, cleared);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not judge the wear requirements of item {itemHandle} of {characterName}",
                itemHandle, info.CharacterName);
            return Placement.Refused(ResultCode.DBError);
        }
    }

    /// <summary><c>StructItem::IsWearable</c>: neither a failed craft nor a piece worn out.</summary>
    private bool IsInState(ItemEntity item) =>
        (item.Flag == ItemFlag.None || (unchecked((uint)item.Flag) & FailedFlagMask) == 0)
        && !EtherealWearRules.Exhausted(item, _itemMatch);

    private const uint FailedFlagMask = 1u << (int)ItemFlag.Failed;

    private static Dictionary<ItemWearType, ItemEntity> WornBy(IEnumerable<ItemEntity> items)
    {
        var worn = new Dictionary<ItemWearType, ItemEntity>();
        foreach (var item in items ?? Array.Empty<ItemEntity>())
        {
            if (ItemWearRules.IsWornByPlayer(item))
            {
                worn.TryAdd(item.WearInfo, item);
            }
        }

        return worn;
    }

    private WornPiece? PieceAt(IReadOnlyDictionary<ItemWearType, ItemEntity> worn, ItemWearType slot) =>
        worn.TryGetValue(slot, out var item)
            ? _wearCatalog.TryGetWearFields(item.ItemResourceId, out var fields)
                ? WearPlacement.PieceOf(fields) : new WornPiece(slot, ItemType.Etc)
            : null;

    /// <summary>
    /// What cannot stay once <paramref name="item"/> left <paramref name="slot"/> follows it to the bag: the left weapon
    /// of a pair, the decoration of the piece.
    /// </summary>
    private async Task TakeOffWithAsync(GameClient client, ConnectionInfo info, ItemEntity item, ItemWearType slot)
    {
        var worn = WornBy(item.Character?.Items);
        worn[slot] = item;
        var others = WearPlacement.TakenOffWith(slot, at => PieceAt(worn, at))
            .Where(other => other != slot).Select(other => worn[other]).ToList();
        if (others.Count == 0)
        {
            return;
        }

        await _characterService.UnwearItemsAsync(info.CharacterName, others.Select(other => other.Id).ToList());
        foreach (var other in others)
        {
            other.WearInfo = ItemWearType.None;
            SendItemWear(client, info.CharacterHandle, other);
        }
    }

    public bool CanWear(ConnectionInfo info, long itemResourceId) =>
        !_wearCatalog.TryGetWearFields(itemResourceId, out var fields) || fields.WearType == ItemWearType.None
        || IsWearAllowed(fields, info);

    private bool IsWearAllowed(ItemWearFields fields, ConnectionInfo info) =>
        IsWearAllowed(fields, info.CharacterLevel, info.CharacterRace, info.CharacterJob);

    private bool IsWearAllowed(ItemWearFields fields, int level, int race, int currentJob)
    {
        var jobId = currentJob == 0 ? race switch { 3 => 100, 4 => 200, 5 => 300, _ => 0 } : currentJob;
        return _jobs.TryGetValue(jobId, out var job)
            && ItemWearRules.IsWearAllowed(fields, level, race, job.JobClass,
                JobDepths.ToIndex(job.JobDepth, _depthFlags));
    }

    /// <summary>
    /// The items the character wears that <c>DB_Login::readEquipItemList</c> would refuse to wear again: a main slot
    /// (0..23) already taken by an earlier item, or an item that no longer passes its requirements (level, race,
    /// class, job depth). The spare set (24..27) is not judged — <c>StructPlayer::TranslateWearPosition</c> leaves it
    /// to the swap — and an item a summon wears is the summon's.
    /// </summary>
    public IReadOnlyList<ItemEntity> FindUnwearableItems(CharacterEntity character)
    {
        if (character.Items is null)
        {
            return Array.Empty<ItemEntity>();
        }

        var level = character.Lv > 0 ? character.Lv : 1;
        var skills = character.Skills?.GroupBy(skill => skill.SkillId)
            .ToDictionary(group => group.Key, group => (byte)group.Max(skill => skill.Level));
        var taken = new Dictionary<ItemWearType, ItemEntity>();
        List<ItemEntity> refused = null;
        // Slot by slot: the left hand and the decorations are judged against the pieces already accepted.
        foreach (var item in character.Items.Where(item => item.EquippedBySummonId is null)
                     .OrderBy(item => item.WearInfo).ThenBy(item => item.Id))
        {
            if (!ItemWearRules.IsWearableSlot(item.WearInfo))
            {
                continue;
            }

            if (_wearCatalog.TryGetWearFields(item.ItemResourceId, out var fields)
                && IsWearAllowed(fields, level, character.Race, (int)character.CurrentJob)
                && StaysAt(fields, item.WearInfo, taken, Combat.DualWield.Levels(skills)))
            {
                taken.Add(item.WearInfo, item);
            }
            else
            {
                (refused ??= new List<ItemEntity>()).Add(item);
            }
        }

        return (IReadOnlyList<ItemEntity>)refused ?? Array.Empty<ItemEntity>();
    }

    /// <summary>Whether a piece holds its slot next to <paramref name="worn"/> without moving or taking anything off.</summary>
    private bool StaysAt(ItemWearFields fields, ItemWearType slot, IReadOnlyDictionary<ItemWearType, ItemEntity> worn,
        Func<int, int> skills) =>
        WearPlacement.TryPlace(WearPlacement.PieceOf(fields), slot, at => PieceAt(worn, at), skills, out var place,
            out var cleared) && place == slot && cleared.Count == 0;

    public async Task TakeOffForbiddenAsync(GameClient client)
    {
        var info = client.ConnectionInfo;
        var worn = new CharacterEntity
        {
            Lv = info.CharacterLevel, Race = info.CharacterRace, CurrentJob = (Job)info.CharacterJob,
            Items = await _characterService.GetWornItemsAsync(info.CharacterName),
            Skills = info.LearnedSkills.Select(skill => new CharacterSkillEntity { SkillId = skill.Key, Level = skill.Value }).ToList()
        };
        var refused = FindUnwearableItems(worn);
        foreach (var item in refused)
        {
            _logger.Information("{name} may no longer wear item {item} ({resource}) at {slot}: taken off", info.CharacterName,
                item.Id, item.ItemResourceId, item.WearInfo);
        }

        await TakeOffAsync(client, refused.Select(item => item.WearInfo).ToArray());
    }

    /// <summary>
    /// World entry: the refused items of <see cref="FindUnwearableItems"/> go back to the bag, in the loaded character
    /// (so the stats, the wear frame and the inventory sent next see them unworn) and in the database.
    /// </summary>
    public async Task RevalidateWornItemsAsync(CharacterEntity character)
    {
        var refused = FindUnwearableItems(character);
        if (refused.Count == 0)
        {
            return;
        }

        foreach (var item in refused)
        {
            _logger.Information("{name} no longer meets the requirements of item {item} ({resource}) at {slot}: unworn",
                character.CharacterName, item.Id, item.ItemResourceId, item.WearInfo);
            item.WearInfo = ItemWearType.None;
        }

        await _characterService.UnwearItemsAsync(character.CharacterName, refused.Select(item => item.Id).ToList());
    }

    /// <summary>
    /// Equips one item at a slot the server already judged, sending the wear information of the item
    /// that moved and of the one it displaced. Nothing is sent when the equip fails: the caller owns
    /// the answer to its own request id.
    /// </summary>
    private async Task<EquipStep> EquipAtSlotAsync(GameClient client, ConnectionInfo info, uint itemHandle,
        ItemWearType slot, IReadOnlyList<ItemWearType> cleared)
    {
        try
        {
            var result = cleared.Any(other => other != slot)
                ? await _characterService.EquipItemAsync(info.CharacterName, itemHandle, slot, cleared)
                : await _characterService.EquipItemAsync(info.CharacterName, itemHandle, slot);

            switch (result.Outcome)
            {
                case EquipItemOutcome.NotFound:
                    return new EquipStep((ushort)ResultCode.AccessDenied, null);
                case EquipItemOutcome.AlreadyWorn:
                    return new EquipStep((ushort)ResultCode.NotActable, null);
            }

            var handle = info.CharacterHandle;
            foreach (var displaced in result.TakenOff ?? Array.Empty<ItemEntity>())
            {
                // The ride item displaced from slot 22 ends the ride it carried (StructPlayer::putoffItem).
                if (slot == ItemWearType.RideItem)
                {
                    EndItemRide(client);
                }

                SendItemWear(client, handle, displaced);
            }

            SendItemWear(client, handle, result.Equipped);
            return new EquipStep((ushort)ResultCode.Success, result.Character);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not equip item {itemHandle} at slot {position} for {clientTag}",
                itemHandle, slot, client.ClientTag);
            return new EquipStep((ushort)ResultCode.DBError, null);
        }
    }

    public async Task<bool> EquipRideItemAsync(GameClient client, uint itemHandle)
    {
        var info = client.ConnectionInfo;
        await info.EquipmentLock.WaitAsync();
        try
        {
            var placement = await PlaceAsync(info, itemHandle, ItemWearType.RideItem, ItemWearType.RideItem);
            if (placement.Code != (ushort)ResultCode.Success)
            {
                return false;
            }

            var step = await EquipAtSlotAsync(client, info, itemHandle, placement.Slot, placement.Cleared);
            if (!step.Succeeded)
            {
                return false;
            }

            SendStatInfo(client, info, info.CharacterHandle, step.Character);
            PublishWear(client, step.Character);
            return true;
        }
        finally
        {
            info.EquipmentLock.Release();
        }
    }

    private void EndItemRide(GameClient client)
    {
        if (Riding.ItemRiding.Current(client.ConnectionInfo) is { } ride)
        {
            _casts?.RemoveState(client, ride.StateId);
        }
    }

    /// <summary>The main slot a spare slot doubles (<c>WEAR_SPARE_*</c> minus 24).</summary>
    public static ItemWearType MainOf(ItemWearType spare) => spare switch
    {
        ItemWearType.SpareWeapon => ItemWearType.Weapon,
        ItemWearType.SpareShield => ItemWearType.Shield,
        ItemWearType.SpareDecoWeapon => ItemWearType.DecoWeapon,
        ItemWearType.SpareDecoShield => ItemWearType.DecoShield,
        _ => ItemWearType.None
    };

    /// <summary>A spare slot takes an item whose own slot is the spare's main twin.</summary>
    private async Task<ushort> JudgeSpareAsync(ConnectionInfo info, uint itemHandle, ItemWearType spare)
    {
        var placement = await ResolveSlotAsync(info.CharacterName, itemHandle);
        if (placement.Code != (ushort)ResultCode.Success)
        {
            return placement.Code;
        }

        return placement.Slot == MainOf(spare) ? (ushort)ResultCode.Success : (ushort)ResultCode.NotActable;
    }

    /// <summary>
    /// <c>TM_CS_SWAP_EQUIP</c> (223), <c>onSwapEquip</c>: the main weapon set and the spare one change places. A spare
    /// item that comes to a main slot meets the wear requirements; one that fails is left unworn in the bag, exactly as
    /// the official server puts everything off and then puts on what it can (its 287 carries wear position -1). No
    /// result on success: the 287 of every moved item, the stats and the 202 to whoever sees the character.
    /// </summary>
    public async Task SwapAsync(GameClient client)
    {
        const ushort swapRequestId = (ushort)GamePackets.TM_CS_SWAP_EQUIP;
        var info = client.ConnectionInfo;
        if (info.CharacterHandle == 0)
        {
            return;
        }

        if (info.CharacterHp <= 0)
        {
            client.SendResult(swapRequestId, (ushort)ResultCode.NotActable, 0);
            return;
        }

        await info.EquipmentLock.WaitAsync();
        try
        {
            // The four main slots empty first, then each spare piece is judged against the ones already in place.
            var placed = new Dictionary<ItemWearType, ItemEntity>();
            var skills = Combat.DualWield.Levels(info.LearnedSkills);
            var swap = await _characterService.SwapEquipAsync(info.CharacterName, item =>
            {
                var main = MainOf(item.WearInfo);
                return IsInState(item) && !Creatures.SummonWearRules.IsCardForm(item.Flag)
                       && _wearCatalog.TryGetWearFields(item.ItemResourceId, out var fields) && IsWearAllowed(fields, info)
                       && StaysAt(fields, main, placed, skills) && placed.TryAdd(main, item);
            });
            if (swap is not { } result)
            {
                client.SendResult(swapRequestId, (ushort)ResultCode.NotActable, 0);
                return;
            }

            if (result.Moved.Count == 0)
            {
                return;
            }

            foreach (var item in result.Moved)
            {
                SendItemWear(client, info.CharacterHandle, item);
            }

            SendStatInfo(client, info, info.CharacterHandle, result.Character);
            PublishWear(client, result.Character);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not swap the equipment of {clientTag}", client.ClientTag);
            client.SendResult(swapRequestId, (ushort)ResultCode.DBError, 0);
        }
        finally
        {
            info.EquipmentLock.Release();
        }
    }

    /// <summary>The slot an item goes to and the ones it empties, or the refusal.</summary>
    private readonly record struct Placement(ushort Code, ItemWearType Slot, IReadOnlyList<ItemWearType> Cleared)
    {
        public static Placement Refused(ResultCode code) => new((ushort)code, ItemWearType.None, Array.Empty<ItemWearType>());
    }

    private readonly record struct EquipStep(ushort Code, CharacterEntity Character)
    {
        public bool Succeeded => Code == (ushort)ResultCode.Success;
    }

    private void SendStatInfo(GameClient client, ConnectionInfo info, uint handle, CharacterEntity character)
    {
        var beltInUse = info.BeltItemIds.Any(id => id != 0);
        var beforeSkills = Belt.BeltRules.ActiveAddedSkills(info);
        _statService.Seed(info, character);
        var afterSkills = Belt.BeltRules.ActiveAddedSkills(info);
        // StructPlayer::putoffItem on WEAR_BELT: the cards went with the belt, and the client empties its slots.
        if (beltInUse && info.BeltItemIds.All(id => id == 0))
        {
            client.Connection.Send(GameCharacterPackets.BuildBeltSlotInfo(info.BeltItemIds));
        }

        if (beforeSkills.Count > 0)
        {
            var removedAuras = beforeSkills
                .Where(entry => Belt.BeltRules.EffectiveSkillLevel(info, entry.SkillId) == 0)
                .Select(entry => entry.SkillId)
                .ToArray();
            if (removedAuras.Length > 0)
            {
                _casts?.TurnOffAurasOf(client, removedAuras);
            }
        }

        var addedDelta = Belt.BeltRules.DiffAddedSkills(beforeSkills, afterSkills);
        if (addedDelta.Count > 0)
        {
            client.Connection.Send(GameCharacterPackets.BuildAddedSkillList(handle, addedDelta));
        }

        // The session's view once seeded: buffs, title, weapon range and a GM /speed included.
        var result = _statService.Compute(info);
        client.Connection.Send(GameStatPackets.BuildStatInfo(handle, result.Total, StatInfoType.Total));
        client.Connection.Send(GameStatPackets.BuildStatInfo(handle, result.ByItem, StatInfoType.ByItem));
        client.SendVitalProperty(GameStatPackets.BuildProperty(handle, "max_hp", (int)result.Total.MaxHp));
        client.SendVitalProperty(GameStatPackets.BuildProperty(handle, "max_mp", (int)result.Total.MaxMp));
        // onModifyStatAndAttribute: a necklace changes the lak the character can carry.
        client.Connection.Send(GameStatPackets.BuildProperty(handle, "max_chaos", CombatRewards.ChaosCapacity(result.Total.MaxChaos)));
    }

    public void PublishWear(GameClient client, CharacterEntity character)
    {
        var info = client.ConnectionInfo;
        var frame = GameCharacterPackets.BuildWearInfo(info.CharacterHandle, character);
        info.WearFrame = frame;
        _visibility.SendToObservers(client, frame, includeSelf: true);
    }

    private static void SendItemWear(GameClient client, uint targetHandle, ItemEntity item)
    {
        client.Connection.Send(GameCharacterPackets.BuildItemWearInfo((uint)item.Id, (short)item.WearInfo, targetHandle,
            (int)item.Enhance, (byte)item.ElementalEffectType));
    }
}
