using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;

namespace Navislamia.Game.Services;

/// <summary>What crafting consumes and makes, in one save.</summary>
public partial class CharacterService
{
    public Task<SoulstoneCraftResult> SocketSoulstonesAsync(string characterName, uint craftItemHandle,
        IReadOnlyList<SoulstoneSlotAssignment> assignments, Func<Purse> purse)
    {
        return RunInventoryAsync(characterName, async repository =>
        {
            var character = await repository.GetCharacterByNameWithItemsAsync(characterName);
            var item = FindByHandle(character?.Items, craftItemHandle);
            if (item is null)
            {
                return new SoulstoneCraftResult(SoulstoneCraftOutcome.ItemNotFound, null, craftItemHandle, null);
            }

            var stones = new List<ItemEntity>(assignments.Count);
            var asked = new Dictionary<uint, long>();
            foreach (var assignment in assignments)
            {
                // The same pile may be named in several slots: each takes its own unit.
                var units = asked[assignment.StoneHandle] = asked.GetValueOrDefault(assignment.StoneHandle) + 1;
                var stone = FindByHandle(character.Items, assignment.StoneHandle);
                if (stone is null || stone == item || stone.Amount < units || stone.ItemResourceId != assignment.StoneCode
                    || !_rights.IsLoose(stone))
                {
                    return new SoulstoneCraftResult(SoulstoneCraftOutcome.StoneNotFound, item,
                        assignment.StoneHandle, null);
                }

                stones.Add(stone);
            }

            // The column always carries four chassis (ItemEntity.SocketItemIds is capped at four); an item whose
            // array is shorter - the migration writes a single zero - is padded rather than written out of bounds.
            var sockets = new long[SoulstoneSocketCount];
            if (item.SocketItemIds is not null)
            {
                Array.Copy(item.SocketItemIds, sockets, Math.Min(SoulstoneSocketCount, item.SocketItemIds.Length));
            }

            for (var index = 0; index < assignments.Count; index++)
            {
                sockets[assignments[index].Slot] = assignments[index].StoneCode;
            }

            // SetCurrentEndurance: what the item had left plus what the new stones bring, at most its new maximum. A stone
            // never wears on its own, so it brings what its resource says.
            var endurance = (SoulstoneEndurance.HasStone(item) ? Math.Max(0, item.Endurance) : 0L)
                + stones.Sum(stone => (long)SoulstoneEndurance.Of(stone.ItemResourceId, _itemTemplates));
            item.SocketItemIds = sockets;
            item.Endurance = (int)Math.Min(endurance, SoulstoneEndurance.Max(item, _itemTemplates));

            var consumed = new List<(uint Handle, long Remaining)>(stones.Count);
            for (var index = 0; index < assignments.Count; index++)
            {
                var stone = stones[index];
                RemoveAmount(repository, character, stone, 1);
                consumed.Add((assignments[index].StoneHandle, character.Items.Contains(stone) ? stone.Amount : 0));
            }

            Pay(character, purse);
            await repository.SaveChangesAsync();

            return new SoulstoneCraftResult(SoulstoneCraftOutcome.Success, item, 0, consumed);
        });
    }

    public Task<(ItemEntity Item, long Remaining)?> ConsumeFirstAsync(string characterName,
        Func<ItemEntity, bool> match)
    {
        return RunInventoryAsync<(ItemEntity Item, long Remaining)?>(characterName, async repository =>
        {
            var character = await repository.GetCharacterByNameWithItemsAsync(characterName);
            var item = character?.Items?
                .Where(entry => entry.WearInfo == ItemWearType.None && entry.Amount > 0 && match(entry))
                .OrderBy(entry => entry.Idx)
                .FirstOrDefault();
            if (item is null)
            {
                return null;
            }

            RemoveAmount(repository, character, item, 1);
            await repository.SaveChangesAsync();
            return (item, character.Items.Contains(item) ? item.Amount : 0);
        });
    }

    public Task<CraftCommitResult> ApplyCraftAsync(string characterName, IReadOnlyList<CraftConsumption> consumed,
        CraftTargetChange? change) => ApplyCraftAsync(characterName, consumed, change, null, null, 0);

    public Task<CraftCommitResult> ApplyMixAsync(string characterName, CraftPlan plan) =>
        ApplyCraftAsync(characterName, plan.Consumed, plan.Change, plan.Created, plan.Mutations,
            plan.EtherealStoneDelta);

    private Task<CraftCommitResult> ApplyCraftAsync(string characterName, IReadOnlyList<CraftConsumption> consumed,
        CraftTargetChange? change, IReadOnlyList<CraftCreation> created, IReadOnlyList<CraftItemMutation> mutations,
        long etherealStoneDelta)
    {
        return RunInventoryAsync<CraftCommitResult>(characterName, async repository =>
        {
            var character = await repository.GetCharacterByNameWithItemsAsync(characterName);
            if (character?.Items is null)
            {
                return new CraftCommitFailure(CraftCommitOutcome.CharacterMissing);
            }

            // Everything is judged before anything changes: a craft applies whole or not at all.
            var asked = new Dictionary<uint, long>();
            foreach (var line in consumed)
            {
                var total = asked.GetValueOrDefault(line.ItemHandle);
                if (line.Count <= 0 || line.Count > long.MaxValue - total)
                {
                    return new CraftCommitFailure(CraftCommitOutcome.ItemMissing);
                }

                if (line.ExpectedMaterial is { } expected
                    && !MatchesCraftMaterial(FindByHandle(character.Items, line.ItemHandle), expected))
                {
                    return new CraftCommitFailure(CraftCommitOutcome.TargetChanged);
                }

                asked[line.ItemHandle] = total + line.Count;
            }

            foreach (var (handle, count) in asked)
            {
                var stack = FindByHandle(character.Items, handle);
                if (stack is null || count <= 0 || count > stack.Amount)
                {
                    return new CraftCommitFailure(CraftCommitOutcome.ItemMissing);
                }
            }

            ItemEntity target = null;
            if (change is { } planned)
            {
                target = FindByHandle(character.Items, planned.Handle);
                if (target is null || target.Amount < planned.MinimumAmount
                    || (!planned.SplitOne && planned.ExpectedMaterial is null && asked.ContainsKey(planned.Handle))
                    || (planned.SplitOne && !asked.ContainsKey(planned.Handle)))
                {
                    return new CraftCommitFailure(CraftCommitOutcome.ItemMissing);
                }

                if (target.Enhance != planned.ExpectedEnhance || (int)target.Flag != planned.ExpectedFlag
                    || (planned.ExpectedMaterial is { } expected && !MatchesCraftMaterial(target, expected)))
                {
                    return new CraftCommitFailure(CraftCommitOutcome.TargetChanged);
                }
            }

            foreach (var mutation in mutations ?? Array.Empty<CraftItemMutation>())
            {
                var item = FindByHandle(character.Items, mutation.Handle);
                if (item is null)
                {
                    return new CraftCommitFailure(CraftCommitOutcome.ItemMissing);
                }

                if (mutation.Expected is { } expected && !MatchesCraftMaterial(item, expected))
                {
                    return new CraftCommitFailure(CraftCommitOutcome.TargetChanged);
                }
            }

            // Copy before consuming: the same stack can supply both cards and disappear entirely.
            var replacement = change is { SplitOne: true, Destroy: false }
                ? CopyCraftCard(target, character) : null;
            var copies = new List<(ItemEntity Copy, CraftCreation Creation)>();
            foreach (var creation in created ?? Array.Empty<CraftCreation>())
            {
                if (creation.CopyOf != 0 && FindByHandle(character.Items, creation.CopyOf) is { } source)
                {
                    copies.Add((CopyCraftCard(source, character), creation));
                }
            }
            var remaining = new List<(uint Handle, long Remaining)>(asked.Count);
            foreach (var (handle, count) in asked)
            {
                var stack = FindByHandle(character.Items, handle);
                var before = stack.Amount;
                remaining.Add((handle, before - RemoveAmount(repository, character, stack, count)));
            }

            if (change is { } applied)
            {
                if (applied.SplitOne)
                {
                    target = replacement;
                    if (target is not null)
                    {
                        target.Enhance = (uint)applied.NewEnhance;
                        target.Flag = (ItemFlag)applied.NewFlag;
                        character.Items.Add(target);
                    }
                }
                else if (applied.Destroy)
                {
                    character.Items.Remove(target);
                    repository.DeleteItem(target);
                    target = null;
                }
                else
                {
                    target.Enhance = (uint)applied.NewEnhance;
                    target.Flag = (ItemFlag)applied.NewFlag;
                }
            }

            var mutated = new List<ItemEntity>();
            foreach (var mutation in mutations ?? Array.Empty<CraftItemMutation>())
            {
                if (FindByHandle(character.Items, mutation.Handle) is { } item)
                {
                    mutation.Apply(item);
                    mutated.Add(item);
                }
            }

            // A made item joins the pile it can, else takes a new row of the bag (MixManager's PushItem), one entry of
            // Created either way; a copy keeps its source's fields.
            var made = new List<ItemEntity>();
            foreach (var (copy, creation) in copies)
            {
                copy.Amount = creation.Count;
                copy.Enhance = (uint)Math.Max(0, creation.Enhance);
                copy.Idx = character.Items.Max(entry => entry.Idx) + 1;
                character.Items.Add(copy);
                made.Add(copy);
            }

            foreach (var creation in (created ?? Array.Empty<CraftCreation>()).Where(entry => entry.CopyOf == 0))
            {
                var item = new ItemEntity
                {
                    Character = character,
                    CharacterId = character.Id,
                    ItemResourceId = creation.ItemCode,
                    Amount = creation.Count,
                    GenerateBySource = ItemGenerateSource.Mix,
                    WearInfo = ItemWearType.None,
                    Idx = character.Items.Count == 0
                        ? InventoryArrange.FirstIndex : character.Items.Max(entry => entry.Idx) + 1
                };
                ItemBirth.Apply(item, _itemTemplates, creation.Level, creation.Enhance);
                if (ItemPiles.Join(character.Items, item, _itemUse) is { } pile)
                {
                    made.Add(pile);
                    continue;
                }

                character.Items.Add(item);
                made.Add(item);
            }

            long? stone = null;
            if (etherealStoneDelta != 0)
            {
                stone = Math.Clamp(character.EtherealStoneDurability + etherealStoneDelta, 0, CraftingEngine.MaxEtherealStone);
                character.EtherealStoneDurability = (int)stone.Value;
            }

            var destroyedCardIds = remaining.Where(entry => entry.Remaining == 0).Select(entry => (long)entry.Handle).ToList();
            if (change is { SplitOne: false, Destroy: true } destroyedTarget)
            {
                destroyedCardIds.Add(destroyedTarget.Handle);
            }

            if (destroyedCardIds.Count > 0)
            {
                var orphanSummons = await repository.GetSummonsOfCardsAsync(destroyedCardIds);
                if (orphanSummons is { Count: > 0 })
                {
                    repository.DeleteSummons(orphanSummons);
                }
            }

            await repository.SaveChangesAsync();
            return new CraftCommitted(remaining, target)
            {
                Created = made,
                Mutated = mutated,
                EtherealStone = stone
            };
        });
    }

    private static bool MatchesCraftMaterial(ItemEntity item, MixMaterial expected) =>
        item is not null && item.ItemResourceId == expected.ItemCode && item.Level == expected.Level
        && item.Enhance == expected.Enhance && (int)item.Flag == expected.Flag
        && item.WearInfo == ItemWearType.None && item.EquippedBySummonId is null
        && item.StorageId is null && item.AuctionId is null;

    private static ItemEntity CopyCraftCard(ItemEntity source, CharacterEntity character)
    {
        var copy = SplitOff(source, 1, character.Items.Max(item => item.Idx) + 1);
        copy.Character = character;
        copy.CharacterId = character.Id;
        return copy;
    }
}
