using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.Network.Packets;

namespace Navislamia.Game.Services;

/// <summary>What wears out and what repairs it.</summary>
public partial class CharacterService
{
    public Task<IReadOnlyList<ItemEntity>> ConsumeEtherealAsync(string characterName, IReadOnlyCollection<long> itemIds,
        Func<ItemEntity, int> amount) =>
        RunInventoryAsync<IReadOnlyList<ItemEntity>>(characterName, async repository =>
        {
            var character = await repository.GetCharacterWithItemsAsync(characterName, _ => Among(itemIds));
            var changed = new List<ItemEntity>();
            foreach (var item in character?.Items ?? Array.Empty<ItemEntity>())
            {
                var loss = amount(item);
                if (loss <= 0 || item.EtherealDurability <= 0) continue;
                item.EtherealDurability = Math.Max(0, item.EtherealDurability - loss);
                changed.Add(item);
            }
            if (changed.Count > 0) await repository.SaveChangesAsync();
            return changed;
        });

    public Task<EtherealTransferResult> TransmitEtherealAsync(string characterName, uint itemHandle) =>
        TransmitEtherealAsync(characterName, ResultCode.NotActable, 1m,
            items => FindByHandle(items, itemHandle) is { } item && EtherealTransfer.IsReachable(item) ? new[] { item } : null);

    public Task<EtherealTransferResult> TransmitEtherealToEquipmentAsync(string characterName, float rate,
        IReadOnlyCollection<long> belt) =>
        TransmitEtherealAsync(characterName, ResultCode.Success, (decimal)rate,
            items => EtherealTransfer.Equipment(items, belt, _itemTemplates).ToArray());

    /// <summary>
    /// The stone and the durability are both judged on the rows just read, so requests sent together cannot spend the
    /// same points twice. <paramref name="pick"/> answers null for an item that is not the character's.
    /// </summary>
    private Task<EtherealTransferResult> TransmitEtherealAsync(string characterName, ResultCode nothingMoved, decimal rate,
        Func<ICollection<ItemEntity>, ItemEntity[]> pick) =>
        RunInventoryAsync(characterName, async repository =>
        {
            var character = await repository.GetCharacterByNameWithItemsAsync(characterName);
            if (character?.Items is null || pick(character.Items) is not { } picked)
            {
                return EtherealTransferResult.Refused(ResultCode.NotExist);
            }

            var moved = new List<(ItemEntity Item, int Points)>();
            foreach (var item in picked)
            {
                var points = EtherealTransfer.Points(item.EtherealDurability,
                    EtherealWearRules.MaxDurability(item, _itemTemplates), character.EtherealStoneDurability, rate);
                if (points == 0) continue;
                EtherealTransfer.Move(character, item, points);
                moved.Add((item, points));
            }

            if (moved.Count == 0) return EtherealTransferResult.Refused(nothingMoved);
            await repository.SaveChangesAsync();
            return new EtherealTransferResult(ResultCode.Success, moved, character.EtherealStoneDurability);
        });

    private const uint CardWornMask = 1u << (int)ItemFlag.SummonDurability;

    public Task<IReadOnlyList<ItemEntity>> WearOnSummonDeathAsync(string characterName, long cardId, long summonId, bool byMonster) =>
        RunInventoryAsync<IReadOnlyList<ItemEntity>>(characterName, async repository =>
        {
            var character = await repository.GetCharacterWithItemsAsync(characterName,
                _ => item => item.Id == cardId || item.EquippedBySummonId == summonId);
            var changed = new List<ItemEntity>();
            foreach (var item in character?.Items ?? Array.Empty<ItemEntity>())
            {
                if (item.EtherealDurability <= 0) continue;
                var max = EtherealWearRules.MaxDurability(item, _itemTemplates);
                if (item.Id == cardId && max > 0)
                {
                    item.EtherealDurability--;
                    item.Flag = WithFlag(item.Flag, CardWornMask, true);
                }
                else if (byMonster && summonId != 0 && item.EquippedBySummonId == summonId && max >= 10)
                {
                    item.EtherealDurability = Math.Max(0, item.EtherealDurability - max / 10);
                }
                else
                {
                    continue;
                }

                changed.Add(item);
            }

            if (changed.Count > 0) await repository.SaveChangesAsync();
            return changed;
        });

    public Task<ItemEntity> RestoreCardDurabilityAsync(string characterName, long cardId) =>
        RunInventoryAsync(characterName, async repository =>
        {
            var character = await repository.GetCharacterWithItemsAsync(characterName, _ => item => item.Id == cardId);
            var card = character?.Items?.FirstOrDefault(item => item.Id == cardId);
            if (card is null || card.Flag == ItemFlag.None || (unchecked((uint)card.Flag) & CardWornMask) == 0) return null;
            card.EtherealDurability = Math.Min(EtherealWearRules.MaxDurability(card, _itemTemplates), card.EtherealDurability + 1);
            card.Flag = WithFlag(card.Flag, CardWornMask, false);
            await repository.SaveChangesAsync();
            return card;
        });

    private static ItemFlag WithFlag(ItemFlag flag, uint mask, bool on)
    {
        var bits = flag == ItemFlag.None ? 0u : unchecked((uint)flag);
        return (ItemFlag)unchecked((int)(on ? bits | mask : bits & ~mask));
    }

    public Task<IReadOnlyList<(ItemEntity Item, int Before)>> ConsumeEnduranceAsync(string characterName,
        IReadOnlyCollection<long> itemIds, Func<ItemEntity, int> amount) =>
        RunInventoryAsync<IReadOnlyList<(ItemEntity, int)>>(characterName, async repository =>
        {
            var character = await repository.GetCharacterWithItemsAsync(characterName, _ => Among(itemIds));
            var changed = new List<(ItemEntity, int)>();
            foreach (var item in character?.Items ?? Array.Empty<ItemEntity>())
            {
                var loss = amount(item);
                if (loss <= 0 || item.Endurance <= 0 || !SoulstoneEndurance.HasStone(item)) continue;
                changed.Add((item, item.Endurance));
                item.Endurance = Math.Max(0, item.Endurance - loss);
            }
            if (changed.Count > 0) await repository.SaveChangesAsync();
            return changed;
        });

    public Task<SoulstoneRepairPlan> RepairSoulstonesAsync(string characterName, IReadOnlyCollection<uint> handles,
        Func<int> lak, Func<int, bool> pay, Action<int> refund) =>
        RunInventoryAsync(characterName, async repository =>
        {
            var character = await repository.GetCharacterByNameWithItemsAsync(characterName);
            var plan = SoulstoneEndurance.Plan(handles, character?.Items?.ToArray() ?? Array.Empty<ItemEntity>(), lak(), _itemTemplates);
            if (plan.Code != ResultCode.Success) return plan;
            if (!pay(plan.Lak)) return SoulstoneRepairPlan.Refused(ResultCode.NotEnoughMoney);
            foreach (var (item, points) in plan.Items)
            {
                item.Endurance = Math.Min(SoulstoneEndurance.Max(item, _itemTemplates),
                    item.Endurance + points * SoulstoneEndurance.Point);
            }

            try { await repository.SaveChangesAsync(); }
            catch { refund(plan.Lak); throw; }
            return plan;
        });
}
