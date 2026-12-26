using System.Runtime.InteropServices;
using Navislamia.Game.Network.Packets.Interfaces;

namespace Navislamia.Game.Network.Packets;

public class Packet<T> : IPacket where T : new()
{
    private readonly int _headerLen;
    private readonly int _dataLen;

    public Header HeaderStruct;
    public T DataStruct;

    public ushort Id => HeaderStruct.ID;

    public uint Length => HeaderStruct.Length;

    public byte[] Data { get; set; }

    public string StructName => typeof(T).Name;

    public Packet(ushort id, T dataStruct, int length = 0)
    {
        HeaderStruct = new Header(id);
        DataStruct = dataStruct;

        _headerLen = 7;
        _dataLen = Marshal.SizeOf(DataStruct);

        Data = new byte[_headerLen + ((length == 0) ?_dataLen : length)];

        Serialize();
    }

    public Packet(byte[] data)
    {
        _headerLen = 7;
        _dataLen = Marshal.SizeOf(DataStruct);

        HeaderStruct = new Header();
        DataStruct = new T();

        Data = data;

        Deserialize();
    }

    /// <summary>The bytes this frame needs, header included: a shorter one cannot be read into the struct.</summary>
    public static readonly int Size = 7 + Marshal.SizeOf<T>();

    public TS GetDataStruct<TS>() => (TS)(object)DataStruct;

    private void Serialize()
    {
        HeaderStruct.Length = (uint)(Data.Length);
        HeaderStruct.Checksum = HeaderStruct.CalculateChecksum();

        var ptr = Marshal.AllocHGlobal(_headerLen);

        Marshal.StructureToPtr(HeaderStruct, ptr, true);
        Marshal.Copy(ptr, Data, 0, _headerLen);
        Marshal.FreeHGlobal(ptr);

        ptr = Marshal.AllocHGlobal(_dataLen);

        Marshal.StructureToPtr(DataStruct, ptr, false);
        Marshal.Copy(ptr, Data, _headerLen, _dataLen);
        Marshal.FreeHGlobal(ptr);
    }

    private void Deserialize()
    {
        var ptr = Marshal.AllocHGlobal(_headerLen);
        Marshal.Copy(Data, 0, ptr, _headerLen);

        HeaderStruct = Marshal.PtrToStructure<Header>(ptr);

        Marshal.FreeHGlobal(ptr);

        ptr = Marshal.AllocHGlobal(_dataLen);
        Marshal.Copy(Data, 7, ptr, _dataLen);

        DataStruct = Marshal.PtrToStructure<T>(ptr);

        Marshal.FreeHGlobal(ptr);
    }
}
