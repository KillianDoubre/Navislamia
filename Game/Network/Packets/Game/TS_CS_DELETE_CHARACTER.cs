using System.Runtime.InteropServices;

namespace Navislamia.Game.Network.Packets.Game
{
    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    public struct TS_CS_DELETE_CHARACTER
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 19)]
        public string Name;
    }
}
