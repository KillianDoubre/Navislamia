using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Threading.Tasks;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.Services;

namespace Navislamia.Game.DataAccess.Repositories.Interfaces;

/// <summary>
/// One unit of work on the character tables. Obtained from <see cref="ICharacterRepositoryFactory"/> for
/// a single operation and disposed with it: entities it returns are detached afterwards, so they are
/// read, never mutated to be saved later.
/// </summary>
public interface ICharacterRepository : IDisposable
{
    /// <summary>The characters of an account; <paramref name="withWornItems"/> puts in <c>Items</c> what each wears, never its bag.</summary>
    Task<IEnumerable<CharacterEntity>> GetCharactersByAccountNameAsync(string accountName, bool withWornItems = false);

    /// <summary>
    /// The one character world entry needs, with its items and skills, provided it belongs to the
    /// account. World entry used to load every character of the account with all of their items to keep
    /// one of them.
    /// </summary>
    Task<CharacterEntity> GetAccountCharacterWithItemsAsync(string accountName, string characterName);

    Task<CharacterEntity> CreateCharacterAsync(CharacterEntity character);

    /// <summary>The character row alone, without any collection.</summary>
    Task<CharacterEntity> GetCharacterByNameAsync(string characterName);

    /// <summary><c>Characters.Permission</c> of each of these characters.</summary>
    Task<IReadOnlyDictionary<string, int>> GetPermissionsAsync(IReadOnlyCollection<string> names);

    Task<List<AuctionListingEntity>> GetNamedAuctionsAsync(long characterId);

    /// <summary>The character with its learned skills, the collection a skill write must see.</summary>
    Task<CharacterEntity> GetCharacterByNameWithSkillsAsync(string characterName);

    /// <summary>The character with its whole bag, tracked, without its skills.</summary>
    Task<CharacterEntity> GetCharacterByNameWithItemsAsync(string characterName);

    /// <summary>
    /// The character with some of its items only, tracked: what an operation on a few items needs. The bag it shows is
    /// <strong>partial</strong>: neither its count nor its last index can be read from it (<see cref="GetLastItemIndexAsync"/>).
    /// Asked again in the same unit of work, the new items join the ones already loaded.
    /// </summary>
    Task<CharacterEntity> GetCharacterWithItemsAsync(string characterName,
        Func<CharacterEntity, Expression<Func<ItemEntity, bool>>> which);

    /// <summary>One item of the character by its handle, untracked, null when it is not theirs.</summary>
    Task<ItemEntity> GetItemAsync(string characterName, uint itemHandle);

    /// <summary>What the character and its creatures wear, untracked.</summary>
    Task<ItemEntity[]> GetWornItemsAsync(string characterName);

    /// <summary>The whole bag, but only the columns that are read again after each change.</summary>
    Task<BagItem[]> GetBagAsync(string characterName);

    /// <summary>The place of the last item of the bag, 0 when it is empty.</summary>
    Task<int> GetLastItemIndexAsync(long characterId);

    /// <summary>Writes the places of items read untracked, in one statement whatever their number.</summary>
    Task SetPlacesAsync(IReadOnlyCollection<ItemEntity> moved);

    /// <summary>What the character carries, in one query and untracked: to read, never to change.</summary>
    Task<ItemEntity[]> GetCarriedItemsAsync(string characterName);

    /// <summary>The character's items of these resources alone.</summary>
    Task<List<ItemEntity>> GetItemsOfResourcesAsync(long characterId, IReadOnlyCollection<int> resourceIds);

    Task<bool> CharacterExistsAsync(string characterName);

    Task<int> CharacterCountAsync(int accountId);

    void Delete(CharacterEntity entity);

    void DeleteItem(ItemEntity item);

    /// <summary>
    /// The character's carried quests, ordered by code so one state always yields the same 600 frame.
    /// Read no-tracking: it is projected into a packet, never mutated here.
    /// </summary>
    Task<List<CharacterQuestEntity>> GetQuestsAsync(string characterName);

    /// <summary>One carried quest, tracked, so <see cref="DeleteQuest"/> can remove it.</summary>
    Task<CharacterQuestEntity> GetQuestAsync(string characterName, int code);

    void DeleteQuest(CharacterQuestEntity quest);

    /// <summary>The pet row of a cage item, tracked so a rename can be saved; null when none exists yet.</summary>
    Task<PetEntity> GetPetByItemAsync(long itemId);

    void AddPet(PetEntity pet);

    /// <summary>The summon rows of a character, tracked.</summary>
    Task<List<SummonEntity>> GetSummonsAsync(long characterId);

    void AddSummon(SummonEntity summon);

    void DeleteSummons(IEnumerable<SummonEntity> summons) { }

    /// <summary>The summon rows bound to these card items, whoever owns them, tracked.</summary>
    Task<List<SummonEntity>> GetSummonsOfCardsAsync(IReadOnlyCollection<long> cardItemIds);

    /// <summary>The skills of every summon of a character, tracked.</summary>
    Task<List<SummonSkillEntity>> GetSummonSkillsAsync(long characterId);

    void AddSummonSkill(SummonSkillEntity skill);

    void DeleteSummonSkills(IEnumerable<SummonSkillEntity> skills);

    /// <summary>
    /// The skills of the summon bound to a card item, whoever holds the card (a bag, an auction, an offline player),
    /// read no-tracking: null when no item with stock has that id, empty when the card holds no summon.
    /// </summary>
    Task<List<SummonSkillEntity>> GetCardSkillsAsync(long cardItemId);

    /// <summary>
    /// Avoid using SaveChanges directly from context as it applies modifications directly to the database.
    /// Finish all required operations for a step then call this method
    /// </summary>
    Task SaveChangesAsync();

    /// <summary>
    /// Several saves kept or lost together, for the row that needs the id the database gave to another. A lost
    /// connection plays <paramref name="work"/> again from an empty context: it reads whatever it changes.
    /// </summary>
    Task<T> TransactAsync<T>(Func<Task<T>> work);
}

public interface ICharacterRepositoryFactory
{
    /// <summary>A new unit of work with its own context. The caller disposes it.</summary>
    ICharacterRepository Create();
}
