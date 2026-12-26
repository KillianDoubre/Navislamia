using System;
using System.Linq;
using System.Threading.Tasks;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Packets;

namespace Navislamia.Game.Services;

/// <summary>The skill cards bound to a skill.</summary>
public partial class CharacterService
{
    public Task<SkillCardBindAttempt> BindSkillCardAsync(string characterName, uint itemHandle, uint targetHandle,
        IItemGroupCatalog itemGroups)
    {
        return RunInventoryAsync(characterName, async repository =>
        {
            // The same context: the skills and the items join the tracked character.
            if (_itemTemplates is not null) await repository.GetCharacterByNameWithSkillsAsync(characterName);
            var character = await repository.GetCharacterByNameWithItemsAsync(characterName);
            var item = FindByHandle(character?.Items, itemHandle);
            if (item is null)
            {
                return new SkillCardBindAttempt(SkillCardBindOutcome.NotFound, character, null);
            }

            if (!SkillCardBindRules.IsSelfTarget(targetHandle, (uint)character.Id))
            {
                return new SkillCardBindAttempt(SkillCardBindOutcome.NotActable, character, item);
            }

            ItemGroup? group = itemGroups.TryGetGroup(item.ItemResourceId, out var knownGroup) ? knownGroup : null;
            if (SkillCardBindRules.CheckBindable(group, item.WearInfo, item.SocketItemIds) != ResultCode.Success
                || !CanTakeSkillCard(character, item))
            {
                return new SkillCardBindAttempt(SkillCardBindOutcome.AccessDenied, character, item);
            }

            // One card of a pile is bound, the others go back to the bag as a loose pile.
            ItemEntity rest = null;
            if (item.Amount > 1)
            {
                rest = SplitOff(item, item.Amount - 1, character.Items.Max(entry => entry.Idx) + 1);
                rest.CharacterId = character.Id;
                item.Amount = 1;
                character.Items.Add(rest);
            }

            item.SocketItemIds = WriteBearerSocket(item.SocketItemIds, character.Id);
            await repository.SaveChangesAsync();
            return new SkillCardBindAttempt(SkillCardBindOutcome.Success, character, item) { Rest = rest };
        });
    }

    public Task<SkillCardBindResult> UnbindSkillCardAsync(string characterName, uint itemHandle,
        uint targetHandle, IItemGroupCatalog catalog)
    {
        // The judgement and the write share the character's gate: a bind handled in between could otherwise
        // put the card back on a bearer between the read and the socket write.
        return RunInventoryAsync(characterName, async repository =>
        {
            var character = await repository.GetCharacterByNameWithItemsAsync(characterName);
            var item = FindByHandle(character?.Items, itemHandle);
            var characterHandle = character is null ? 0u : (uint)character.Id;

            var verdict = SkillCardBindRules.CheckUnbindable(characterHandle, itemHandle, targetHandle, item,
                catalog);
            if (!verdict.Succeeded)
            {
                return verdict;
            }

            var joined = FreeSkillCard(repository, character, item);
            await repository.SaveChangesAsync();
            return verdict with { JoinedId = joined?.Id ?? 0, Amount = item.Amount };
        });
    }

    /// <summary>The skill is learned and no other card is bound to it.</summary>
    private bool CanTakeSkillCard(CharacterEntity character, ItemEntity card)
    {
        if (_itemTemplates is null) return true;
        var skillId = SkillOfCard(card);
        return skillId > 0 && character.Skills?.Any(skill => skill.SkillId == skillId && skill.Level > 0) == true
            && !character.Items.Any(other => SkillCardBindRules.IsBound(other) && SkillOfCard(other) == skillId);
    }

    private long SkillOfCard(ItemEntity item) =>
        _itemTemplates is not null && _itemTemplates.TryGetFields(item.ItemResourceId, out var fields)
        && fields.Group == ItemGroup.Skillcard ? fields.SkillId : 0;

    /// <summary>Unbinds a card and takes in the loose pile of the same card, whose row goes.</summary>
    private ItemEntity FreeSkillCard(ICharacterRepository repository, CharacterEntity character, ItemEntity card)
    {
        ClearBearerSocket(card);
        if (ItemPiles.FindJoinable(character.Items, card, _itemUse) is not { } pile) return null;
        card.Amount = checked(card.Amount + pile.Amount);
        character.Items.Remove(pile);
        repository.DeleteItem(pile);
        return pile;
    }
}
