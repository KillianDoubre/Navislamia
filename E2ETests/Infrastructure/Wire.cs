using System.Buffers.Binary;
using System.Text;
using Navislamia.LoadTest;

namespace Navislamia.E2ETests.Infrastructure;

/// <summary>A fixed-width, zero-padded ASCII field.</summary>
public readonly record struct Text(string Value, int Width);

/// <summary>A run of zero bytes.</summary>
public readonly record struct Pad(int Count);

/// <summary>
/// Client frames written as their sheet lists them: the header, then each field at its .NET type's width, packed and
/// little-endian. A wrong type shifts the rest of the frame, so every literal is cast at the call site.
/// </summary>
public static class Wire
{
    public static byte[] Frame(ushort id, params object[] fields)
    {
        var body = new List<byte>();
        foreach (var field in fields) Append(body, field);
        return Frames.Build(id, body.Count, p => body.ToArray().CopyTo(p));
    }

    private static void Append(List<byte> body, object field)
    {
        switch (field)
        {
            case byte value: body.Add(value); break;
            case sbyte value: body.Add(unchecked((byte)value)); break;
            case bool value: body.Add(value ? (byte)1 : (byte)0); break;
            case short value: body.AddRange(BitConverter.GetBytes(value)); break;
            case ushort value: body.AddRange(BitConverter.GetBytes(value)); break;
            case int value: body.AddRange(BitConverter.GetBytes(value)); break;
            case uint value: body.AddRange(BitConverter.GetBytes(value)); break;
            case long value: body.AddRange(BitConverter.GetBytes(value)); break;
            case float value: body.AddRange(BitConverter.GetBytes(value)); break;
            case byte[] value: body.AddRange(value); break;
            case Pad pad: body.AddRange(new byte[pad.Count]); break;
            case Text text:
            {
                var bytes = new byte[text.Width];
                Frames.Ascii(bytes, text.Value);
                body.AddRange(bytes);
                break;
            }
            default: throw new ArgumentException($"no wire form for {field.GetType()}");
        }
    }

    public static ushort Id(this byte[] frame) => Frames.Id(frame);
    public static byte U8(this byte[] frame, int offset) => frame[offset];
    public static short I16(this byte[] frame, int offset) => BinaryPrimitives.ReadInt16LittleEndian(frame.AsSpan(offset));
    public static ushort U16(this byte[] frame, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(offset));
    public static int I32(this byte[] frame, int offset) => BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(offset));
    public static uint U32(this byte[] frame, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(offset));
    public static long I64(this byte[] frame, int offset) => BinaryPrimitives.ReadInt64LittleEndian(frame.AsSpan(offset));
    public static float F32(this byte[] frame, int offset) => BinaryPrimitives.ReadSingleLittleEndian(frame.AsSpan(offset));
    public static string Ascii(this byte[] frame, int offset, int width) =>
        Frames.ReadAscii(frame.AsSpan(offset, Math.Min(width, frame.Length - offset)));
}
