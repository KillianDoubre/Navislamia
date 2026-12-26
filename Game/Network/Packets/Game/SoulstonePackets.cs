using System;
using System.Buffers.Binary;
using Navislamia.Game.Network.Packets.Enums;

namespace Navislamia.Game.Network.Packets.Game;

/// <summary>The two header-only frames that open the jewellers' windows.</summary>
public static class SoulstonePackets
{
    public const ushort ShowCraftWindow = 259;

    public static byte[] BuildShowWindow(bool repair)
    {
        var frame = new byte[7];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, 7);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(4),
            repair ? (ushort)GamePackets.TM_SC_SHOW_SOULSTONE_REPAIR_WINDOW : ShowCraftWindow);
        for (var i = 0; i < 6; i++) frame[6] += frame[i];
        return frame;
    }
}
