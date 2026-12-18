using System;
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
using Navislamia.Game.Services.Creatures;
using Navislamia.Game.Services.Stats;

namespace Navislamia.Game.Services.Belt;

public interface IBeltService
{
    /// <summary><c>TM_CS_PUTON_CARD</c> (214), <c>onPutonCard</c>: a creature or boss card goes on a belt slot.</summary>
    Task PutOnAsync(GameClient client, GameActionPackets.PutonCardRequest request);

    /// <summary><c>TM_CS_PUTOFF_CARD</c> (215), <c>onPutoffCard</c>: the card of a slot comes off.</summary>
    Task PutOffAsync(GameClient client, int position);

    /// <summary>
    /// World entry: every stored card goes through the rules again, as <c>DB_Login</c> puts them on one by one; a card
    /// that fails is off the belt, in the loaded character and in the database.
    /// </summary>
    Task RestoreAsync(ConnectionInfo info, CharacterEntity character);

    /// <summary>A creature learned a skill: if its card is on the belt, what it gives is read again.</summary>
    Task RefreshCardAsync(GameClient client, long cardItemId);
}

public sealed class BeltService : IBeltService
{
    private readonly ICharacterService _characters;
    private readonly IStatService _stats;
    private readonly ISkillPassiveCatalog _passives;
    private readonly IItemStatCatalog _itemStats;
    private readonly IItemMatchCatalog _items;
    private readonly IItemWearCatalog _wear;
    private readonly Progression.ITitleService _titles;
    private readonly ISkillCastService _casts;

    public BeltService(ICharacterService characters, IStatService stats, ISkillPassiveCatalog passives,
        IItemStatCatalog itemStats, IItemMatchCatalog items, IItemWearCatalog wear,
        Progression.ITitleService titles = null, ISkillCastService casts = null)
    {
        _characters = characters;
        _stats = stats;
        _passives = passives;
        _itemStats = itemStats;
        _items = items;
        _wear = wear;
        _titles = titles;
        _casts = casts;
    }

    public async Task PutOnAsync(GameClient client, GameActionPackets.PutonCardRequest request)
    {
        const ushort requestId = (ushort)GamePackets.TM_CS_PUTON_CARD;
        var info = client.ConnectionInfo;
        if (info.CharacterHandle == 0)
        {
            return;
        }

        await info.BeltGate.WaitAsync();
        try
        {
            if (!CanChange(info))
            {
                client.SendResult(requestId, (ushort)ResultCode.NotActable, 0);
                return;
            }

            var name = info.CharacterName;
            var item = await _characters.GetItemByHandleAsync(name, request.ItemHandle);
            if (item is null)
            {
                client.SendResult(requestId, (ushort)ResultCode.NotExist, 0);
                return;
            }

            var card = await ReadCardAsync(item);
            var character = await _characters.UpdateBeltAsync(name, owner =>
            {
                // Read again inside the turn that writes: the item may have left the bag meanwhile.
                var held = owner.Items.FirstOrDefault(entry => entry.Id == item.Id);
                var belt = SlotsOf(owner);
                if (held is null || !MayPutOn(owner, belt, request.Position, held, info.CharacterLevel, info.SummonSlots))
                {
                    return null;
                }

                belt[request.Position] = held.Id;
                return belt;
            });
            if (character is null)
            {
                client.SendResult(requestId, (ushort)ResultCode.AccessDenied, 0);
                return;
            }

            Apply(client, name, character, card);
            _ = _titles?.RefreshAsync(client);
        }
        finally
        {
            info.BeltGate.Release();
        }
    }

    public async Task PutOffAsync(GameClient client, int position)
    {
        var info = client.ConnectionInfo;
        if (info.CharacterHandle == 0)
        {
            return;
        }

        await info.BeltGate.WaitAsync();
        try
        {
            if (!CanChange(info))
            {
                client.SendResult((ushort)GamePackets.TM_CS_PUTOFF_CARD, (ushort)ResultCode.NotActable, 0);
                return;
            }

            var name = info.CharacterName;
            var character = await _characters.UpdateBeltAsync(name, owner =>
            {
                var belt = SlotsOf(owner);
                if (position < 0 || position >= belt.Length || belt[position] == 0)
                {
                    return null;
                }

                belt[position] = 0;
                return belt;
            });
            if (character is null)
            {
                // PutOffBelt ignores an empty or unknown slot, and the belt goes out all the same.
                client.Connection.Send(GameCharacterPackets.BuildBeltSlotInfo(info.BeltItemIds));
                return;
            }

            Apply(client, name, character, null);
        }
        finally
        {
            info.BeltGate.Release();
        }
    }

    public async Task RestoreAsync(ConnectionInfo info, CharacterEntity character)
    {
        info.BeltCards = Array.Empty<BeltCard>();
        var stored = SlotsOf(character);
        if (stored.All(id => id == 0))
        {
            return;
        }

        var belt = new long[BeltRules.Slots];
        var cards = new BeltCard[BeltRules.Slots];
        var level = character.Lv > 0 ? character.Lv : 1;
        for (var slot = 0; slot < stored.Length; slot++)
        {
            var item = stored[slot] == 0 ? null : character.Items?.FirstOrDefault(entry => entry.Id == stored[slot]);
            if (item is null || !MayPutOn(character, belt, slot, item, level, Array.Empty<long>()))
            {
                continue;
            }

            belt[slot] = item.Id;
            cards[slot] = await ReadCardAsync(item);
        }

        if (!belt.SequenceEqual(stored))
        {
            await _characters.UpdateBeltAsync(character.CharacterName, _ => belt);
        }

        character.BeltItemIds = belt;
        info.BeltCards = cards;
    }

    public async Task RefreshCardAsync(GameClient client, long cardItemId)
    {
        var info = client.ConnectionInfo;
        await info.BeltGate.WaitAsync();
        try
        {
            if (cardItemId == 0 || !info.BeltCards.Any(card => card?.ItemId == cardItemId))
            {
                return;
            }

            var effects = await CreatureEffectsAsync(cardItemId);
            info.BeltCards = info.BeltCards
                .Select(card => card?.ItemId == cardItemId ? card with { CreatureEffects = effects } : card).ToArray();
            EquipmentStatRefresh.SendStats(client, _stats);
        }
        finally
        {
            info.BeltGate.Release();
        }
    }

    /// <summary>The stats with the new belt, then the belt itself (<c>CalculateStat</c>, <c>SendBeltSlotInfo</c>).</summary>
    private void Apply(GameClient client, string name, CharacterEntity character, BeltCard added)
    {
        var info = client.ConnectionInfo;
        if (info.CharacterName != name)
        {
            return;
        }

        var byId = info.BeltCards.Where(card => card is not null).ToDictionary(card => card.ItemId);
        if (added is not null)
        {
            byId[added.ItemId] = added;
        }

        var beforeSkills = BeltRules.ActiveAddedSkills(info);

        info.BeltItemIds = character.BeltItemIds.ToArray();
        info.BeltCards = info.BeltItemIds.Select(id => id != 0 && byId.TryGetValue(id, out var card) ? card : null).ToArray();

        var afterSkills = BeltRules.ActiveAddedSkills(info);
        if (beforeSkills.Count > 0)
        {
            var removedAuras = beforeSkills
                .Where(entry => BeltRules.EffectiveSkillLevel(info, entry.SkillId) == 0)
                .Select(entry => entry.SkillId)
                .ToArray();
            if (removedAuras.Length > 0)
            {
                _casts?.TurnOffAurasOf(client, removedAuras);
            }
        }

        EquipmentStatRefresh.Send(client, _stats, character.Items.ToArray());
        if (!beforeSkills.SequenceEqual(afterSkills))
        {
            client.Connection.Send(GameCharacterPackets.BuildAddedSkillList(info.CharacterHandle, afterSkills));
        }

        client.Connection.Send(GameCharacterPackets.BuildBeltSlotInfo(info.BeltItemIds));
    }

    /// <summary><c>IsItemWearable</c>; an open booth is refused before, with the other actions it blocks.</summary>
    private static bool CanChange(ConnectionInfo info)
    {
        const int fear = 6008;
        if (info.CharacterHp <= 0)
        {
            return false;
        }

        lock (info.BuffLock)
        {
            return !info.ActiveBuffs.Any(buff => buff.StateId == fear);
        }
    }

    private static long[] SlotsOf(CharacterEntity character)
    {
        var belt = new long[BeltRules.Slots];
        character.BeltItemIds?.Take(belt.Length).ToArray().CopyTo(belt, 0);
        return belt;
    }

    private bool MayPutOn(CharacterEntity owner, long[] belt, int position, ItemEntity item, int level,
        IReadOnlyCollection<long> formation)
    {
        if (!_items.TryGetFields(item.ItemResourceId, out var template)
            || !_wear.TryGetWearFields(item.ItemResourceId, out var wear))
        {
            return false;
        }

        return BeltRules.MayPutOn(position, BeltRules.SlotCount(owner.Items, _itemStats, _items), belt, formation,
            new BeltItem(item.Id, template.Group, CreatureRules.IsBound(item.Flag) && !CreatureFarmRules.IsFarmed(item.Flag),
                (int)item.Enhance, EtherealWearRules.Exhausted(item, _items), wear.Rank, wear.UseMinLevel, wear.UseMaxLevel),
            level, id => owner.Items.FirstOrDefault(entry => entry.Id == id) is { } other && IsBoss(other));
    }

    private bool IsBoss(ItemEntity item) =>
        _items.TryGetFields(item.ItemResourceId, out var fields) && fields.Group == ItemGroup.EquipmentOnBelt;

    private async Task<BeltCard> ReadCardAsync(ItemEntity item)
    {
        if (!IsBoss(item))
        {
            return new BeltCard(item.Id, false) { CreatureEffects = await CreatureEffectsAsync(item.Id) };
        }

        _wear.TryGetWearFields(item.ItemResourceId, out var wear);
        var effects = _itemStats.GetEffects((int)item.ItemResourceId).Concat(BeltEquipmentCatalog.Effects(item.ItemResourceId));
        if (_itemStats.GetChaosCapacity(item) is > 0 and var chaos)
        {
            effects = effects.Append(new StatEffect(StatTarget.MaxChaos, chaos, false));
        }

        return new BeltCard(item.Id, true)
        {
            Exhausted = EtherealWearRules.Exhausted(item, _items),
            MinLevel = Math.Max(ItemWearRules.RankLevelFloor(wear.Rank), wear.UseMinLevel),
            MaxLevel = wear.UseMaxLevel,
            Effects = effects.ToArray(),
            Procs = BeltEquipmentCatalog.Procs(item.ItemResourceId),
            AddedSkills = BeltEquipmentCatalog.Skills(item.ItemResourceId)
        };
    }

    private async Task<IReadOnlyList<StatEffect>> CreatureEffectsAsync(long cardItemId) =>
        (await _characters.GetCardSkillsAsync((uint)cardItemId) ?? Array.Empty<KeyValuePair<int, byte>>())
        .SelectMany(skill => _passives.ResolveBelt(skill.Key, skill.Value)).ToArray();
}
