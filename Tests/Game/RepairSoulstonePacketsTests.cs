using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Navislamia.Configuration.Options;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Interfaces;

namespace Tests.Game;

/// <summary>
/// TM_CS_REPAIR_SOULSTONE (262), the soul-stone recharge request of the crafting family, is a fixed 31-byte
/// frame in Epic 7.3: the 7-byte header, then six <c>uint32</c> little-endian handles at offsets 7, 11, 15,
/// 19, 23 and 27. Passing 31 bytes is the whole frame — no counter, no length field, so a frame with one
/// slot filled is exactly as long as a frame with six, and an empty slot is written zero.
/// <para>
/// The 7.3 client is the source of the layout: one sender lays the six handles out there
/// (SFrame.exe <c>0x48dad0</c>, <c>[edi+0x13]</c>..<c>[edi+0x27]</c>) and the interface message that feeds it
/// copies the six slots of the recharge window in that same order (<c>0x56b2ec-0x56b31c</c>), never sending a
/// frame whose six slots are all zero (predicate <c>0x56b270-0x56b2ae</c>).
/// </para>
/// <para>
/// The official <c>onRepairSoulStone</c> refills the stones of the named items for lak, once per window opened by a
/// jeweller. A zero slot is a sentinel and never an item.
/// </para>
/// </summary>
[TestFixture]
public class RepairSoulstonePacketsTests
{
    private const int PacketLength = 31;
    private const int HeaderSize = 7;
    private const int HandleCount = 6;
    private const int HandleSize = 4;
    private const ushort PacketId = 262;
    private const string Character = "Killian";
    private const uint CharacterHandle = 42;

    private static readonly int[] HandleOffsets = { 7, 11, 15, 19, 23, 27 };

    private static readonly uint[] SixHandles =
    {
        0x80000200u, 0x80000201u, 0x80000202u, 0x80000203u, 0x80000204u, 0x80000205u
    };

    /// <summary>
    /// Builds the frame the way the 7.3 sender lays it out: the 7-byte header, then four little-endian bytes
    /// per handle at 7, 11, 15, 19, 23 and 27. The bytes are written one by one on purpose — a test that
    /// built the frame with the reader's own helpers would only compare the reader with itself.
    /// </summary>
    private static byte[] ClientFrame(params uint[] handles)
    {
        var packet = new byte[PacketLength];

        packet[0] = PacketLength;
        packet[4] = (byte)(PacketId & 0xFF);
        packet[5] = (byte)(PacketId >> 8);

        for (var slot = 0; slot < HandleCount; slot++)
        {
            var handle = slot < handles.Length ? handles[slot] : 0u;
            for (var index = 0; index < HandleSize; index++)
            {
                packet[HandleOffsets[slot] + index] = (byte)(handle >> (8 * index));
            }
        }

        packet[6] = StorageTestHarness.Checksum(packet);
        return packet;
    }

    /// <summary>
    /// A frame of an arbitrary declared length, header and checksum valid: the receive loop reads a frame by
    /// the length its own header announces, so a non-conforming 262 arrives as a buffer of that size.
    /// </summary>
    private static byte[] FrameOfLength(int length)
    {
        var frame = new byte[length];
        Array.Copy(ClientFrame(SixHandles), frame, Math.Min(PacketLength, length));

        if (length >= HeaderSize)
        {
            frame[0] = (byte)length;
            frame[1] = (byte)(length >> 8);
            frame[6] = StorageTestHarness.Checksum(frame);
        }

        return frame;
    }

    private static ushort IdOf(byte[] packet) => BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(4, 2));

    private static TS_SC_RESULT RefusalOf(byte[] packet)
        => new Packet<TS_SC_RESULT>(packet).GetDataStruct<TS_SC_RESULT>();

    // ------------------------------------------------------------------ identity and layout

    [Test]
    public void Ids_AreTheEpic73Ones()
    {
        ((ushort)GamePackets.TM_CS_REPAIR_SOULSTONE).Should().Be(PacketId);

        // rzu remaps the request to 1262 from EPIC_9_6_3 (0x090603) on, above EPIC_7_3 = 0x070300: that id is
        // out of this repository's scope and must stay undeclared. The 7.3 client writes the id 0x106 itself
        // (0x48cf48), so the plain id is the one on the wire.
        Enum.IsDefined(typeof(GamePackets), (ushort)1262).Should().BeFalse(
            "1262 is the 9.6.3 remap of the recharge request and is above EPIC_7_3");
        Enum.IsDefined(typeof(GamePackets), PacketId).Should().BeTrue(
            "an id missing from GamePackets is dropped as undefined before any dispatch");
    }

    [Test]
    public void Layout_IsSixHandleSizeHandlesAfterTheHeaderAndNoCounter()
    {
        // Naming the parts apart means a change of the 7-byte header breaks this test even when the total
        // happens to stay at 31.
        Marshal.SizeOf<Header>().Should().Be(HeaderSize);
        HandleOffsets.Should().Equal(7, 11, 15, 19, 23, 27);
        HandleCount.Should().Be(6);
        HandleSize.Should().Be(sizeof(uint));
        (HeaderSize + HandleCount * HandleSize).Should().Be(PacketLength);
        (HandleOffsets[HandleCount - 1] + HandleSize).Should().Be(PacketLength,
            "the sixth handle ends the frame: nothing follows it, there is no counter and no padding");
    }

    [Test]
    public void ClientFrame_CarriesTheHeaderTheSpecificationPins()
    {
        var packet = ClientFrame(SixHandles);

        packet.Should().HaveCount(PacketLength);
        new Header(packet).Length.Should().Be(PacketLength);
        new Header(packet).ID.Should().Be(PacketId);
        packet[6].Should().Be(StorageTestHarness.Checksum(packet),
            "the checksum is the sum of the first six header bytes");
    }

    // ------------------------------------------------------------------------------- the reader

    [Test]
    public void TryReadRepairSoulstone_ReadsEachSlotAtItsOwnOffset()
    {
        // Asymmetric values: a wrong stride, a two-byte field or a big-endian read changes at least one of
        // them, where six identical handles would hide all three.
        var handles = new uint[] { 0x01020304u, 0x0A0B0C0Du, 0x11223344u, 0x55667788u, 0x99AABBCCu, 0xDDEEFF00u };
        var packet = ClientFrame(handles);

        GameActionPackets.TryReadRepairSoulstone(packet, out var request).Should().BeTrue();

        request.ItemHandles.Should().HaveCount(HandleCount);
        for (var slot = 0; slot < HandleCount; slot++)
        {
            BinaryPrimitives.ReadUInt32LittleEndian(packet.AsSpan(HandleOffsets[slot], 4)).Should().Be(handles[slot],
                $"slot {slot} is written at offset {HandleOffsets[slot]}");
            request.ItemHandles[slot].Should().Be(handles[slot],
                $"the reader must read slot {slot} at offset {HandleOffsets[slot]}");
        }

        request.ItemHandles.Should().Equal(handles);
        request.ItemHandles[0].Should().NotBe(BinaryPrimitives.ReadUInt32BigEndian(packet.AsSpan(HandleOffsets[0], 4)),
            "the fields are little-endian");
    }

    [Test]
    public void TryReadRepairSoulstone_KeepsAnEmptySlotAsZero()
    {
        // Unlike 260, no slot of 262 is a target: the six are one and the same field, so an empty slot must
        // neither be dropped nor renumbered — dropping it would shift every handle behind it.
        var packet = ClientFrame(0u, 0x80000201u, 0u, 0u, 0x80000204u, 0u);

        GameActionPackets.TryReadRepairSoulstone(packet, out var request).Should().BeTrue();

        request.ItemHandles.Should().Equal(0u, 0x80000201u, 0u, 0u, 0x80000204u, 0u);
    }

    [TestCase(0, TestName = "TryReadRepairSoulstone_RefusesAnEmptyFrame")]
    [TestCase(7, TestName = "TryReadRepairSoulstone_RefusesAHeaderOnlyFrame")]
    [TestCase(11, TestName = "TryReadRepairSoulstone_RefusesAFrameWithOneHandleOnly")]
    [TestCase(27, TestName = "TryReadRepairSoulstone_RefusesAFrameMissingItsLastHandle")]
    [TestCase(30, TestName = "TryReadRepairSoulstone_RefusesAFrameOneByteShort")]
    [TestCase(32, TestName = "TryReadRepairSoulstone_RefusesAPaddedFrame")]
    [TestCase(33, TestName = "TryReadRepairSoulstone_RefusesATwoByteOverFrame")]
    public void TryReadRepairSoulstone_AcceptsOnlyThirtyOneBytes(int length)
    {
        // The 7.3 client writes the length 0x1f in hard from its only frame builder (0x48cf53): another
        // length is a malformed frame, not a shorter or padded variant of the same request.
        var packet = FrameOfLength(length);

        GameActionPackets.TryReadRepairSoulstone(packet, out var request).Should().BeFalse();

        request.ItemHandles.Should().BeNull("a refused frame leaves no half-read value behind");
    }

    // ------------------------------------------------------------------------------- the repair

    private const long Stone = 700_100;
    private const long SocketedArmor = 200_100;
    private const uint Jeweller = 9;

    private sealed record Harness(SoulstoneCraftService Service, CharacterEntity Character, ICharacterRepository Repository,
        GameClient Client, StorageTestHarness.FrameConnection Connection, ConnectionInfo Session)
    {
        public ItemEntity Item(uint handle, int endurance, bool socketed = true)
        {
            var item = new ItemEntity
            {
                Id = handle, ItemResourceId = SocketedArmor, Amount = 1, WearInfo = ItemWearType.None, Endurance = endurance,
                SocketItemIds = socketed ? new[] { Stone, Stone, 0L, 0L } : new long[4],
            };
            Character.Items.Add(item);
            return item;
        }

        public Task RepairAsync(params uint[] handles)
        {
            Session.SoulstoneRepairNpc = Jeweller;
            Connection.Sent.Clear();
            return Service.RepairAsync(Client, ClientFrame(handles));
        }

        public ResultCode Code => (ResultCode)RefusalOf(Connection.Sent[^1]).Result;
    }

    /// <summary>The real service and the real store over one character: two stones of ten points in each armour.</summary>
    private static Harness Build(int lak = 1000)
    {
        var character = new CharacterEntity { CharacterName = Character, Items = new List<ItemEntity>() };
        var repository = A.Fake<ICharacterRepository>();
        repository.Holds(Character, character);
        var factory = A.Fake<ICharacterRepositoryFactory>();
        A.CallTo(() => factory.Create()).Returns(repository);
        var items = A.Fake<IItemMatchCatalog>();
        var row = new ItemMatchFields(1, default, default, 1, default)
        {
            Mix = ItemMixFields.Empty with { Endurance = 10 * SoulstoneEndurance.Point },
        };
        ItemMatchFields ignored;
        A.CallTo(() => items.TryGetFields(Stone, out ignored)).Returns(true).AssignsOutAndRefParameters(row);

        var characters = new CharacterService(A.Fake<IStarterItemsRepository>(), factory, new CharacterGate(),
            A.Fake<ILogger<CharacterService>>(), itemTemplates: items);
        var connection = new StorageTestHarness.FrameConnection(Array.Empty<byte>());
        var client = StorageTestHarness.NewGameClient(connection);
        var session = StorageTestHarness.Session(client);
        session.CharacterName = Character;
        session.CharacterHandle = CharacterHandle;
        session.CharacterChaos = lak;
        session.SpawnedNpcIdsByHandle[Jeweller] = 1;
        return new Harness(new SoulstoneCraftService(characters, A.Fake<ISoulstoneCraftCatalog>()), character, repository,
            client, connection, session);
    }

    [Test]
    public async Task A_repair_refills_the_items_and_takes_the_lak_of_their_missing_points()
    {
        var harness = Build();
        var worn = harness.Item(0x201, 0);
        var used = harness.Item(0x202, 15 * SoulstoneEndurance.Point);

        await harness.RepairAsync(0u, 0x201u, 0u, 0x202u);

        harness.Code.Should().Be(ResultCode.Success);
        worn.Endurance.Should().Be(20 * SoulstoneEndurance.Point);
        used.Endurance.Should().Be(20 * SoulstoneEndurance.Point);
        harness.Session.CharacterChaos.Should().Be(1000 - 30, "25 points at 1.2 lak");
        harness.Connection.Sent.Select(IdOf).Should().Contain((ushort)GamePackets.TM_SC_INVENTORY);
    }

    [Test]
    public async Task An_item_named_twice_is_paid_once()
    {
        var harness = Build();
        var item = harness.Item(0x201, 0);

        await harness.RepairAsync(0x201u, 0x201u, 0x201u, 0x201u, 0x201u, 0x201u);

        item.Endurance.Should().Be(20 * SoulstoneEndurance.Point);
        harness.Session.CharacterChaos.Should().Be(1000 - 24, "the official charged every mention of the same item");
    }

    [Test]
    public async Task The_window_serves_one_request_and_only_in_front_of_the_jeweller()
    {
        var harness = Build();
        var item = harness.Item(0x201, 0);

        await harness.Service.RepairAsync(harness.Client, ClientFrame(0x201u));
        harness.Connection.Sent.Should().BeEmpty("no window was opened");

        harness.Session.SoulstoneRepairNpc = Jeweller;
        harness.Session.SpawnedNpcIdsByHandle.Clear();
        await harness.Service.RepairAsync(harness.Client, ClientFrame(0x201u));
        harness.Connection.Sent.Should().BeEmpty("the player walked away");
        item.Endurance.Should().Be(0);

        harness.Session.SpawnedNpcIdsByHandle[Jeweller] = 1;
        await harness.RepairAsync(0x201u);
        item.Endurance = 0;
        harness.Connection.Sent.Clear();
        await harness.Service.RepairAsync(harness.Client, ClientFrame(0x201u));
        harness.Connection.Sent.Should().BeEmpty("the window closed with the first request");
        harness.Session.CharacterChaos.Should().Be(1000 - 24);
    }

    [Test]
    public async Task What_cannot_be_repaired_costs_nothing()
    {
        var harness = Build();
        harness.Item(0x201, 0);
        harness.Item(0x202, 0, socketed: false);
        harness.Item(0x203, 20 * SoulstoneEndurance.Point);
        harness.Item(0x204, 0).Flag = (ItemFlag)(1 << (int)ItemFlag.Failed);

        foreach (var (handles, code) in new (uint[], ResultCode)[]
                 {
                     (new[] { 0x201u, 0x999u }, ResultCode.NotExist),
                     (new[] { 0x201u, 0x202u }, ResultCode.NotActable),
                     (new[] { 0x201u, 0x203u }, ResultCode.NotActable),
                     (new[] { 0x204u }, ResultCode.NotActable),
                     (Array.Empty<uint>(), ResultCode.NotActable),
                 })
        {
            await harness.RepairAsync(handles);
            harness.Connection.Sent.Should().ContainSingle();
            harness.Code.Should().Be(code);
        }

        harness.Session.CharacterChaos.Should().Be(1000);
        harness.Character.Items.First().Endurance.Should().Be(0);
        A.CallTo(() => harness.Repository.SaveChangesAsync()).MustNotHaveHappened();
    }

    [Test]
    public async Task Short_of_lak_one_item_is_repaired_for_what_there_is_and_several_are_refused()
    {
        var harness = Build(lak: 12);
        var item = harness.Item(0x201, 0);
        harness.Item(0x202, 0);

        await harness.RepairAsync(0x201u, 0x202u);
        harness.Code.Should().Be(ResultCode.NotEnoughMoney);
        harness.Session.CharacterChaos.Should().Be(12);

        await harness.RepairAsync(0x201u);
        harness.Code.Should().Be(ResultCode.Success);
        item.Endurance.Should().Be(10 * SoulstoneEndurance.Point);
        harness.Session.CharacterChaos.Should().Be(0);

        await harness.RepairAsync(0x201u);
        harness.Code.Should().Be(ResultCode.NotEnoughMoney);
    }

    [Test]
    public async Task The_lak_comes_back_when_the_repair_is_not_written()
    {
        var harness = Build();
        harness.Item(0x201, 0);
        A.CallTo(() => harness.Repository.SaveChangesAsync()).ThrowsAsync(new InvalidOperationException("no database"));

        await harness.RepairAsync(0x201u);

        harness.Code.Should().Be(ResultCode.DBError);
        harness.Session.CharacterChaos.Should().Be(1000);
    }

    // ------------------------------------------------------------------- the receive loop

    private static (GameClient Client, StorageTestHarness.FrameConnection Connection) Receiver(byte[] stream)
    {
        var connection = new StorageTestHarness.FrameConnection(stream);
        var client = StorageTestHarness.NewGameClient(connection);
        StorageTestHarness.Session(client).CharacterHandle = CharacterHandle;
        return (client, connection);
    }

    [TestCase(7)]
    [TestCase(30)]
    [TestCase(31)]
    [TestCase(32)]
    public void OnDataReceived_ConsumesThePacketWhateverItsLength(int length)
    {
        var frame = FrameOfLength(length);
        var (client, connection) = Receiver(frame);

        var receive = () => client.OnDataReceived(frame.Length);

        receive.Should().NotThrow("262 is defined and dispatched together");
        connection.BytesAvailable.Should().Be(0, "the whole frame was consumed");
    }

    [Test]
    public void OnDataReceived_KeepsTheLoopInStepOnAFrameCoalescedWithAnotherOne()
    {
        var keepalive = new byte[HeaderSize];
        keepalive[0] = HeaderSize;
        BinaryPrimitives.WriteUInt16LittleEndian(keepalive.AsSpan(4, 2), (ushort)GamePackets.TM_NONE);
        keepalive[6] = StorageTestHarness.Checksum(keepalive);

        var stream = ClientFrame(SixHandles).Concat(keepalive).ToArray();
        var (client, connection) = Receiver(stream);

        var receive = () => client.OnDataReceived(stream.Length);

        receive.Should().NotThrow();
        connection.BytesAvailable.Should().Be(0, "the frame behind the request was consumed too");
    }
}
