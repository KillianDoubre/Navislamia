using System;

namespace Navislamia.Game.Network.Security;

/// <summary>
/// The stream cipher of the client's connections: RC4 with the client's own key schedule and its first 1,013 bytes
/// skipped. Coding and decoding are the same operation, and each connection needs one per direction.
/// </summary>
public sealed class Xrc4Cipher
{
    private const int Skipped = 1013;

    private readonly byte[] _state = new byte[256];
    private int _x;
    private int _y;

    public Xrc4Cipher(string key)
    {
        var keyBytes = new byte[256];
        for (var i = 0; i < 256; i++)
        {
            _state[i] = (byte)i;
            keyBytes[i] = Convert.ToByte(key[i % key.Length]);
        }

        var j = 0;
        for (var i = 0; i < 256; i++)
        {
            // Indexed by j on purpose: the client's schedule, not the textbook one.
            j = (j + _state[j] + keyBytes[j]) & 0xff;
            (_state[i], _state[j]) = (_state[j], _state[i]);
        }

        Code(new byte[Skipped]);
    }

    /// <summary>Codes <paramref name="buffer"/> in place, advancing the keystream by its length.</summary>
    public void Code(Span<byte> buffer)
    {
        int x = _x, y = _y;
        var s = _state;
        for (var i = 0; i < buffer.Length; i++)
        {
            x = (x + 1) & 0xff;
            int sx = s[x];
            y = (y + sx) & 0xff;
            int sy = s[y];
            s[x] = (byte)sy;
            s[y] = (byte)sx;
            buffer[i] ^= s[(sx + sy) & 0xff];
        }

        (_x, _y) = (x, y);
    }
}
