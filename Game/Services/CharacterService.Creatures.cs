using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories.Interfaces;

namespace Navislamia.Game.Services;

/// <summary>The creatures of a character, their cards and their skills.</summary>
public partial class CharacterService
{
    public Task<CreatureState> GetCreatureStateAsync(string characterName, IReadOnlyCollection<int> cardIds)
    {
        if (string.IsNullOrEmpty(characterName) || cardIds is null)
        {
            return Task.FromResult<CreatureState>(null);
        }

        return RunExclusiveAsync(characterName, repository => ReadCreatureStateAsync(repository, characterName, cardIds));
    }

    private static async Task<CreatureState> ReadCreatureStateAsync(ICharacterRepository repository,
        string characterName, IReadOnlyCollection<int> cardIds)
    {
        // Read after every change of the bag: its cards alone, not the whole bag and the skills.
        var character = await repository.GetCharacterByNameAsync(characterName);
        if (character is null)
        {
            return null;
        }

        var held = await repository.GetItemsOfResourcesAsync(character.Id, cardIds);

        // StructPlayer::onAdd -> AddSummon -> DB_UpdateSummon: the summon row follows its card. A card that came by a
        // trade, a booth or the storage still names its former owner, which hid its creature from the new one.
        var moved = held.Count == 0 ? new List<SummonEntity>()
            : (await repository.GetSummonsOfCardsAsync(held.Select(item => item.Id).ToList()))
                .Where(s => s.CharacterId != character.Id).ToList();
        foreach (var summon in moved)
        {
            summon.CharacterId = character.Id;
            summon.AccountId = character.AccountId;
        }

        if (moved.Count > 0)
        {
            await repository.SaveChangesAsync();
        }

        // Without a card nor a formed creature there is nothing to match a summon with.
        var summons = held.Count == 0 && character.SummonSlotItemIds?.Any(id => id != 0) != true
            ? new List<SummonEntity>() : await repository.GetSummonsAsync(character.Id);
        var byCard = summons.GroupBy(s => s.CardItemId).ToDictionary(g => g.Key, g => g.First());
        var cards = held
            .Select(item => new CreatureCardRecord(item, byCard.GetValueOrDefault(item.Id)))
            .ToList();
        // The six columns hold summon sids, like the official character row (DB_Login: GetSummon(bindSummon[i]));
        // the session and the 303 speak card handles, so each sid is turned back into its card here.
        var cardOfSummon = summons.ToDictionary(s => s.Id, s => s.CardItemId);
        var slots = new long[Creatures.CreatureRules.MaxSlots];
        if (character.SummonSlotItemIds is { } saved)
        {
            for (var i = 0; i < Math.Min(saved.Length, slots.Length); i++)
            {
                slots[i] = cardOfSummon.GetValueOrDefault(saved[i]);
            }
        }

        return new CreatureState(cards, slots, character.MainSummonId)
        {
            SubSummonId = character.SubSummonId,
            RemainSummonTime = character.RemainSummonTime
        };
    }

    public Task<bool> SaveSubSummonAsync(string characterName, long? subSummonId, int remainTicks)
    {
        return RunExclusiveAsync(characterName, async repository =>
        {
            var character = await repository.GetCharacterByNameAsync(characterName);
            if (character is null)
            {
                return false;
            }

            character.SubSummonId = subSummonId;
            character.RemainSummonTime = subSummonId is null ? 0 : remainTicks;
            await repository.SaveChangesAsync();
            return true;
        });
    }

    public Task<TamingCommit> CommitTamingAsync(string characterName, long cardItemId, bool success, int summonCode,
        string summonName, int hp, int mp)
    {
        return RunInventoryAsync<TamingCommit>(characterName, repository => repository.TransactAsync<TamingCommit>(async () =>
        {
            var character = await repository.GetCharacterByNameWithItemsAsync(characterName);
            var card = character?.Items?.FirstOrDefault(item => item.Id == cardItemId);
            if (card is null || card.Amount <= 0)
            {
                return null;
            }

            // ProcTame: a Mirror of Taming Card in the bag is broken by the draw whatever its outcome (test, untradable,
            // tradable, in that order), and protects the card from a failure.
            ItemEntity mirror = null;
            foreach (var code in Creatures.CreatureRules.MirrorOfTamingCards)
            {
                mirror = character.Items.FirstOrDefault(item => item.ItemResourceId == code && item.Amount >= 1
                                                                 && item.WearInfo == ItemWearType.None);
                if (mirror is not null)
                {
                    break;
                }
            }

            long? mirrorId = null;
            long mirrorRemaining = 0;
            if (mirror is not null)
            {
                mirrorId = mirror.Id;
                mirrorRemaining = Consume(mirror);
            }

            // EraseItem(pItem, 1): one card of the stack, the empty one the taming marked — unless a mirror kept it.
            long remaining = card.Amount;
            if (success || mirror is null)
            {
                remaining = Consume(card);
            }

            if (!success)
            {
                await repository.SaveChangesAsync();
                return new TamingCommit(cardItemId, remaining, null, null) { MirrorItemId = mirrorId, MirrorRemaining = mirrorRemaining };
            }

            long Consume(ItemEntity item)
            {
                if (item.Amount > 1)
                {
                    item.Amount--;
                    return item.Amount;
                }

                character.Items.Remove(item);
                repository.DeleteItem(item);
                return 0;
            }

            // AllocItem(0, code, 1, BY_TAMING) with ITEM_FLAG_SUMMON: a bound card no longer stacks.
            var bound = new ItemEntity
            {
                ItemResourceId = card.ItemResourceId,
                Amount = 1,
                WearInfo = ItemWearType.None,
                Flag = Creatures.CreatureRules.WithSummonFlag(ItemFlag.None),
                // ProcTame: pItem->SetSummonCode( nSummonCode ) — the card names its creature (offset 71).
                AppearanceCode = summonCode,
                GenerateBySource = ItemGenerateSource.Taming,
                Idx = character.Items.Count == 0
                    ? InventoryArrange.FirstIndex
                    : character.Items.Max(item => item.Idx) + 1
            };
            ItemBirth.Apply(bound, _itemTemplates);
            bound.Flag = Creatures.CreatureRules.WithSummonFlag(bound.Flag);
            character.Items.Add(bound);
            await repository.SaveChangesAsync();

            var summon = NewSummon(character, bound.Id, summonCode, summonName, hp, mp);
            repository.AddSummon(summon);
            await repository.SaveChangesAsync();
            if (Creatures.CreatureRules.SyncCardSockets(bound, summon.Id, summon.Lv, summon.PreviousLevel))
            {
                await repository.SaveChangesAsync();
            }

            return new TamingCommit(cardItemId, remaining, bound, summon) { MirrorItemId = mirrorId, MirrorRemaining = mirrorRemaining };
        }));
    }

    public Task<SummonEntity> CreateSummonAsync(string characterName, long cardItemId, int summonCode,
        string summonName, int hp, int mp)
    {
        return RunExclusiveAsync<SummonEntity>(characterName, repository => repository.TransactAsync<SummonEntity>(async () =>
        {
            var character = await repository.GetCharacterWithItemsAsync(characterName, _ => item => item.Id == cardItemId);
            var card = character?.Items?.FirstOrDefault(item => item.Id == cardItemId);
            if (card is null || !Creatures.CreatureRules.IsBound(card.Flag))
            {
                return null;
            }

            var existing = (await repository.GetSummonsAsync(character.Id)).FirstOrDefault(s => s.CardItemId == cardItemId);
            if (existing is not null)
            {
                return existing;
            }

            var summon = NewSummon(character, cardItemId, summonCode, summonName, hp, mp);
            repository.AddSummon(summon);
            card.AppearanceCode = summonCode;
            await repository.SaveChangesAsync();
            if (Creatures.CreatureRules.SyncCardSockets(card, summon.Id, summon.Lv, summon.PreviousLevel))
            {
                await repository.SaveChangesAsync();
            }

            return summon;
        }));
    }

    public Task<ItemEntity> SetCardSummonCodeAsync(string characterName, long cardItemId, int summonCode)
    {
        return RunExclusiveAsync<ItemEntity>(characterName, async repository =>
        {
            var character = await repository.GetCharacterWithItemsAsync(characterName, _ => item => item.Id == cardItemId);
            var card = character?.Items?.FirstOrDefault(item => item.Id == cardItemId);
            if (card is null || !Creatures.CreatureRules.IsBound(card.Flag))
            {
                return null;
            }

            var changed = false;
            if (card.AppearanceCode != summonCode)
            {
                card.AppearanceCode = summonCode;
                changed = true;
            }

            var summon = (await repository.GetSummonsAsync(character.Id)).FirstOrDefault(s => s.CardItemId == cardItemId);
            if (summon is not null && Creatures.CreatureRules.SyncCardSockets(card, summon.Id, summon.Lv, summon.PreviousLevel))
            {
                changed = true;
            }

            if (changed)
            {
                await repository.SaveChangesAsync();
            }

            return card;
        });
    }

    public Task<bool> SaveCreatureFormationAsync(string characterName, long[] slots, long? mainSummonId)
    {
        return RunExclusiveAsync(characterName, async repository =>
        {
            var character = await repository.GetCharacterByNameAsync(characterName);
            if (character is null)
            {
                return false;
            }

            var summonOfCard = (await repository.GetSummonsAsync(character.Id))
                .GroupBy(s => s.CardItemId).ToDictionary(g => g.Key, g => g.First().Id);
            character.SummonSlotItemIds = slots.Select(card => summonOfCard.GetValueOrDefault(card)).ToArray();
            character.MainSummonId = mainSummonId;
            await repository.SaveChangesAsync();
            return true;
        });
    }

    public Task<bool> SaveSummonProgressAsync(string characterName, IReadOnlyList<SummonProgress> summons)
    {
        if (summons is null || summons.Count == 0)
        {
            return Task.FromResult(true);
        }

        return RunExclusiveAsync(characterName, async repository =>
        {
            // The cards alone, for their sockets: a save every few minutes must not read the whole bag.
            var character = await repository.GetCharacterWithItemsAsync(characterName,
                _ => Among(summons.Select(summon => summon.CardItemId)));
            if (character is null)
            {
                return false;
            }

            var rows = (await repository.GetSummonsAsync(character.Id)).ToDictionary(s => s.Id);
            var itemsById = (character.Items ?? new List<ItemEntity>()).ToDictionary(i => i.Id);
            foreach (var progress in summons)
            {
                if (!rows.TryGetValue(progress.SummonId, out var row))
                {
                    continue;
                }

                row.SummonResourceId = progress.SummonResourceId;
                row.Lv = progress.Level;
                row.Jlv = progress.Level;
                row.Exp = progress.Exp;
                row.Jp = progress.Jp;
                row.MaxLevel = progress.MaxLevel;
                row.Hp = progress.Hp;
                row.Mp = progress.Mp;
                row.Sp = progress.Sp;
                row.LastDecreasedExp = progress.LastDecreasedExp;
                row.PreviousSummonResourceIds = (long[])progress.PreviousSummonResourceIds.Clone();
                row.PreviousLevel = (int[])progress.PreviousLevels.Clone();
                // Names are written by RenameSummonAsync. A delayed progress snapshot must never undo a rename.
                if (itemsById.TryGetValue(row.CardItemId, out var cardItem))
                {
                    Creatures.CreatureRules.SyncCardSockets(cardItem, row.Id, row.Lv, row.PreviousLevel);
                }
            }

            await repository.SaveChangesAsync();
            return true;
        });
    }

    public async Task<IReadOnlyList<SummonSkillRecord>> GetSummonSkillsAsync(string characterName)
    {
        if (string.IsNullOrEmpty(characterName))
        {
            return Array.Empty<SummonSkillRecord>();
        }

        using var repository = _repositories.Create();
        var character = await repository.GetCharacterByNameAsync(characterName);
        if (character is null)
        {
            return Array.Empty<SummonSkillRecord>();
        }

        return (await repository.GetSummonSkillsAsync(character.Id))
            .Select(skill => new SummonSkillRecord(skill.SummonId, skill.SkillId, skill.Level)).ToList();
    }

    public async Task<KeyValuePair<int, byte>[]> GetCardSkillsAsync(uint itemHandle)
    {
        using var repository = _repositories.Create();
        var skills = await repository.GetCardSkillsAsync(itemHandle);
        return skills?.Select(skill => new KeyValuePair<int, byte>(skill.SkillId, skill.Level)).ToArray();
    }

    public Task<bool> SaveSummonSkillAsync(string characterName, long summonId, int skillId, byte level, int remainingJp)
    {
        return RunExclusiveAsync(characterName, async repository =>
        {
            var character = await repository.GetCharacterByNameAsync(characterName);
            if (character is null)
            {
                return false;
            }

            var summon = (await repository.GetSummonsAsync(character.Id)).FirstOrDefault(s => s.Id == summonId);
            if (summon is null)
            {
                return false;
            }

            var row = (await repository.GetSummonSkillsAsync(character.Id))
                .FirstOrDefault(s => s.SummonId == summonId && s.SkillId == skillId);
            if (row is null)
            {
                repository.AddSummonSkill(new SummonSkillEntity { SummonId = summonId, SkillId = skillId, Level = level });
            }
            else
            {
                row.Level = level;
            }

            summon.Jp = remainingJp;
            await repository.SaveChangesAsync();
            return true;
        });
    }

    public Task<bool> ResetSummonSkillsAsync(string characterName, long summonId, int restoredJp)
    {
        return RunExclusiveAsync(characterName, async repository =>
        {
            var character = await repository.GetCharacterByNameAsync(characterName);
            if (character is null)
            {
                return false;
            }

            var summon = (await repository.GetSummonsAsync(character.Id)).FirstOrDefault(s => s.Id == summonId);
            if (summon is null)
            {
                return false;
            }

            var skills = (await repository.GetSummonSkillsAsync(character.Id))
                .Where(s => s.SummonId == summonId)
                .ToList();
            if (skills.Count > 0)
            {
                repository.DeleteSummonSkills(skills);
            }

            summon.Jp = restoredJp;
            await repository.SaveChangesAsync();
            return true;
        });
    }

    /// <summary><c>AllocNewSummon</c>: level 1, the drawn name, the card linked (<c>DB_InsertSummon</c>).</summary>
    private static SummonEntity NewSummon(CharacterEntity character, long cardItemId, int summonCode, string name,
        int hp, int mp) => new()
    {
        AccountId = character.AccountId,
        CharacterId = character.Id,
        SummonResourceId = summonCode,
        CardItemId = cardItemId,
        Name = Creatures.CreatureRules.TrimName(name),
        Sp = 1000,
        Lv = 1,
        Jlv = 1,
        MaxLevel = 1,
        Hp = hp,
        Mp = mp,
        PreviousLevel = new int[2],
        PreviousSummonResourceIds = new long[2]
    };
}
