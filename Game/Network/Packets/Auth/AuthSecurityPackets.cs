using System;
using System.Buffers.Binary;
using System.Text;

namespace Navislamia.Game.Network.Packets.Auth;

/// <summary>Official Game/Message/GameMessage.h:4112-4129; 2012-11 onSecurityNo @14010b5b0.
/// Account[61], password[19], mode i32 => 91; account[61], mode/result i32 => 76.</summary>
public static class AuthSecurityPackets
{
    public const ushort CheckId = 40001, ReplyId = 40000;
    public const int CheckLength = 91, ReplyLength = 76;

    public static byte[] Frame(ushort id, int length)
    {
        var frame = new byte[length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)length);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(4), id);
        for (var i = 0; i < 6; i++) frame[6] += frame[i];
        return frame;
    }

    public static byte[] BuildCheck(string account, int mode, ReadOnlySpan<byte> code)
    {
        if (code.Length > 18) throw new ArgumentOutOfRangeException(nameof(code));
        var frame = Frame(CheckId, CheckLength);
        WriteAccount(frame, account);
        code.CopyTo(frame.AsSpan(68, 18));
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(87), mode);
        return frame;
    }

    public static byte[] BuildReply(string account, int mode, bool success)
    {
        var frame = Frame(ReplyId, ReplyLength);
        WriteAccount(frame, account);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(68), mode);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(72), success ? 1 : 0);
        return frame;
    }

    public static bool TryReadCheck(byte[] frame, out string account, out int mode, out ReadOnlyMemory<byte> code)
    {
        account = ""; mode = 0; code = default;
        if (!Valid(frame, CheckId, CheckLength)) return false;
        account = ReadAccount(frame);
        mode = BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(87));
        var field = frame.AsSpan(68, 18);
        var count = field.IndexOf((byte)0);
        code = frame.AsMemory(68, count < 0 ? 18 : count);
        return true;
    }

    public static bool TryReadReply(byte[] frame, out string account, out int mode, out bool success)
    {
        account = ""; mode = 0; success = false;
        if (!Valid(frame, ReplyId, ReplyLength)) return false;
        account = ReadAccount(frame);
        mode = BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(68));
        success = BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(72)) == 1;
        return true;
    }

    private static bool Valid(byte[] frame, ushort id, int length)
    {
        if (frame.Length != length || BinaryPrimitives.ReadUInt32LittleEndian(frame) != length
            || BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(4)) != id) return false;
        byte sum = 0;
        for (var i = 0; i < 6; i++) sum += frame[i];
        return frame[6] == sum;
    }
    private static void WriteAccount(byte[] frame, string account)
    {
        if (account.Length > 60) throw new ArgumentOutOfRangeException(nameof(account));
        Encoding.ASCII.GetBytes(account.AsSpan(), frame.AsSpan(7, 60));
    }
    private static string ReadAccount(byte[] frame)
    {
        var field = frame.AsSpan(7, 60);
        var count = field.IndexOf((byte)0);
        return Encoding.ASCII.GetString(field.Slice(0, count < 0 ? 60 : count));
    }
}
