using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using FluentAssertions;
using Navislamia.Game.Maps;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services;

namespace Tests.Game;

/// <summary>
/// <c>TM_CS_ENTER_EVENT_AREA</c> (15) and <c>TM_CS_LEAVE_EVENT_AREA</c> (16). The packet is a hint
/// and the polygon is the authority, so the offsets and the decision table are pinned separately.
/// </summary>
[TestFixture]
public class EventAreaPacketTests
{
    private const int EnterPacketId = 15;
    private const int LeavePacketId = 16;

    [Test]
    public void EventAreaPackets_UseTheIdsTheClientSendsIn73()
    {
        ((ushort)GamePackets.TM_CS_ENTER_EVENT_AREA).Should().Be(EnterPacketId);
        ((ushort)GamePackets.TM_CS_LEAVE_EVENT_AREA).Should().Be(LeavePacketId);
    }

    [Test]
    public void GamePacketIds_StayUniqueWithTheEventAreaMembers()
    {
        Enum.GetValues<GamePackets>().Select(packet => (ushort)packet).Should().OnlyHaveUniqueItems();
    }

    [TestCase(EnterPacketId)]
    [TestCase(LeavePacketId)]
    public void EventAreaRequest_ReadsTheAreaIdAtOffsetSevenAndTheAreaIndexAtOffsetEleven(int packetId)
    {
        // Hand written 15 byte frame, no helper: Length (0..3), ID (4..5), Checksum (6),
        // event_area_id (7..10), area_index (11..14).
        var packet = new byte[]
        {
            15, 0, 0, 0,
            (byte)packetId, 0,
            0x00,
            0x04, 0x03, 0x02, 0x01,
            0x08, 0x07, 0x06, 0x05
        };

        GameEventAreaPackets.PacketLength.Should().Be(15);
        GameEventAreaPackets.TryReadEventAreaRequest(packet, out var request).Should().BeTrue();
        request.EventAreaId.Should().Be(0x01020304, "event_area_id is a little endian int32 at offset 7");
        request.AreaIndex.Should().Be(0x05060708, "area_index is a little endian int32 at offset 11");
    }

    [TestCase(7)]
    [TestCase(14)]
    [TestCase(16)]
    public void EventAreaRequest_RejectsAnyLengthOtherThanFifteen(int length)
    {
        var packet = new byte[length];

        GameEventAreaPackets.TryReadEventAreaRequest(packet, out var request).Should().BeFalse();
        request.Should().Be(default(GameEventAreaPackets.EventAreaRequest));
    }
}

[TestFixture]
public class EventAreaRulesTests
{
    [TestCase(true, true, true, EventAreaTransition.None)]
    [TestCase(true, true, false, EventAreaTransition.Entered)]
    [TestCase(true, false, true, EventAreaTransition.Ignored)]
    [TestCase(true, false, false, EventAreaTransition.Ignored)]
    [TestCase(false, false, true, EventAreaTransition.Left)]
    [TestCase(false, false, false, EventAreaTransition.None)]
    [TestCase(false, true, true, EventAreaTransition.Ignored)]
    [TestCase(false, true, false, EventAreaTransition.Ignored)]
    public void Resolve_OnlyMovesTheSessionWhenTheClaimIsVerified(bool isEnter, bool inside, bool isCurrentArea,
        EventAreaTransition expected)
    {
        EventAreaRules.Resolve(isEnter, inside, isCurrentArea).Should().Be(expected);
    }
}

[TestFixture]
public class EventAreaServiceTests
{
    private const int AreaId = 7;
    private const int OtherAreaId = 9;
    private const string ClientTag = "Game Client @test";

    private static readonly PointF[] Square =
    {
        new(0f, 0f), new(100f, 0f), new(100f, 100f), new(0f, 100f)
    };

    private static readonly PointF[] FarSquare =
    {
        new(1000f, 1000f), new(1100f, 1000f), new(1100f, 1100f), new(1000f, 1100f)
    };

    private EventAreaService _service;

    [SetUp]
    public void SetUp() =>
        _service = new EventAreaService(new FakeMapService(new EventAreaInfo(AreaId, Square)));

    [Test]
    public void EnterPacket_InsideThePolygon_MarksTheAreaCurrent()
    {
        var session = Session(50f, 50f);

        _service.HandlePacket(session, ClientTag, Packet(15, AreaId, 0), isEnter: true).Should().BeTrue();
        session.CurrentEventAreaId.Should().Be(AreaId);
    }

    [Test]
    public void EnterPacket_Twice_ChangesNothingTheSecondTime()
    {
        var session = Session(50f, 50f);

        _service.HandlePacket(session, ClientTag, Packet(15, AreaId, 0), isEnter: true).Should().BeTrue();
        _service.HandlePacket(session, ClientTag, Packet(15, AreaId, 0), isEnter: true).Should().BeFalse(
            "the session is already in that area, entering again is not a transition");
        session.CurrentEventAreaId.Should().Be(AreaId);
    }

    [Test]
    public void EnterPacket_FromOutsideThePolygon_IsIgnored()
    {
        var session = Session(500f, 500f);

        _service.HandlePacket(session, ClientTag, Packet(15, AreaId, 0), isEnter: true).Should().BeFalse(
            "the client claim contradicts the position the server holds");
        session.CurrentEventAreaId.Should().Be(0);
    }

    [Test]
    public void EnterPacket_ForAnAreaTheMapDoesNotHave_IsIgnored()
    {
        var session = Session(50f, 50f);

        _service.HandlePacket(session, ClientTag, Packet(15, 4242, 0), isEnter: true).Should().BeFalse();
        session.CurrentEventAreaId.Should().Be(0);
    }

    [Test]
    public void EnterPacket_WithAFourteenByteFrame_IsIgnored()
    {
        var session = Session(50f, 50f);
        var packet = new byte[14];

        _service.HandlePacket(session, ClientTag, packet, isEnter: true).Should().BeFalse();
        session.CurrentEventAreaId.Should().Be(0);
    }

    [Test]
    public void LeavePacket_TheCurrentAreaFromOutside_ClearsIt()
    {
        var session = Session(50f, 50f);
        _service.HandlePacket(session, ClientTag, Packet(15, AreaId, 0), isEnter: true);

        session.X = 500f;
        session.Y = 500f;

        _service.HandlePacket(session, ClientTag, Packet(16, AreaId, 0), isEnter: false).Should().BeTrue();
        session.CurrentEventAreaId.Should().Be(0);
    }

    [Test]
    public void LeavePacket_WhileStillInsideThePolygon_IsIgnored()
    {
        var session = Session(50f, 50f);
        _service.HandlePacket(session, ClientTag, Packet(15, AreaId, 0), isEnter: true);

        _service.HandlePacket(session, ClientTag, Packet(16, AreaId, 0), isEnter: false).Should().BeFalse(
            "the server position is still inside the area");
        session.CurrentEventAreaId.Should().Be(AreaId);
    }

    [Test]
    public void LeavePacket_WithoutACurrentArea_ChangesNothing()
    {
        var session = Session(500f, 500f);

        _service.HandlePacket(session, ClientTag, Packet(16, AreaId, 0), isEnter: false).Should().BeFalse();
        session.CurrentEventAreaId.Should().Be(0);
    }

    [Test]
    public void Refresh_EntersTheAreaWithNoClientPacket()
    {
        var session = Session(50f, 50f);

        _service.Refresh(session, ClientTag).Should().BeTrue();
        session.CurrentEventAreaId.Should().Be(AreaId);

        _service.Refresh(session, ClientTag).Should().BeFalse("the area is already current");
    }

    [Test]
    public void Refresh_LeavesTheAreaWhenThePositionMovesOut()
    {
        var session = Session(50f, 50f);
        _service.Refresh(session, ClientTag);

        session.X = 500f;
        session.Y = 500f;

        _service.Refresh(session, ClientTag).Should().BeTrue();
        session.CurrentEventAreaId.Should().Be(0);
    }

    [Test]
    public void Refresh_OutsideEveryArea_ChangesNothingWhenNoAreaIsCurrent()
    {
        var session = Session(500f, 500f);

        _service.Refresh(session, ClientTag).Should().BeFalse();
        session.CurrentEventAreaId.Should().Be(0);
    }

    [Test]
    public void Refresh_SwitchesToTheAreaContainingTheNewPosition()
    {
        var service = new EventAreaService(new FakeMapService(
            new EventAreaInfo(AreaId, Square), new EventAreaInfo(OtherAreaId, FarSquare)));
        var session = Session(50f, 50f);

        service.Refresh(session, ClientTag).Should().BeTrue();
        session.CurrentEventAreaId.Should().Be(AreaId);

        session.X = 1050f;
        session.Y = 1050f;

        service.Refresh(session, ClientTag).Should().BeTrue();
        session.CurrentEventAreaId.Should().Be(OtherAreaId);
    }

    // Areas are found through a grid of 2048-unit cells now; these pin what the grid must not change.

    [Test]
    public void Refresh_OverlappingAreas_StillPicksTheFirstLoaded()
    {
        // One area far too large to index (checked everywhere) and one small, indexed area, both
        // containing the point: the first in load order wins, whichever list it comes from.
        var huge = new EventAreaInfo(OtherAreaId, new PointF[]
        {
            new(-50000f, -50000f), new(50000f, -50000f), new(50000f, 50000f), new(-50000f, 50000f)
        });

        var hugeFirst = new EventAreaService(new FakeMapService(huge, new EventAreaInfo(AreaId, Square)));
        var session = Session(50f, 50f);
        hugeFirst.Refresh(session, ClientTag).Should().BeTrue();
        session.CurrentEventAreaId.Should().Be(OtherAreaId);

        var smallFirst = new EventAreaService(new FakeMapService(new EventAreaInfo(AreaId, Square), huge));
        session = Session(50f, 50f);
        smallFirst.Refresh(session, ClientTag).Should().BeTrue();
        session.CurrentEventAreaId.Should().Be(AreaId);
    }

    [Test]
    public void Refresh_FindsAnAreaFromEveryCellItsBoxCrosses()
    {
        // Spans cells (0, 0) to (1, 1); the point is in (1, 1), away from the area's first vertex.
        var spanning = new EventAreaInfo(AreaId, new PointF[]
        {
            new(1500f, 1500f), new(2600f, 1500f), new(2600f, 2600f), new(1500f, 2600f)
        });
        var service = new EventAreaService(new FakeMapService(spanning));

        var session = Session(2500f, 2500f);
        service.Refresh(session, ClientTag).Should().BeTrue();
        session.CurrentEventAreaId.Should().Be(AreaId);

        session = Session(-10f, 2500f);
        service.Refresh(session, ClientTag).Should().BeFalse();
    }

    [Test]
    public void Refresh_FarFromTheLoadedArea_ReportsALeave()
    {
        // The format carries no map, so a session that jumps to another map is treated as leaving the
        // area: nothing in the packet or in EventAreaInfo tells the two maps apart (NON ETABLI 6).
        var session = Session(50f, 50f);
        _service.HandlePacket(session, ClientTag, Packet(15, AreaId, 0), isEnter: true);

        session.X = 1050f;
        session.Y = 1050f;

        _service.Refresh(session, ClientTag).Should().BeTrue();
        session.CurrentEventAreaId.Should().Be(0);
    }

    private static ConnectionInfo Session(float x, float y) => new() { X = x, Y = y };

    private static byte[] Packet(int packetId, int eventAreaId, int areaIndex)
    {
        var packet = new byte[GameEventAreaPackets.PacketLength];

        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(0, 4), GameEventAreaPackets.PacketLength);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(4, 2), (ushort)packetId);

        byte checksum = 0;
        for (var i = 0; i < 6; i++) checksum += packet[i];
        packet[6] = checksum;

        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(7, 4), eventAreaId);
        BinaryPrimitives.WriteInt32LittleEndian(packet.AsSpan(11, 4), areaIndex);

        return packet;
    }

    private sealed class FakeMapService : IMapService
    {
        private readonly Dictionary<int, EventAreaInfo> _areas = new();

        public FakeMapService(params EventAreaInfo[] areas)
        {
            foreach (var area in areas)
            {
                _areas[area.Id] = area;
            }
        }

        public void Start(string directory) { }
        public int GetLocationId(float x, float y) => 0;

        public bool TryGetEventArea(int eventAreaId, int areaIndex, out EventAreaInfo eventArea)
        {
            eventArea = null!;
            return areaIndex == 0 && _areas.TryGetValue(eventAreaId, out eventArea!);
        }

        public EventAreaInfo[] GetEventAreas() => _areas.Values.ToArray();
    }
}

[TestFixture]
public class EventAreaContainmentTests
{
    private static readonly PointF[] Square =
    {
        new(0f, 0f), new(100f, 0f), new(100f, 100f), new(0f, 100f)
    };

    [Test]
    public void IsIncluded_AnswersWhetherAPointIsInsideThePolygon()
    {
        var area = new EventAreaInfo(1, Square);

        area.Area.IsIncluded(50f, 50f).Should().BeTrue();
        area.Area.IsIncluded(10f, 90f).Should().BeTrue();
        area.Area.IsIncluded(500f, 50f).Should().BeFalse();
        area.Area.IsIncluded(50f, 500f).Should().BeFalse();
        area.Area.IsIncluded(-50f, 50f).Should().BeFalse();
    }

    [Test]
    public void IsIncluded_ExactlyOnACorner_AnswersOutside()
    {
        var area = new EventAreaInfo(1, Square);

        area.Area.IsIncluded(0f, 0f).Should().BeFalse();
    }

    [Test]
    public void IsIncluded_OnAPolygonWithLessThanThreePoints_IsAlwaysFalse()
    {
        // A refused polygon keeps no point and answers false: a malformed .nfe area can never be entered.
        var area = new EventAreaInfo(1, new[] { new PointF(0f, 0f), new PointF(100f, 100f) });

        area.Area.Count.Should().Be(0);
        area.Area.IsIncluded(50f, 50f).Should().BeFalse();
    }

    [Test]
    public void A_polygon_that_crosses_itself_is_refused()
    {
        var bowTie = new PolygonF(new PointF[] { new(0f, 0f), new(100f, 100f), new(100f, 0f), new(0f, 100f) });

        bowTie.Count.Should().Be(0);
        bowTie.IsIncluded(75f, 50f).Should().BeFalse();
    }

    [Test]
    public void The_side_an_edge_lies_on_decides_in_a_hollow_polygon()
    {
        // A "U": the point between its two arms is within the box and outside the polygon.
        var hollow = new PolygonF(new PointF[]
        {
            new(0f, 0f), new(30f, 0f), new(30f, 60f), new(70f, 60f), new(70f, 0f), new(100f, 0f), new(100f, 100f), new(0f, 100f)
        });

        hollow.IsIncluded(50f, 30f).Should().BeFalse();
        hollow.IsIncluded(15f, 30f).Should().BeTrue();
        hollow.IsIncluded(85f, 30f).Should().BeTrue();
        hollow.IsIncluded(50f, 60f).Should().BeTrue("the bottom of the hollow belongs to the polygon");
        hollow.IsIncluded(50f, 80f).Should().BeTrue();
    }
}
