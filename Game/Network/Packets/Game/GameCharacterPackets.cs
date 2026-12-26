using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.Network.Packets.Enums;

namespace Navislamia.Game.Network.Packets.Game;

public readonly record struct SkillListEntry(
    int SkillId,
    byte Level,
    uint TotalCoolTimeTicks,
    uint RemainCoolTimeTicks);

/// <summary>An item-granted skill delta entry for <c>TM_SC_ADDED_SKILL_LIST</c> (404): positive adds levels, negative removes them.</summary>
public readonly record struct AddedSkillEntry(
    int SkillId,
    sbyte Level,
    bool RestrictedToType = false);

public static class GameCharacterPackets
{
    private const int HeaderSize = 7;
    public const int WearSlots = 24;
    internal const int InventoryItemSize = ItemFixedInfoWriter.Size + 10;
    private const int MaxInventoryItemsPerPacket = 45;

    public static byte[] BuildItemCoolTime(IReadOnlyDictionary<int, uint> cooldowns, uint now)
    {
        // Epic 7.3 carries 40 uint32 remaining times. Group numbers are one-based in ItemResource.
        var packet = CreatePacket(GamePackets.TM_SC_ITEM_COOL_TIME, HeaderSize + 40 * 4);
        for (var group = 1; group <= 40; group++)
        {
            if (!cooldowns.TryGetValue(-group, out var readyAt)) continue;
            var remaining = unchecked((int)(readyAt - now));
            if (remaining > 0)
                BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(HeaderSize + (group - 1) * 4, 4),
                    (uint)remaining);
        }
        WriteChecksum(packet);
        return packet;
    }

    public static uint GetHairId(CharacterEntity character)
    {
        return character.Models is { Length: > 1 } ? (uint)character.Models[1] : 0;
    }

    public static uint GetFaceId(CharacterEntity character)
    {
        return character.Models is { Length: > 0 } ? (uint)character.Models[0] : 0;
    }

    public static byte[] BuildHairInfo(uint handle, uint hairId, int colorIndex, int colorRgb)
    {
        var packet = CreatePacket(GamePackets.TM_SC_HAIR_INFO, HeaderSize + 16);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(HeaderSize, 4), handle);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(HeaderSize + 4, 4), hairId);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(HeaderSize + 8, 4), colorIndex);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(HeaderSize + 12, 4), unchecked((uint)colorRgb));
        WriteChecksum(packet);
        return packet;
    }

    public static byte[] BuildHideEquipInfo(uint handle, int hideEquipFlag)
    {
        var packet = CreatePacket(GamePackets.TM_SC_HIDE_EQUIP_INFO, HeaderSize + 8);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(HeaderSize, 4), handle);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(HeaderSize + 4, 4), unchecked((uint)hideEquipFlag));
        WriteChecksum(packet);
        return packet;
    }

    /// <summary>
    /// TM_SC_EMOTION (1201) echoes the emotion received in 1202: the handle of the author first, then
    /// the value verbatim. The client resolves both the animation and the local message itself.
    /// </summary>
    public static byte[] BuildEmotion(uint handle, int emotion)
    {
        var packet = CreatePacket(GamePackets.TM_SC_EMOTION, HeaderSize + 8);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(HeaderSize, 4), handle);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(HeaderSize + 4, 4), emotion);
        WriteChecksum(packet);
        return packet;
    }

    public static byte[] BuildSkinInfo(uint handle, int skinColor)
    {
        var packet = CreatePacket(GamePackets.TM_SC_SKIN_INFO, HeaderSize + 8);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(HeaderSize, 4), handle);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(HeaderSize + 4, 4), skinColor);
        WriteChecksum(packet);
        return packet;
    }

    public static byte[] BuildItemWearInfo(uint itemHandle, short wearPosition, uint targetHandle, int enhance,
        byte elementalEffectType)
    {
        var packet = CreatePacket(GamePackets.TM_SC_ITEM_WEAR_INFO, HeaderSize + 15);
        var payload = packet.AsSpan(HeaderSize);

        BinaryPrimitives.WriteUInt32LittleEndian(payload.Slice(0, 4), itemHandle);
        BinaryPrimitives.WriteInt16LittleEndian(payload.Slice(4, 2), wearPosition);
        BinaryPrimitives.WriteUInt32LittleEndian(payload.Slice(6, 4), targetHandle);
        BinaryPrimitives.WriteInt32LittleEndian(payload.Slice(10, 4), enhance);
        payload[14] = elementalEffectType;

        WriteChecksum(packet);
        return packet;
    }

    public static byte[] BuildWearInfo(uint handle, CharacterEntity character)
    {
        var total = HeaderSize + 4 + WearSlots * 4 * 3 + WearSlots;
        var packet = CreatePacket(GamePackets.TM_SC_WEAR_INFO, total);
        var span = packet.AsSpan();

        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(HeaderSize, 4), handle);

        var codeBase = HeaderSize + 4;
        var enhanceBase = codeBase + WearSlots * 4;
        var levelBase = enhanceBase + WearSlots * 4;
        var elementalBase = levelBase + WearSlots * 4;

        if (character.Items != null)
        {
            foreach (var item in character.Items)
            {
                var slot = (int)item.WearInfo;
                if (slot < 0 || slot >= WearSlots || item.EquippedBySummonId is not null)
                {
                    continue;
                }

                BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(codeBase + slot * 4, 4), (uint)item.ItemResourceId);
                BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(enhanceBase + slot * 4, 4), item.Enhance);
                BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(levelBase + slot * 4, 4), item.Level);
                span[elementalBase + slot] = (byte)item.ElementalEffectType;
            }
        }

        InjectBaseModelIfEmpty(packet, codeBase, ItemWearType.Armor, character.Models, 2);
        InjectBaseModelIfEmpty(packet, codeBase, ItemWearType.Glove, character.Models, 3);
        InjectBaseModelIfEmpty(packet, codeBase, ItemWearType.Boots, character.Models, 4);

        WriteChecksum(packet);
        return packet;
    }

    public static IReadOnlyList<byte[]> BuildInventory(CharacterEntity character)
    {
        return BuildInventory(character.Items?.OrderBy(item => item.Idx).ToArray()
                              ?? Array.Empty<ItemEntity>());
    }

    /// <remarks>
    /// A card at the creature farm (<c>ITEM_FLAG_FARMED_SUMMON</c>) is left out: the official <c>FarmSummon</c> takes it
    /// out of the inventory (<c>PopItem</c>, <c>TS_SC_DESTROY_ITEM</c>) and <c>RegainSummon</c> pushes it back, while
    /// here the row keeps its owner and only the flag marks it.
    /// </remarks>
    public static IReadOnlyList<byte[]> BuildInventory(ItemEntity[] items, bool inStorage = false)
    {
        if (Array.Exists(items, item => Navislamia.Game.Services.Creatures.CreatureFarmRules.IsFarmed(item.Flag)))
        {
            items = Array.FindAll(items, item => !Navislamia.Game.Services.Creatures.CreatureFarmRules.IsFarmed(item.Flag));
        }

        var packets = new List<byte[]>(Math.Max(1, (items.Length + MaxInventoryItemsPerPacket - 1) / MaxInventoryItemsPerPacket));

        if (items.Length == 0)
        {
            packets.Add(BuildInventoryChunk(Array.Empty<ItemEntity>(), inStorage));
            return packets;
        }

        for (var offset = 0; offset < items.Length; offset += MaxInventoryItemsPerPacket)
        {
            var count = Math.Min(MaxInventoryItemsPerPacket, items.Length - offset);
            packets.Add(BuildInventoryChunk(items.AsSpan(offset, count), inStorage));
        }

        return packets;
    }

    public static byte[] BuildEraseItem(IReadOnlyList<(uint Handle, long Count)> erased)
    {
        const int recordSize = 12;
        var packet = CreatePacket(GamePackets.TM_SC_ERASE_ITEM, HeaderSize + 1 + erased.Count * recordSize);
        var payload = packet.AsSpan(HeaderSize);
        payload[0] = (byte)(sbyte)erased.Count;

        for (var i = 0; i < erased.Count; i++)
        {
            var record = payload.Slice(1 + i * recordSize, recordSize);
            BinaryPrimitives.WriteUInt32LittleEndian(record.Slice(0, 4), erased[i].Handle);
            BinaryPrimitives.WriteInt64LittleEndian(record.Slice(4, 8), erased[i].Count);
        }

        WriteChecksum(packet);
        return packet;
    }

    /// <summary>
    /// <c>TS_SC_DROP_RESULT</c> (205): the inventory handle from the request, echoed even when it is
    /// unknown, then a single byte saying whether anything was dropped. NGemity sends nothing else on
    /// a refusal, so a refusal is this frame alone.
    /// </summary>
    public static byte[] BuildDropResult(uint itemHandle, bool isAccepted)
    {
        var packet = CreatePacket(GamePackets.TM_SC_DROP_RESULT, HeaderSize + 4 + 1);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(HeaderSize, 4), itemHandle);
        packet[HeaderSize + 4] = (byte)(isAccepted ? 1 : 0);
        WriteChecksum(packet);
        return packet;
    }

    public static byte[] BuildDestroyItem(uint itemHandle)
    {
        var packet = CreatePacket(GamePackets.TM_SC_DESTROY_ITEM, HeaderSize + 4);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(HeaderSize, 4), itemHandle);
        WriteChecksum(packet);
        return packet;
    }

    public static byte[] BuildUpdateItemCount(uint itemHandle, long count)
    {
        // count is int64 from EPIC_4_1 (rzu TS_SC_UPDATE_ITEM_COUNT).
        var packet = CreatePacket(GamePackets.TM_SC_UPDATE_ITEM_COUNT, HeaderSize + 12);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(HeaderSize, 4), itemHandle);
        BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(HeaderSize + 4, 8), count);
        WriteChecksum(packet);
        return packet;
    }

    public static byte[] BuildUseItemResult(uint itemHandle, uint targetHandle)
    {
        var packet = CreatePacket(GamePackets.TM_SC_USE_ITEM_RESULT, HeaderSize + 8);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(HeaderSize, 4), itemHandle);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(HeaderSize + 4, 4), targetHandle);
        WriteChecksum(packet);
        return packet;
    }

    /// <summary>
    /// TM_EQUIP_SUMMON (303), 32 bytes: the seven byte header, the <c>open_dialog</c> byte at offset 7,
    /// then the six formation handles at offsets 8, 12, 16, 20, 24 and 28. The same client sends a 303 in
    /// the other direction (with <c>open_dialog = 0</c>) when the player validates a formation; this
    /// builder only serves the two downward sites. <paramref name="openDialog"/> replays the
    /// <c>show_dialog</c> of the 324 request: world entry passes <c>false</c>, the answer to 324 passes
    /// what it received.
    /// </summary>
    /// <summary>
    /// <c>TM_SC_SKILLCARD_INFO</c> (286): 15 bytes, the same shape as the two skill card requests
    /// (<c>item_handle</c> at 7, <c>target_handle</c> at 11). A null target means the card is no longer
    /// bound to anybody, which is how the reference reports a successful unbind.
    /// </summary>
    public static byte[] BuildSkillCardInfo(uint itemHandle, uint targetHandle)
    {
        var packet = CreatePacket(GamePackets.TM_SC_SKILLCARD_INFO, HeaderSize + 8);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(HeaderSize, 4), itemHandle);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(HeaderSize + 4, 4), targetHandle);
        WriteChecksum(packet);
        return packet;
    }

    public static byte[] BuildEquipSummon(long[] summonSlots, bool openDialog = false)
    {
        const int slotCount = 6;
        var packet = CreatePacket(GamePackets.TM_EQUIP_SUMMON, HeaderSize + 1 + slotCount * 4);
        var span = packet.AsSpan();

        packet[HeaderSize] = (byte)(openDialog ? 1 : 0);

        for (var i = 0; i < slotCount && summonSlots != null && i < summonSlots.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(HeaderSize + 1 + i * 4, 4), (uint)summonSlots[i]);
        }

        WriteChecksum(packet);
        return packet;
    }

    public static byte[] BuildGoldUpdate(long gold, int chaos)
    {
        var packet = CreatePacket(GamePackets.TM_SC_GOLD_UPDATE, HeaderSize + 12);
        BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(HeaderSize, 8), (ulong)Math.Max(0, gold));
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(HeaderSize + 8, 4), (uint)Math.Max(0, chaos));
        WriteChecksum(packet);
        return packet;
    }

    public static byte[] BuildLevelUpdate(uint handle, int level, int jobLevel)
    {
        var packet = CreatePacket(GamePackets.TM_SC_LEVEL_UPDATE, HeaderSize + 12);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(HeaderSize, 4), handle);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(HeaderSize + 4, 4), level);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(HeaderSize + 8, 4), jobLevel);
        WriteChecksum(packet);
        return packet;
    }

    public static byte[] BuildExpUpdate(uint handle, long exp, long jp)
    {
        var packet = CreatePacket(GamePackets.TM_SC_EXP_UPDATE, HeaderSize + 20);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(HeaderSize, 4), handle);
        BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(HeaderSize + 4, 8), (ulong)Math.Max(0, exp));
        BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(HeaderSize + 12, 8), (ulong)Math.Max(0, jp));
        WriteChecksum(packet);
        return packet;
    }

    /// <summary>
    /// <c>TS_SC_BONUS_EXP_JP</c> (1004), as <c>StructPlayer::sendBonusExpJpMsg</c> writes it (<c>GameMessage.h:2134-2151</c>,
    /// <c>#pragma pack(1)</c>): handle @7, count u16 @11, then <paramref name="lines"/> as 20-byte records — type i32,
    /// rate i32 (percent), exp i64, jp i32. Null when there is no line: the official sends nothing then.
    /// </summary>
    public static byte[] BuildBonusExpJp(uint handle, IReadOnlyList<Navislamia.Game.Services.Progression.BonusLine> lines)
    {
        if (lines is null || lines.Count == 0) return null;
        var count = Math.Min(lines.Count, ushort.MaxValue);
        var packet = CreatePacket(GamePackets.TM_SC_BONUS_EXP_JP, HeaderSize + 6 + 20 * count);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(HeaderSize, 4), handle);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(HeaderSize + 4, 2), (ushort)count);
        for (var i = 0; i < count; i++)
        {
            var at = HeaderSize + 6 + 20 * i;
            var line = lines[i];
            BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(at, 4), line.Type);
            BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(at + 4, 4), line.RatePercent);
            BinaryPrimitives.WriteInt64LittleEndian(packet.AsSpan(at + 8, 8), line.Exp);
            BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(at + 16, 4), (int)Math.Clamp(line.Jp, int.MinValue, int.MaxValue));
        }

        WriteChecksum(packet);
        return packet;
    }

    /// <summary>
    /// <c>TS_SC_ADDED_SKILL_LIST</c> (404): skills granted by worn equipment or boss cards on the belt
    /// (<c>target</c> u32, <c>count</c> u16, then <c>count</c> × 6-byte records: <c>skill_id</c> i32,
    /// <c>restricted_to_type</c> u8, <c>added_skill_level</c> i8).
    /// </summary>
    public static byte[] BuildAddedSkillList(uint handle, IReadOnlyCollection<AddedSkillEntry> skills)
    {
        const int recordSize = 6;
        var count = skills?.Count ?? 0;
        var packet = CreatePacket(GamePackets.TM_SC_ADDED_SKILL_LIST, HeaderSize + 6 + count * recordSize);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(HeaderSize, 4), handle);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(HeaderSize + 4, 2), (ushort)count);
        if (count > 0)
        {
            var offset = HeaderSize + 6;
            foreach (var skill in skills!)
            {
                BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(offset, 4), skill.SkillId);
                packet[offset + 4] = skill.RestrictedToType ? (byte)1 : (byte)0;
                packet[offset + 5] = unchecked((byte)skill.Level);
                offset += recordSize;
            }
        }

        WriteChecksum(packet);
        return packet;
    }

    public static byte[] BuildSkillList(uint handle, IReadOnlyCollection<KeyValuePair<int, byte>> skills)
    {
        return BuildSkillList(handle,
            skills.Select(skill => new SkillListEntry(skill.Key, skill.Value, 0, 0)).ToArray());
    }

    /// <summary>
    /// <c>TS_SC_SKILL_LIST</c> (403). Cooldowns reach the client through this packet, not a dedicated one:
    /// the reference server re-sends the skill after a successful cast for exactly that reason.
    /// </summary>
    /// <param name="refresh">
    /// <c>modification_type</c> @6: <c>REFRESH</c> (1) replaces the whole list (a reset takes skills away),
    /// <c>UPDATE</c> (0) changes the skills listed.
    /// </param>
    public static byte[] BuildSkillList(uint handle, IReadOnlyCollection<SkillListEntry> skills, bool refresh = false)
    {
        const int fixedPayloadSize = 7;
        const int skillRecordSize = 14;
        var packet = CreatePacket(GamePackets.TM_SC_SKILL_LIST,
            HeaderSize + fixedPayloadSize + skills.Count * skillRecordSize);
        var payload = packet.AsSpan(HeaderSize);

        BinaryPrimitives.WriteUInt32LittleEndian(payload, handle);
        BinaryPrimitives.WriteUInt16LittleEndian(payload.Slice(4, 2), checked((ushort)skills.Count));
        payload[6] = refresh ? (byte)1 : (byte)0;

        var offset = fixedPayloadSize;
        foreach (var skill in skills)
        {
            BinaryPrimitives.WriteInt32LittleEndian(payload.Slice(offset, 4), skill.SkillId);
            payload[offset + 4] = skill.Level;
            payload[offset + 5] = skill.Level;
            BinaryPrimitives.WriteUInt32LittleEndian(payload.Slice(offset + 6, 4), skill.TotalCoolTimeTicks);
            BinaryPrimitives.WriteUInt32LittleEndian(payload.Slice(offset + 10, 4), skill.RemainCoolTimeTicks);
            offset += skillRecordSize;
        }

        WriteChecksum(packet);
        return packet;
    }

    public static byte[] BuildBeltSlotInfo(long[] beltSlots)
    {
        const int slotCount = 6;
        var packet = CreatePacket(GamePackets.TM_SC_BELT_SLOT_INFO, HeaderSize + slotCount * 4);

        for (var i = 0; i < slotCount && beltSlots != null && i < beltSlots.Length; i++)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(HeaderSize + i * 4, 4), (uint)beltSlots[i]);
        }

        WriteChecksum(packet);
        return packet;
    }

    public static byte[] BuildStatusChange(uint handle, uint status = 0)
    {
        var packet = CreatePacket(GamePackets.TM_SC_STATUS_CHANGE, HeaderSize + 8);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(HeaderSize, 4), handle);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(HeaderSize + 4, 4), status);
        WriteChecksum(packet);
        return packet;
    }

    private static byte[] BuildInventoryChunk(ReadOnlySpan<ItemEntity> items, bool inStorage = false)
    {
        var packet = CreatePacket(GamePackets.TM_SC_INVENTORY, HeaderSize + 2 + items.Length * InventoryItemSize);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(HeaderSize, 2), (ushort)items.Length);

        var offset = HeaderSize + 2;
        foreach (var item in items)
        {
            WriteInventoryItem(packet.AsSpan(offset, InventoryItemSize), item, inStorage);
            offset += InventoryItemSize;
        }

        WriteChecksum(packet);
        return packet;
    }

    /// <summary>
    /// The Epic 7.3 inventory record: the shared 75-byte <see cref="ItemFixedInfo"/> motif followed by
    /// the three position bytes the auction family does not carry — <c>wear_position</c> at 75,
    /// <c>own_summon_handle</c> at 77 and <c>index</c> at 81. The 85-byte stride was confirmed in the
    /// client; the 75-byte motif must come from <see cref="ItemFixedInfoWriter"/> so both families stay
    /// aligned on <c>appearance_code</c>.
    /// </summary>
    internal static void WriteInventoryItem(Span<byte> span, ItemEntity item, bool inStorage = false)
    {
        ItemFixedInfoWriter.Write(span.Slice(0, ItemFixedInfoWriter.Size), ItemFixedInfo.FromItem(item));

        var positionOffset = ItemFixedInfoWriter.Size;
        // Warehouse items carry WEAR_STORAGE (-2) so the client routes TS_SC_INVENTORY into the storage window
        // instead of the character's bag. A summon's item travels unworn here: its owner is a world handle the
        // client learns with the summon's 301, and the 287 that follows it puts the item on the summon.
        var stored = inStorage || (item.CharacterId is null && item.AccountId is not null);
        var bySummon = item.EquippedBySummonId is not null;
        BinaryPrimitives.WriteInt16LittleEndian(span.Slice(positionOffset, 2),
            stored ? (short)ItemWearType.Storage
            : bySummon ? (short)ItemWearType.None
            : (short)item.WearInfo);
        BinaryPrimitives.WriteUInt32LittleEndian(span.Slice(positionOffset + 2, 4), 0);
        BinaryPrimitives.WriteInt32LittleEndian(span.Slice(positionOffset + 6, 4), item.Idx);
    }

    private static void InjectBaseModelIfEmpty(byte[] packet, int codeBase, ItemWearType slot, int[] models, int modelIndex)
    {
        if (models == null || models.Length <= modelIndex)
        {
            return;
        }

        var offset = codeBase + (int)slot * 4;
        if (BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(offset, 4)) == 0)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(offset, 4), (uint)models[modelIndex]);
        }
    }

    private static byte[] CreatePacket(GamePackets id, int total)
    {
        var packet = new byte[total];
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(0, 4), (uint)total);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(4, 2), (ushort)id);
        return packet;
    }

    private static void WriteChecksum(byte[] packet)
    {
        byte checksum = 0;
        for (var i = 0; i < 6; i++)
        {
            checksum += packet[i];
        }

        packet[6] = checksum;
    }
}
