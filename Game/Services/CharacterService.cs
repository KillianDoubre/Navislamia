using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories.Interfaces;


namespace Navislamia.Game.Services;

public partial class CharacterService : ICharacterService
{
    private readonly ILogger<CharacterService> _logger;
    private readonly ICharacterRepositoryFactory _repositories;
    private readonly IItemMatchCatalog _itemTemplates;
    private readonly IBannedWordsRepository _bannedWords;
    private readonly int _nameCodePage;
    private readonly IStarterItemsRepository _starterItemsRepository;
    private readonly CharacterGate _gate;
    private readonly Weight.IInventoryChangeFeed _inventoryFeed;

    /// <summary>
    /// An item carries four chassis at most and the frame names four handles
    /// (rzu <c>TS_CS_SOULSTONE_CRAFT.h</c>, NGemity <c>WorldSession.cpp:1520,1568</c>).
    /// </summary>
    private const int SoulstoneSocketCount = 4;

    /// <summary>The items' <c>FLAG_JOIN</c>; without it no pile ever joins another (<see cref="ItemPiles"/>).</summary>
    private readonly IItemUseCatalog _itemUse;
    private readonly ItemRights _rights;

    /// <summary>
    /// Each operation gets its own repository, hence its own context, and runs under the gate of the
    /// character it touches (<see cref="CharacterGate"/>): two players no longer wait on each other.
    /// </summary>
    public CharacterService(IStarterItemsRepository starterItemsRepository, ICharacterRepositoryFactory repositories,
        CharacterGate gate, ILogger<CharacterService> logger, Weight.IInventoryChangeFeed inventoryFeed = null,
        IItemMatchCatalog itemTemplates = null, IBannedWordsRepository bannedWords = null,
        Microsoft.Extensions.Options.IOptions<Navislamia.Configuration.Options.ServerOptions> server = null,
        IItemUseCatalog itemUse = null)
    {
        _itemUse = itemUse;
        _rights = new ItemRights(itemUse, itemTemplates);
        _itemTemplates = itemTemplates;
        _bannedWords = bannedWords;
        _nameCodePage = server?.Value?.NameCodePage ?? 1252;
        _inventoryFeed = inventoryFeed;
        _starterItemsRepository = starterItemsRepository;
        _repositories = repositories;
        _gate = gate;
        _logger = logger;
    }

    /// <summary>The character's script flags (<c>get_flag</c>), read without the gate.</summary>
    public async Task<IReadOnlyDictionary<string, string>> GetFlagsAsync(string characterName)
    {
        using var repository = _repositories.Create();
        var character = await repository.GetCharacterByNameAsync(characterName);
        return (character?.FlagList ?? Array.Empty<string>())
            .Where(flag => flag?.Contains(':') == true)
            .Select(flag => flag.Split(':', 2))
            .GroupBy(pair => pair[0], StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Last()[1], StringComparer.Ordinal);
    }

    public Task<IEnumerable<CharacterEntity>> GetCharactersByAccountNameAsync(string accountName, bool withWornItems = false)
    {
        return RunExclusiveAsync<IEnumerable<CharacterEntity>>(accountName, async repository =>
        {
            var characters = (await repository.GetCharactersByAccountNameAsync(accountName, withWornItems)).ToList();
            var changed = false;
            foreach (var character in characters)
            {
                changed |= CharacterDefaults.ApplyTraits(character);
            }

            if (changed)
            {
                await repository.SaveChangesAsync();
            }

            return characters;
        });
    }

    public Task<CharacterEntity> GetCharacterForWorldEntryAsync(string accountName, string characterName)
    {
        return RunExclusiveAsync(characterName, async repository =>
        {
            var character = await repository.GetAccountCharacterWithItemsAsync(accountName, characterName);
            // CharacterDefaults first, then DB_Login's card summon codes, before the inventory leaves.
            var changed = character is not null && CharacterDefaults.Apply(character);
            if (character?.Items is { Count: > 0 } items && items.Any(item => Creatures.CreatureRules.IsBound(item.Flag)))
            {
                changed |= Creatures.CreatureRules.SyncCardSummonCodes(items, await repository.GetSummonsAsync(character.Id));
            }

            foreach (var item in character?.Items ?? Array.Empty<ItemEntity>())
            {
                changed |= ItemPeriod.Resume(item, DateTime.UtcNow);
            }

            // The official bag never holds two piles of one joinable item; bags filled before items joined do.
            if (character is not null && ItemPiles.Merge(character.Items, _itemUse) is { Count: > 0 } joined)
            {
                foreach (var pile in joined) repository.DeleteItem(pile);
                changed = true;
                _logger.LogInformation("Gathered {count} piles in the bag of {character}", joined.Count, characterName);
            }

            if (changed)
            {
                await repository.SaveChangesAsync();
            }

            if (character is not null && !character.AutoUsed)
                character.AutoUsed = (await repository.GetCharactersByAccountNameAsync(accountName))
                    .Any(c => c.AutoUsed);
            return character;
        });
    }

    public Task<CharacterEntity> CreateCharacterAsync(CharacterEntity character, bool withStarterItems = false)
    {
        // The name is what every operation finds a character by: two players never share one, whatever its case.
        return _gate.RunPairAsync(character.CharacterName, character.CharacterName.ToLowerInvariant(), async () =>
        {
            using var repository = _repositories.Create();
            if (await repository.CharacterExistsAsync(character.CharacterName)) return null;
            CharacterDefaults.Apply(character);

            if (withStarterItems)
            {
                character.Items ??= new List<ItemEntity>();

                var starterItems = await _starterItemsRepository.GetStarterItemsByJobAsync((Race)character.Race);
                foreach (var starterItem in starterItems)
                {
                    var given = new ItemEntity
                    {
                        ItemResourceId = starterItem.ItemId,
                        Level = starterItem.Level,
                        Enhance = starterItem.Enhancement,
                        Amount = starterItem.Amount
                    };
                    ItemPeriod.Begin(given, _itemTemplates);
                    ItemPeriod.Begin(given, starterItem.ValidForSeconds, inGame: false);
                    character.Items.Add(given);
                }
            }

            foreach (var item in character.Items ?? Array.Empty<ItemEntity>()) EtherealWearRules.Initialize(item, _itemTemplates);
            var result = await repository.CreateCharacterAsync(character);
            await repository.SaveChangesAsync();

            return result;
        });
    }

    public Task<bool> SetAutoUsedAsync(string accountName, string characterName, bool value)
    {
        return RunExclusiveAsync("auto-account:" + accountName, async repository =>
        {
            var characters = (await repository.GetCharactersByAccountNameAsync(accountName)).ToArray();
            var target = characters.FirstOrDefault(c => c.CharacterName == characterName);
            if (target is null) return false;
            if (value) target.AutoUsed = true;
            else foreach (var character in characters) character.AutoUsed = false;
            await repository.SaveChangesAsync();
            return true;
        });
    }

    public Task<bool> CharacterExistsAsync(string characterName)
    {
        return ReadAsync(repository => repository.CharacterExistsAsync(characterName));
    }

    public Task<int> CharacterCountAsync(int accountId)
    {
        return ReadAsync(repository => repository.CharacterCountAsync(accountId));
    }

    public Task<CharacterEntity> GetCharacterByNameAsync(string characterName)
    {
        return ReadAsync(repository => repository.GetCharacterByNameAsync(characterName));
    }

    /// <summary>
    /// Deletes and persists in one step. The delete used to be staged on the shared context and saved by
    /// a separate, unawaited <c>SaveChanges</c> call racing it; a context per operation has nothing left
    /// to save later.
    /// </summary>
    public Task<long> DeleteCharacterByNameAsync(string characterName)
    {
        return RunExclusiveAsync(characterName, async repository =>
        {
            var entity = await repository.GetCharacterByNameAsync(characterName);
            if (entity is null)
            {
                _logger.LogWarning("Character Delete Failed! Character {name} not found!", characterName);
                return 0L;
            }

            repository.Delete(entity);
            await repository.SaveChangesAsync();
            return entity.Id;
        });
    }

    public Task<bool> UpdateClientInfoAsync(string characterName, string clientInfo)
    {
        return RunExclusiveAsync(characterName, async repository =>
        {
            var character = await repository.GetCharacterByNameAsync(characterName);
            if (character is null)
            {
                return false;
            }

            character.ClientInfo = clientInfo;
            await repository.SaveChangesAsync();
            return true;
        });
    }

    public Task<bool> UpdateHideEquipFlagAsync(string characterName, int hideEquipFlag)
    {
        return RunExclusiveAsync(characterName, async repository =>
        {
            var character = await repository.GetCharacterByNameAsync(characterName);
            if (character is null)
            {
                return false;
            }

            character.HideEquipFlag = hideEquipFlag;
            await repository.SaveChangesAsync();
            return true;
        });
    }

    public Task<bool> SaveLearnedSkillAsync(string characterName, int skillId, byte level, long remainingJp) =>
        SaveLearnedSkillAsync(characterName, skillId, level, remainingJp, null);

    public Task<bool> SaveLearnedSkillsAsync(string characterName, IReadOnlyDictionary<int, byte> skills)
    {
        if (skills is null || skills.Count == 0)
        {
            return Task.FromResult(false);
        }

        return RunExclusiveAsync(characterName, async repository =>
        {
            var character = await repository.GetCharacterByNameWithSkillsAsync(characterName);
            if (character is null)
            {
                return false;
            }

            character.Skills ??= new List<CharacterSkillEntity>();
            foreach (var (skillId, level) in skills)
            {
                var skill = character.Skills.FirstOrDefault(entry => entry.SkillId == skillId);
                if (skill is null)
                {
                    character.Skills.Add(new CharacterSkillEntity { SkillId = skillId, Level = level });
                }
                else
                {
                    skill.Level = level;
                }
            }

            await repository.SaveChangesAsync();
            return true;
        });
    }

    public Task<bool> SaveLearnedSkillAsync(string characterName, int skillId, byte level, long remainingJp,
        int remainingTalentPoint) =>
        SaveLearnedSkillAsync(characterName, skillId, level, remainingJp, (int?)remainingTalentPoint);

    private Task<bool> SaveLearnedSkillAsync(string characterName, int skillId, byte level, long remainingJp,
        int? remainingTalentPoint)
    {
        return RunExclusiveAsync(characterName, async repository =>
        {
            // The skills must be loaded here: with the shared context they came from the login's identity
            // map, and without them an already learned skill would be inserted a second time.
            var character = await repository.GetCharacterByNameWithSkillsAsync(characterName);
            if (character is null)
            {
                return false;
            }

            character.Skills ??= new List<CharacterSkillEntity>();
            var skill = character.Skills.FirstOrDefault(entry => entry.SkillId == skillId);
            if (skill is null)
            {
                character.Skills.Add(new CharacterSkillEntity
                {
                    SkillId = skillId,
                    Level = level
                });
            }
            else
            {
                skill.Level = level;
            }

            character.Jp = remainingJp;
            if (remainingTalentPoint is { } talentPoint)
            {
                character.TalentPoint = talentPoint;
            }

            await repository.SaveChangesAsync();
            return true;
        });
    }

    public Task<CharacterQuestEntity[]> GetQuestsAsync(string characterName)
    {
        return ReadAsync(async repository => (await repository.GetQuestsAsync(characterName)).ToArray());
    }

    public Task<bool> DropQuestAsync(string characterName, int code)
    {
        return RunExclusiveAsync(characterName, async repository =>
        {
            // The only eligibility condition is NGemity's own: the quest is in the character's list
            // (Player::DropQuest, Chihiro/src/Entities/Player/Player.cpp:3173-3187). No flag, no
            // cool-down and no quest-type exclusion is invented here.
            var quest = await repository.GetQuestAsync(characterName, code);
            if (quest is null)
            {
                return false;
            }

            repository.DeleteQuest(quest);
            await repository.SaveChangesAsync();
            return true;
        });
    }

    public Task<ItemEntity> GetItemByHandleAsync(string characterName, uint itemHandle)
    {
        return RunExclusiveAsync(characterName, repository => repository.GetItemAsync(characterName, itemHandle));
    }

    public Task<PetRecord> GetOrCreatePetAsync(string characterName, long characterId, int accountId,
        long cageItemId, int petResourceId, string defaultName)
    {
        return RunExclusiveAsync(characterName, async repository =>
        {
            var pet = await repository.GetPetByItemAsync(cageItemId);
            if (pet is null)
            {
                pet = new PetEntity
                {
                    AccountId = accountId,
                    CharacterId = characterId,
                    ItemId = cageItemId,
                    PetResourceId = petResourceId,
                    Name = defaultName ?? string.Empty,
                    WasNameChanged = false
                };
                repository.AddPet(pet);
                await repository.SaveChangesAsync();
            }

            return new PetRecord(pet.Name ?? string.Empty, pet.WasNameChanged);
        });
    }

    public Task<bool> RenamePetAsync(string characterName, long cageItemId, string name)
    {
        return RunExclusiveAsync(characterName, async repository =>
        {
            var pet = await repository.GetPetByItemAsync(cageItemId);
            if (pet is null)
            {
                return false;
            }

            pet.Name = name;
            pet.WasNameChanged = true;
            await repository.SaveChangesAsync();
            return true;
        });
    }

    private static ItemEntity FindByHandle(IEnumerable<ItemEntity> items, uint handle)
    {
        return items?.FirstOrDefault(item => (uint)item.Id == handle);
    }

    /// <summary>
    /// Zeroes the bearer socket of an item, rebuilding the array so the change tracker sees the row as
    /// modified (an in place write on the converted <c>SocketItemIds</c> can go unnoticed) while sockets
    /// 1 to 3 are carried over untouched. Socket 0 is the only state a skill card unbind changes: the
    /// enhance of the item is left alone by both references and the enhance of the skill has no model
    /// here.
    /// </summary>
    private static void ClearBearerSocket(ItemEntity item)
    {
        var sockets = new long[SkillCardBindRules.SocketCount];
        for (var i = SkillCardBindRules.BearerSocketIndex + 1;
             i < SkillCardBindRules.SocketCount && i < (item.SocketItemIds?.Length ?? 0);
             i++)
        {
            sockets[i] = item.SocketItemIds[i];
        }

        item.SocketItemIds = sockets;
    }

    /// <summary>
    /// Writes <paramref name="bearerId"/> into the bearer socket, rebuilding the four-socket array so the
    /// change tracker sees the row as modified; sockets 1 to 3 are carried over untouched.
    /// </summary>
    private static long[] WriteBearerSocket(long[] sockets, long bearerId)
    {
        var updated = new long[SkillCardBindRules.SocketCount];
        if (sockets is not null)
        {
            Array.Copy(sockets, updated, Math.Min(sockets.Length, SkillCardBindRules.SocketCount));
        }

        updated[SkillCardBindRules.BearerSocketIndex] = bearerId;
        return updated;
    }

    /// <summary>A read-modify-write on one character: its own repository, under that character's gate.</summary>
    private Task<T> RunExclusiveAsync<T>(string key, Func<ICharacterRepository, Task<T>> operation)
    {
        return _gate.RunAsync(key, async () =>
        {
            using var repository = _repositories.Create();
            return await operation(repository);
        });
    }

    private Task RunExclusiveAsync(string key, Func<ICharacterRepository, Task> operation)
    {
        return _gate.RunAsync(key, async () =>
        {
            using var repository = _repositories.Create();
            await operation(repository);
        });
    }

    /// <summary>
    /// <see cref="RunExclusiveAsync{T}"/> for an operation that can change what the character carries: the
    /// change is announced afterwards (<see cref="Weight.IInventoryChangeFeed"/>), which is how the carried
    /// weight follows every item operation without each service having to say so.
    /// </summary>
    private async Task<T> RunInventoryAsync<T>(string characterName, Func<ICharacterRepository, Task<T>> operation)
    {
        var result = await RunExclusiveAsync(characterName, operation);
        _inventoryFeed?.Publish(characterName);
        return result;
    }

    /// <summary>The two-character counterpart of <see cref="RunInventoryAsync{T}"/>, under both gates.</summary>
    private async Task<T> RunPairInventoryAsync<T>(string first, string second, Func<Task<T>> operation)
    {
        var result = await _gate.RunPairAsync(first, second, operation);
        _inventoryFeed?.Publish(first);
        _inventoryFeed?.Publish(second);
        return result;
    }

    public Task<ItemEntity[]> GetCarriedItemsAsync(string characterName)
    {
        return ReadAsync(async repository =>
            await repository.GetCarriedItemsAsync(characterName) ?? Array.Empty<ItemEntity>());
    }

    public Task<ItemEntity[]> GetWornItemsAsync(string characterName)
    {
        return ReadAsync(async repository => await repository.GetWornItemsAsync(characterName) ?? Array.Empty<ItemEntity>());
    }

    public Task<BagItem[]> GetBagAsync(string characterName)
    {
        return ReadAsync(async repository => await repository.GetBagAsync(characterName) ?? Array.Empty<BagItem>());
    }

    /// <summary>A pure read: its own repository, and no gate, since it changes nothing.</summary>
    private async Task<T> ReadAsync<T>(Func<ICharacterRepository, Task<T>> operation)
    {
        using var repository = _repositories.Create();
        return await operation(repository);
    }
}
