using System;
using System.Buffers.Binary;
using System.Text;
using Navislamia.Game.Network.Packets.Enums;

namespace Navislamia.Game.Network.Packets.Game;

public static class GameChatPackets
{
    private const int HeaderSize = 7;
    private const int SenderSize = 21;

    /// <summary>
    /// The client writes its text in its own Windows code page: a byte is kept as it is both ways, so an accent
    /// reaches the others whole (the official server relays the bytes).
    /// </summary>
    public static readonly Encoding Text = Encoding.Latin1;

    /// <summary>
    /// <c>TS_SC_CHAT_RESULT</c> (24), 17 bytes: <c>type</c> @7, <c>percentage</c> @8, <c>result</c> int32 @9, 4
    /// reserved bytes (official structure, <c>0x11</c> in the Epic 7 server).
    /// </summary>
    public static byte[] BuildChatResult(byte type, byte percentage, int result)
    {
        var p = new byte[17];
        BinaryPrimitives.WriteUInt32LittleEndian(p, (uint)p.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(p.AsSpan(4), (ushort)GamePackets.TM_SC_CHAT_RESULT);
        p[7] = type;
        p[8] = percentage;
        BinaryPrimitives.WriteInt32LittleEndian(p.AsSpan(9), result);
        WriteChecksum(p);
        return p;
    }

    public static byte[] BuildChatLocal(uint handle, byte type, string message)
    {
        var msgBytes = Text.GetBytes(message ?? string.Empty);
        // The length, its final zero included, is one byte.
        if (msgBytes.Length > byte.MaxValue - 1) msgBytes = msgBytes[..(byte.MaxValue - 1)];
        var count = msgBytes.Length + 1;
        var total = HeaderSize + 4 + 1 + 1 + count;
        var p = new byte[total];
        var s = p.AsSpan();

        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(0, 4), (uint)total);
        BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(4, 2), (ushort)GamePackets.TM_SC_CHAT_LOCAL);
        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(7, 4), handle);
        p[11] = (byte)count;
        p[12] = type;
        msgBytes.CopyTo(s.Slice(13));

        WriteChecksum(p);
        return p;
    }

    public static byte[] BuildChat(string sender, byte type, string message)
    {
        var msgBytes = Text.GetBytes(message ?? string.Empty);
        var count = msgBytes.Length + 1;
        var total = HeaderSize + SenderSize + 2 + 1 + count;
        var p = new byte[total];
        var s = p.AsSpan();

        BinaryPrimitives.WriteUInt32LittleEndian(s.Slice(0, 4), (uint)total);
        BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(4, 2), (ushort)GamePackets.TM_SC_CHAT);

        var senderBytes = Encoding.ASCII.GetBytes(sender ?? string.Empty);
        var senderLen = Math.Min(senderBytes.Length, SenderSize - 1);
        senderBytes.AsSpan(0, senderLen).CopyTo(s.Slice(7, senderLen));

        BinaryPrimitives.WriteUInt16LittleEndian(s.Slice(28, 2), (ushort)count);
        p[30] = type;
        msgBytes.CopyTo(s.Slice(31));

        WriteChecksum(p);
        return p;
    }

    private static void WriteChecksum(byte[] p)
    {
        byte c = 0;
        for (var i = 0; i < 6; i++) c += p[i];
        p[6] = c;
    }
}
