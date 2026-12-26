using System;
using System.Collections.Generic;
using System.Linq;
using System.Linq.Expressions;
using System.Threading.Tasks;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Packets.Game;

namespace Navislamia.Game.Services;

/// <summary>The bag: items that come, go, stack, move and change hands.</summary>
public partial class CharacterService
{
    public Task<ItemEntity[]> ArrangeInventoryAsync(string characterName, IItemSortCatalog catalog)
    {
        return PlaceItemsAsync(characterName, items =>
        {
            var keys = Array.ConvertAll(items, item => ItemOrderKey.Of(item, catalog));
            InventoryArrange.Apply(items, keys);
            return true;
        });
    }

    /// <summary>
    /// Changes the places of the bag only: one untracked read, and one statement for all the items that moved. The whole bag
    /// is returned and sent, like the official <c>SendItemList</c>: the client may have numbered some items by itself since
    /// the last time. Null, and nothing written, when <paramref name="change"/> refuses.
    /// </summary>
    private Task<ItemEntity[]> PlaceItemsAsync(string characterName, Func<ItemEntity[], bool> change)
    {
        return RunExclusiveAsync(characterName, async repository =>
        {
            var items = await repository.GetCarriedItemsAsync(characterName);
            var places = items.ToDictionary(item => item.Id, item => item.Idx);
            if (!change(items))
            {
                return null;
            }

            await repository.SetPlacesAsync(items.Where(item => places[item.Id] != item.Idx).ToArray());
            return items;
        });
    }

    public Task<IReadOnlyList<(uint Handle, long Count)>> EraseItemsAsync(string characterName,
        IReadOnlyList<GameActionPackets.EraseItemRequest> requests)
    {
        return RunInventoryAsync<IReadOnlyList<(uint Handle, long Count)>>(characterName, async repository =>
        {
            var erased = new List<(uint Handle, long Count)>(requests.Count);
            var character = await repository.GetCharacterWithItemsAsync(characterName,
                _ => Among(requests.Select(request => (long)request.ItemHandle)));
            if (character?.Items is null)
            {
                return erased;
            }

            foreach (var request in requests)
            {
                var item = FindByHandle(character.Items, request.ItemHandle);
                if (item is null || request.Count <= 0 || !_rights.IsLoose(item))
                {
                    continue;
                }

                erased.Add((request.ItemHandle, RemoveAmount(repository, character, item, request.Count)));
            }

            if (erased.Count == 0)
            {
                return erased;
            }

            await repository.SaveChangesAsync();
            return erased;
        });
    }

    public Task<ExpiredItems> RemoveExpiredItemsAsync(string characterName)
    {
        return RunInventoryAsync(characterName, async repository =>
        {
            var now = DateTime.UtcNow;
            var character = await repository.GetCharacterByNameWithItemsAsync(characterName);
            var removed = character?.Items?.Where(item => ItemPeriod.IsExpired(item, now)).ToArray() ?? Array.Empty<ItemEntity>();
            var faded = character?.Items?.Where(item => !ItemPeriod.IsExpired(item, now) && item.ElementalEffectExpireTime <= now
                && item.ElementalEffectType != ElementalType.None).ToArray() ?? Array.Empty<ItemEntity>();
            if (removed.Length + faded.Length == 0)
            {
                return new ExpiredItems(character, removed, faded);
            }

            foreach (var item in removed)
            {
                character.Items.Remove(item);
                repository.DeleteItem(item);
            }

            foreach (var item in faded)
            {
                item.ElementalEffectType = ElementalType.None;
                item.ElementalEffectExpireTime = null;
                item.ElementalEffectAttackPoint = 0;
                item.ElementalEffectMagicPoint = 0;
            }

            await repository.SaveChangesAsync();
            return new ExpiredItems(character, removed, faded);
        });
    }

    public Task SaveItemClocksAsync(string characterName, bool leaving)
    {
        return RunExclusiveAsync(characterName, async repository =>
        {
            var now = DateTime.UtcNow;
            var character = await repository.GetCharacterWithItemsAsync(characterName, _ => item => item.RemainingTime > 0);
            var changed = false;
            foreach (var item in character?.Items ?? Array.Empty<ItemEntity>())
            {
                changed |= leaving ? ItemPeriod.Pause(item, now) : ItemPeriod.Mark(item, now);
            }

            if (changed) await repository.SaveChangesAsync();
        });
    }

    public Task<long?> ConsumeItemAsync(string characterName, uint itemHandle, long count)
    {
        return RunInventoryAsync<long?>(characterName, async repository =>
        {
            var character = await repository.GetCharacterWithItemsAsync(characterName, _ => item => item.Id == (long)itemHandle);
            var item = FindByHandle(character?.Items, itemHandle);
            // Less than asked is a refusal: the caller judged a pile that another request has reduced since.
            if (item is null || count <= 0 || item.Amount < count)
            {
                return null;
            }

            RemoveAmount(repository, character, item, count);
            await repository.SaveChangesAsync();
            return character.Items.Contains(item) ? item.Amount : 0;
        });
    }

    public Task<ItemRemoval> RemoveItemAsync(string characterName, uint itemHandle,
        Func<ItemEntity, long> resolveCount)
    {
        return RunInventoryAsync(characterName, async repository =>
        {
            var character = await repository.GetCharacterWithItemsAsync(characterName, _ => entry => entry.Id == (long)itemHandle);
            var item = FindByHandle(character?.Items, itemHandle);
            if (item is null)
            {
                return new ItemRemoval(null, 0);
            }

            var count = resolveCount(item);
            if (count <= 0)
            {
                return new ItemRemoval(item, 0);
            }

            var held = item.Amount;
            var removed = RemoveAmount(repository, character, item, count);
            await repository.SaveChangesAsync();
            return new ItemRemoval(item, removed, held - removed);
        });
    }

    public Task<ItemDealResult> DealAsync(string characterName, ItemDeal deal)
    {
        return RunInventoryAsync(characterName, async repository =>
        {
            var born = deal.Given.Select(grant => Born(grant.Code, grant.Count, grant.Sockets, ItemBirth.FromResource)).ToList();
            var codes = born.Select(item => item.ItemResourceId).Distinct().ToArray();
            var handle = (long)deal.TakenHandle;
            // The item taken, and only the items those given could join.
            var character = await repository.GetCharacterWithItemsAsync(characterName,
                _ => item => item.Id == handle || codes.Contains(item.ItemResourceId));
            if (character is null) return ItemDealResult.Refused;

            character.Items ??= new List<ItemEntity>();
            ItemRemoval taken = default;
            if (handle != 0)
            {
                var item = FindByHandle(character.Items, deal.TakenHandle);
                var count = item is null ? 0 : deal.TakenCount(item);
                if (count <= 0 || count > item.Amount) return ItemDealResult.Refused with { Taken = new ItemRemoval(item, 0) };
                var held = item.Amount;
                taken = new ItemRemoval(item, RemoveAmount(repository, character, item, count), held - count);
            }

            var next = born.Count == 0 ? 0 : await NextIndexAsync(repository, character);
            var given = new List<ItemEntity>();
            foreach (var added in born)
            {
                var row = ItemPiles.Join(character.Items, added, _itemUse);
                if (row is null)
                {
                    row = added;
                    row.Idx = next++;
                    character.Items.Add(row);
                }

                if (!given.Contains(row)) given.Add(row);
            }

            Pay(character, deal.Purse);
            await repository.SaveChangesAsync();
            return new ItemDealResult(true, taken, given);
        });
    }

    /// <summary>The balances of the session, in the save of what they paid for.</summary>
    private static void Pay(CharacterEntity character, Func<Purse> read)
    {
        if (read is null) return;
        var purse = read();
        character.Gold = purse.Gold;
        if (purse.HuntaholicPoint is { } points) character.HuntaholicPoint = points;
        if (purse.ImmoralPoint is { } immorality) character.ImmoralPoint = MoralityRules.Normalize(immorality);
    }

    /// <summary>
    /// Takes up to <paramref name="count"/> units off a stack and returns how many were taken. A stack
    /// that runs out is deleted through the repository: removing it from <c>character.Items</c> alone
    /// would only orphan the row, since <c>ItemEntity.CharacterId</c> is nullable. The save closes the gap it leaves
    /// (<c>TelecasterContext.SaveChangesAsync</c>).
    /// </summary>
    private static long RemoveAmount(ICharacterRepository repository, CharacterEntity character, ItemEntity item,
        long count)
    {
        var removed = Math.Min(count, item.Amount);
        if (removed >= item.Amount)
        {
            character.Items.Remove(item);
            repository.DeleteItem(item);
        }
        else
        {
            item.Amount -= removed;
        }

        return removed;
    }

    /// <summary>Some of the items, whoever wears them.</summary>
    private static Expression<Func<ItemEntity, bool>> Among(IEnumerable<long> itemIds)
    {
        var ids = itemIds.ToArray();
        return item => ids.Contains(item.Id);
    }

    /// <summary>
    /// What an equipment operation reads: everything worn, by the character and its creatures, the cards on the belt,
    /// whose wear the stats follow, and the item at hand.
    /// </summary>
    private static Expression<Func<ItemEntity, bool>> Gear(CharacterEntity owner, uint itemHandle = 0)
    {
        var others = (owner.BeltItemIds ?? Array.Empty<long>()).Append(itemHandle).Where(id => id != 0).ToArray();
        return item => item.WearInfo != ItemWearType.None || others.Contains(item.Id);
    }

    /// <summary>The place after the last item of a bag that may be loaded in part.</summary>
    private static async Task<int> NextIndexAsync(ICharacterRepository repository, CharacterEntity character)
    {
        var last = await repository.GetLastItemIndexAsync(character.Id);
        return character.Items.Select(item => item.Idx).Append(last).Append(InventoryArrange.FirstIndex - 1).Max() + 1;
    }

    public Task<ItemEntity> AddItemAsync(string characterName, int itemResourceId, long count) =>
        AddItemAsync(characterName, itemResourceId, count, null, ItemBirth.FromResource);

    public Task<ItemEntity> AddItemAsync(string characterName, int itemResourceId, long count, long[] sockets) =>
        AddItemAsync(characterName, itemResourceId, count, sockets, ItemBirth.FromResource);

    public Task<ItemEntity> AddItemAsync(string characterName, int itemResourceId, long count, long[] sockets, uint enhance) =>
        AddItemAsync(characterName, itemResourceId, count, sockets, (int)enhance);

    public Task<ItemEntity> AddCopyAsync(string characterName, ItemEntity source, long count) =>
        PushAsync(characterName, () => ItemBirth.Copy(source, count));

    public Task<ItemEntity> AddItemUntilAsync(string characterName, int itemResourceId, DateTime expiresAt) =>
        PushAsync(characterName, () => BornUntil(itemResourceId, expiresAt));

    private ItemEntity BornUntil(int itemResourceId, DateTime expiresAt)
    {
        var added = new ItemEntity { ItemResourceId = itemResourceId, Amount = 1, WearInfo = ItemWearType.None, SocketItemIds = new long[4] };
        ItemBirth.Apply(added, _itemTemplates);
        added.RemainingTime = 0;
        added.ExpiresAt = expiresAt;
        return added;
    }

    public Task<(ItemEntity Item, uint[] Removed)> KeepOneUntilAsync(string characterName, int itemResourceId, DateTime expiresAt) =>
        RunInventoryAsync<(ItemEntity, uint[])>(characterName, async repository =>
        {
            var character = await repository.GetCharacterWithItemsAsync(characterName, _ => item => item.ItemResourceId == itemResourceId);
            if (character is null) return (null, Array.Empty<uint>());
            var held = (character.Items ??= new List<ItemEntity>()).OrderBy(item => item.Idx).ToArray();
            foreach (var extra in held.Skip(1)) repository.DeleteItem(extra);
            var kept = held.FirstOrDefault();
            if (kept is null)
            {
                kept = BornUntil(itemResourceId, expiresAt);
                kept.Idx = await NextIndexAsync(repository, character);
                character.Items.Add(kept);
            }

            (kept.Amount, kept.RemainingTime, kept.ExpiresAt) = (1, 0, expiresAt);
            await repository.SaveChangesAsync();
            return (kept, held.Skip(1).Select(item => (uint)item.Id).ToArray());
        });

    public Task<ItemEntity> AddEventItemAsync(string characterName, int itemResourceId, long count) =>
        PushAsync(characterName, () =>
        {
            var added = new ItemEntity
            {
                ItemResourceId = itemResourceId, Amount = Math.Max(1, count), WearInfo = ItemWearType.None, SocketItemIds = new long[4]
            };
            ItemBirth.Apply(added, _itemTemplates);
            added.Flag = (ItemFlag)((added.Flag == ItemFlag.None ? 0 : (int)added.Flag) | 1 << (int)ItemFlag.Event);
            return added;
        });

    private Task<ItemEntity> AddItemAsync(string characterName, int itemResourceId, long count, long[] sockets, int enhance) =>
        PushAsync(characterName, () => Born(itemResourceId, count, sockets, enhance));

    private ItemEntity Born(int itemResourceId, long count, long[] sockets, int enhance)
    {
        var added = new ItemEntity
        {
            ItemResourceId = itemResourceId,
            Amount = Math.Max(1, count),
            WearInfo = ItemWearType.None,
            SocketItemIds = new long[4]
        };
        ItemBirth.Apply(added, _itemTemplates, enhance: enhance);
        if (sockets is not null)
        {
            Array.Copy(sockets, added.SocketItemIds, Math.Min(sockets.Length, added.SocketItemIds.Length));
        }

        return added;
    }

    /// <summary>An item enters the bag: it joins its pile, or takes the last place (<c>StructInventory::Push</c>).</summary>
    private Task<ItemEntity> PushAsync(string characterName, Func<ItemEntity> make) =>
        RunInventoryAsync(characterName, async repository =>
        {
            var added = make();
            // Only the items it could join.
            var character = await repository.GetCharacterWithItemsAsync(characterName,
                _ => item => item.ItemResourceId == added.ItemResourceId);
            if (character is null)
            {
                return null;
            }

            character.Items ??= new List<ItemEntity>();
            if (ItemPiles.Join(character.Items, added, _itemUse) is { } pile)
            {
                await repository.SaveChangesAsync();
                return pile;
            }

            added.Idx = await NextIndexAsync(repository, character);
            character.Items.Add(added);
            await repository.SaveChangesAsync();
            return added;
        });

    public Task<ItemTransferResult> TransferItemsAsync(ItemTransfer transfer)
    {
        return RunPairInventoryAsync(transfer.GiverName, transfer.ReceiverName, async () =>
        {
            using var repository = _repositories.Create();
            var giver = await repository.GetCharacterWithItemsAsync(transfer.GiverName, _ => Named(transfer.Lines));
            var receiver = await repository.GetCharacterWithItemsAsync(transfer.ReceiverName, _ => LikeThoseOf(giver, transfer.Lines));
            if (giver?.Items is null || receiver is null)
            {
                return ItemTransferResult.Failed(ItemTransferOutcome.CharacterMissing);
            }

            // Every line is judged before anything changes: a trade applies whole or not at all.
            var outcome = JudgeLines(giver.Items, transfer.Lines, transfer.MayLeave, out var asked);
            if (outcome != ItemTransferOutcome.Success)
            {
                return ItemTransferResult.Failed(outcome);
            }

            receiver.Items ??= new List<ItemEntity>();
            var moved = MoveLines(repository, giver, receiver, asked, await NextIndexAsync(repository, receiver));

            giver.Gold = transfer.GiverGold;
            receiver.Gold = transfer.ReceiverGold;
            await repository.SaveChangesAsync();
            return new ItemTransferResult(ItemTransferOutcome.Success, moved);
        });
    }

    public Task<ItemExchangeResult> ExchangeItemsAsync(ItemExchange exchange)
    {
        return RunPairInventoryAsync(exchange.FirstName, exchange.SecondName, async () =>
        {
            using var repository = _repositories.Create();
            var first = await repository.GetCharacterWithItemsAsync(exchange.FirstName, _ => Named(exchange.FirstGives));
            var second = await repository.GetCharacterWithItemsAsync(exchange.SecondName, _ => Named(exchange.SecondGives));
            if (first is null || second is null)
            {
                return ItemExchangeResult.Failed(ItemTransferOutcome.CharacterMissing);
            }

            // The piles each side holds of what it receives join the items already loaded.
            await repository.GetCharacterWithItemsAsync(exchange.FirstName, _ => LikeThoseOf(second, exchange.SecondGives));
            await repository.GetCharacterWithItemsAsync(exchange.SecondName, _ => LikeThoseOf(first, exchange.FirstGives));

            first.Items ??= new List<ItemEntity>();
            second.Items ??= new List<ItemEntity>();

            // Both directions are judged before either moves: the trade applies whole or not at all.
            var firstOutcome = JudgeLines(first.Items, exchange.FirstGives, exchange.FirstMayGive, out var firstAsked);
            if (firstOutcome != ItemTransferOutcome.Success)
            {
                return ItemExchangeResult.Failed(firstOutcome);
            }

            var secondOutcome = JudgeLines(second.Items, exchange.SecondGives, exchange.SecondMayGive, out var secondAsked);
            if (secondOutcome != ItemTransferOutcome.Success)
            {
                return ItemExchangeResult.Failed(secondOutcome);
            }

            var nextOfFirst = await NextIndexAsync(repository, first);
            var firstGave = MoveLines(repository, first, second, firstAsked, await NextIndexAsync(repository, second));
            var secondGave = MoveLines(repository, second, first, secondAsked, nextOfFirst);

            first.Gold = exchange.FirstGold;
            second.Gold = exchange.SecondGold;
            await repository.SaveChangesAsync();
            return new ItemExchangeResult(ItemTransferOutcome.Success, firstGave, secondGave);
        });
    }

    private static Expression<Func<ItemEntity, bool>> Named(IReadOnlyList<ItemTransferLine> lines) =>
        Among(lines.Select(line => (long)line.ItemHandle));

    /// <summary>The items that something <paramref name="giver"/> gives could join, by their resource.</summary>
    private static Expression<Func<ItemEntity, bool>> LikeThoseOf(CharacterEntity giver, IReadOnlyList<ItemTransferLine> lines)
    {
        var handles = lines.Select(line => (long)line.ItemHandle).ToHashSet();
        var resources = (giver?.Items ?? Array.Empty<ItemEntity>()).Where(item => handles.Contains(item.Id))
            .Select(item => item.ItemResourceId).Distinct().ToArray();
        return item => resources.Contains(item.ItemResourceId);
    }

    /// <summary>The checks of <see cref="TransferItemsAsync"/> for one giver: in the bag, not worn, enough units.</summary>
    private static ItemTransferOutcome JudgeLines(ICollection<ItemEntity> items, IReadOnlyList<ItemTransferLine> lines,
        Func<ItemEntity, bool> mayLeave, out Dictionary<uint, long> asked)
    {
        asked = new Dictionary<uint, long>();
        foreach (var line in lines)
        {
            // Judged line by line: a negative one must not be netted off by another of the same item.
            if (line.Count <= 0)
            {
                return ItemTransferOutcome.NotEnough;
            }

            asked[line.ItemHandle] = asked.GetValueOrDefault(line.ItemHandle) + line.Count;
        }

        foreach (var (handle, count) in asked)
        {
            var item = FindByHandle(items, handle);
            if (item is null)
            {
                return ItemTransferOutcome.ItemMissing;
            }

            if (item.WearInfo != ItemWearType.None || mayLeave?.Invoke(item) == false)
            {
                return ItemTransferOutcome.Worn;
            }

            if (count <= 0 || count > item.Amount)
            {
                return ItemTransferOutcome.NotEnough;
            }
        }

        return ItemTransferOutcome.Success;
    }

    /// <summary>
    /// Moves judged lines from <paramref name="giver"/> to <paramref name="receiver"/>: a whole stack keeps
    /// its row, part of one becomes a new row with the same attributes, at the end of the receiver's bag — unless the
    /// receiver holds a pile it joins (<see cref="ItemPiles"/>), which is then what they received.
    /// </summary>
    private List<ItemTransferred> MoveLines(ICharacterRepository repository, CharacterEntity giver,
        CharacterEntity receiver, Dictionary<uint, long> asked, int nextIndex)
    {
        var moved = new List<ItemTransferred>(asked.Count);

        foreach (var (handle, count) in asked)
        {
            var item = FindByHandle(giver.Items, handle);
            var remaining = item.Amount - count;
            ItemEntity received;
            if (remaining == 0)
            {
                giver.Items.Remove(item);
                received = ItemPiles.Join(receiver.Items, item, _itemUse);
                if (received is not null)
                {
                    repository.DeleteItem(item);
                }
                else
                {
                    item.CharacterId = receiver.Id;
                    item.Idx = nextIndex++;
                    receiver.Items.Add(item);
                    received = item;
                }
            }
            else
            {
                item.Amount = remaining;
                var part = SplitOff(item, count, nextIndex);
                received = ItemPiles.Join(receiver.Items, part, _itemUse);
                if (received is null)
                {
                    nextIndex++;
                    receiver.Items.Add(part);
                    received = part;
                }
            }

            moved.Add(new ItemTransferred(handle, remaining, received));
        }

        return moved;
    }

    /// <summary>
    /// A new stack of <paramref name="count"/> units carrying every attribute of <paramref name="source"/>:
    /// part of a stack changes hands with the enhance, level, sockets and effects it had.
    /// </summary>
    private static ItemEntity SplitOff(ItemEntity source, long count, int index)
    {
        var copy = ItemBirth.Copy(source, count);
        copy.Idx = index;
        return copy;
    }

    public Task<ItemEntity[]> SwapItemPositionsAsync(string characterName, uint itemHandle1, uint itemHandle2)
    {
        return PlaceItemsAsync(characterName, items =>
        {
            var first = FindByHandle(items, itemHandle1);
            var second = FindByHandle(items, itemHandle2);
            if (first is null || second is null || ReferenceEquals(first, second))
            {
                return false;
            }

            InventoryArrange.EnsureContiguousIndices(items);
            (first.Idx, second.Idx) = (second.Idx, first.Idx);
            return true;
        });
    }

    public Task<IReadOnlyList<long>> RemoveItemsMatchingAsync(string characterName, Func<ItemEntity, bool> predicate)
    {
        if (string.IsNullOrEmpty(characterName) || predicate is null)
        {
            return Task.FromResult<IReadOnlyList<long>>(Array.Empty<long>());
        }

        return RunInventoryAsync<IReadOnlyList<long>>(characterName, async repository =>
        {
            var character = await repository.GetCharacterByNameWithItemsAsync(characterName);
            if (character?.Items is null)
            {
                return Array.Empty<long>();
            }

            var matching = character.Items.Where(predicate).ToList();
            if (matching.Count == 0)
            {
                return Array.Empty<long>();
            }

            var removed = new List<long>(matching.Count);
            foreach (var item in matching)
            {
                removed.Add(item.Id);
                character.Items.Remove(item);
                repository.DeleteItem(item);
            }

            await repository.SaveChangesAsync();
            return removed;
        });
    }
}
