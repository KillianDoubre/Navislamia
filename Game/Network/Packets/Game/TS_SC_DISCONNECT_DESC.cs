using Navislamia.Game.Network.Packets.Enums;
using System.Runtime.InteropServices;

namespace Navislamia.Game.Network.Packets.Game
{
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct TS_SC_DISCONNECT_DESC
    {
        public byte DescId;

        public TS_SC_DISCONNECT_DESC(DisconnectType type)
        {
            DescId = (byte)type;
        }
    }
}
