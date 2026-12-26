using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.Network.Packets;

namespace Navislamia.Game.Services;

/// <summary>What a character and its summons wear, and the belt.</summary>
public partial class CharacterService
{
    public Task<ItemEntity> UnequipItemAsync(string characterName, ItemWearType position)
    {
        return RunInventoryAsync(characterName, async repository =>
        {
            var character = await repository.GetCharacterWithItemsAsync(characterName, owner => Gear(owner));
            var item = character?.Items?.FirstOrDefault(entry => ItemWearRules.IsWornByPlayerAt(entry, position));
            if (item is null)
            {
                return null;
            }

            item.WearInfo = ItemWearType.None;
            EmptyBelt(character, position);
            await repository.SaveChangesAsync();
            return item;
        });
    }

    /// <summary>The main slots and their spare twins (<c>WEAR_SPARE_*</c> = main + 24).</summary>
    private static readonly (ItemWearType Main, ItemWearType Spare)[] SwapPairs =
    {
        (ItemWearType.Weapon, ItemWearType.SpareWeapon), (ItemWearType.Shield, ItemWearType.SpareShield),
        (ItemWearType.DecoWeapon, ItemWearType.SpareDecoWeapon), (ItemWearType.DecoShield, ItemWearType.SpareDecoShield)
    };

    public Task<(CharacterEntity Character, IReadOnlyList<ItemEntity> Moved)?> SwapEquipAsync(string characterName,
        Func<ItemEntity, bool> mayWearMain)
    {
        return RunInventoryAsync<(CharacterEntity, IReadOnlyList<ItemEntity>)?>(characterName, async repository =>
        {
            var character = await repository.GetCharacterWithItemsAsync(characterName, owner => Gear(owner));
            if (character?.Items is null)
            {
                return null;
            }

            var moves = new List<(ItemEntity Item, ItemWearType To)>();
            foreach (var (main, spare) in SwapPairs)
            {
                var worn = character.Items.FirstOrDefault(item => ItemWearRules.IsWornByPlayerAt(item, main));
                var kept = character.Items.FirstOrDefault(item => ItemWearRules.IsWornByPlayerAt(item, spare));
                if (worn is not null)
                {
                    moves.Add((worn, spare));
                }

                if (kept is not null)
                {
                    // onSwapEquip puts everything off first, then Puton(main, spare item): a spare item that fails the
                    // requirements is refused by TranslateWearPosition and simply stays unworn in the bag
                    // (GameMessage.cpp:881-925, StructCreature::Puton). Decision of 2026-12-15: the official
                    // behaviour, not the former all-or-nothing refusal.
                    moves.Add((kept, mayWearMain(kept) ? main : ItemWearType.None));
                }
            }

            if (moves.Count == 0)
            {
                return (character, Array.Empty<ItemEntity>());
            }

            foreach (var (item, to) in moves)
            {
                item.WearInfo = to;
            }

            await repository.SaveChangesAsync();
            return (character, moves.Select(move => move.Item).ToList());
        });
    }

    public Task<SummonEquipResult> EquipSummonItemAsync(string characterName, uint itemHandle, long summonId,
        Func<ItemEntity, IReadOnlyList<ItemEntity>, int?> chooseSlot)
    {
        return RunInventoryAsync(characterName, async repository =>
        {
            var character = await repository.GetCharacterWithItemsAsync(characterName, owner => Gear(owner, itemHandle));
            var item = FindByHandle(character?.Items, itemHandle);
            if (item is null)
            {
                return new SummonEquipResult(ResultCode.AccessDenied, null, null);
            }

            if (item.WearInfo != ItemWearType.None || item.EquippedBySummonId is not null)
            {
                return new SummonEquipResult(ResultCode.NotActable, null, null);
            }

            var worn = character.Items.Where(entry => Creatures.SummonWearRules.IsWornBy(entry, summonId)).ToList();
            if (chooseSlot(item, worn) is not { } slot)
            {
                return new SummonEquipResult(ResultCode.NotActable, null, null);
            }

            var displaced = worn.FirstOrDefault(entry => (int)entry.WearInfo == slot);
            if (displaced is not null)
            {
                displaced.WearInfo = ItemWearType.None;
                displaced.EquippedBySummonId = null;
            }

            item.WearInfo = (ItemWearType)slot;
            item.EquippedBySummonId = (int)summonId;
            await repository.SaveChangesAsync();
            return new SummonEquipResult(ResultCode.Success, item, displaced);
        });
    }

    public Task<ItemEntity> UnequipSummonItemAsync(string characterName, long summonId, int slot)
    {
        return RunInventoryAsync(characterName, async repository =>
        {
            var character = await repository.GetCharacterWithItemsAsync(characterName, owner => Gear(owner));
            var item = character?.Items?.FirstOrDefault(entry =>
                Creatures.SummonWearRules.IsWornBy(entry, summonId) && (int)entry.WearInfo == slot);
            if (item is null)
            {
                return null;
            }

            item.WearInfo = ItemWearType.None;
            item.EquippedBySummonId = null;
            await repository.SaveChangesAsync();
            return item;
        });
    }

    public async Task<IReadOnlyList<ItemEntity>> GetSummonEquipmentAsync(string characterName)
    {
        return (await GetWornItemsAsync(characterName)).Where(item => item.EquippedBySummonId is not null).ToList();
    }

    public Task UnwearItemsAsync(string characterName, IReadOnlyCollection<long> itemIds)
    {
        if (itemIds.Count == 0)
        {
            return Task.CompletedTask;
        }

        return RunInventoryAsync<bool>(characterName, async repository =>
        {
            var character = await repository.GetCharacterWithItemsAsync(characterName, _ => Among(itemIds));
            var changed = false;
            foreach (var item in character?.Items ?? Enumerable.Empty<ItemEntity>())
            {
                if (itemIds.Contains(item.Id) && (item.WearInfo != ItemWearType.None || item.EquippedBySummonId is not null))
                {
                    item.WearInfo = ItemWearType.None;
                    item.EquippedBySummonId = null;
                    changed = true;
                }
            }

            if (changed)
            {
                await repository.SaveChangesAsync();
            }

            return changed;
        });
    }

    public Task<EquipItemResult> EquipItemAsync(string characterName, uint itemHandle, ItemWearType position) =>
        EquipItemAsync(characterName, itemHandle, position, Array.Empty<ItemWearType>());

    public Task<EquipItemResult> EquipItemAsync(string characterName, uint itemHandle, ItemWearType position,
        IReadOnlyCollection<ItemWearType> cleared)
    {
        return RunInventoryAsync(characterName, async repository =>
        {
            var character = await repository.GetCharacterWithItemsAsync(characterName, owner => Gear(owner, itemHandle));
            var item = FindByHandle(character?.Items, itemHandle);
            if (item is null)
            {
                return new EquipItemResult(EquipItemOutcome.NotFound, null, null, null);
            }

            if (item.WearInfo != ItemWearType.None)
            {
                return new EquipItemResult(EquipItemOutcome.AlreadyWorn, character, null, null);
            }

            var displaced = character.Items.FirstOrDefault(entry => ItemWearRules.IsWornByPlayerAt(entry, position));
            var takenOff = character.Items.Where(entry => ItemWearRules.IsWornByPlayer(entry)
                && (entry.WearInfo == position || cleared.Contains(entry.WearInfo))).ToList();
            foreach (var worn in takenOff)
            {
                EmptyBelt(character, worn.WearInfo);
                worn.WearInfo = ItemWearType.None;
            }

            item.WearInfo = position;
            await repository.SaveChangesAsync();
            return new EquipItemResult(EquipItemOutcome.Success, character, item, displaced) { TakenOff = takenOff };
        });
    }

    public Task<CharacterEntity> UpdateBeltAsync(string characterName, Func<CharacterEntity, long[]> decide)
    {
        return RunExclusiveAsync<CharacterEntity>(characterName, async repository =>
        {
            var character = await repository.GetCharacterByNameWithItemsAsync(characterName);
            if (character is null || decide(character) is not { } belt)
            {
                return null;
            }

            character.BeltItemIds = belt;
            await repository.SaveChangesAsync();
            return character;
        });
    }

    /// <summary><c>StructPlayer::putoffItem</c> on <c>WEAR_BELT</c>: the cards leave with the belt that held them.</summary>
    private static void EmptyBelt(CharacterEntity character, ItemWearType position)
    {
        if (position == ItemWearType.Belt && character.BeltItemIds?.Any(id => id != 0) == true)
        {
            character.BeltItemIds = new long[Belt.BeltRules.Slots];
        }
    }
}
