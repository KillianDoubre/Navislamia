using System;
using System.Buffers.Binary;
using System.Text;
using System.Linq;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Services.GmCommands;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Services;

namespace Tests.Game;

[TestFixture]
public class ChatRoutingTests
{
    [TestCase(ChatType.Normal, 100f, true)]
    [TestCase(ChatType.Normal, 1000f, false)]
    [TestCase(ChatType.Yell, 7000f, true)]
    [TestCase(ChatType.Yell, 7500f, false)]
    [TestCase(ChatType.Advertisement, 1000f, true)]
    [TestCase(ChatType.Global, 1000f, true)]
    [TestCase(ChatType.Whisper, 1000f, true)]
    public void RoutesToTheIntendedPlayer(ChatType type, float distance, bool reachesPeer)
    {
        var visibility = new PlayerVisibilityService(A.Fake<ILogger<PlayerVisibilityService>>());
        var frame = Request(type, "hello", type == ChatType.Whisper ? "Target" : "");
        var senderConnection = new StorageTestHarness.FrameConnection(frame);
        var peerConnection = new StorageTestHarness.FrameConnection(Array.Empty<byte>());
        var sender = StorageTestHarness.NewGameClient(senderConnection, playerVisibilityService: visibility);
        var peer = StorageTestHarness.NewGameClient(peerConnection, playerVisibilityService: visibility);
        StorageTestHarness.Session(sender).CharacterHandle = 1;
        StorageTestHarness.Session(sender).CharacterName = "Sender";
        StorageTestHarness.Session(peer).CharacterHandle = 2;
        StorageTestHarness.Session(peer).CharacterName = "Target";
        StorageTestHarness.Session(peer).X = StorageTestHarness.Session(peer).DestinationX = distance;
        visibility.Registry.Register(1, sender);
        visibility.Registry.Register(2, peer);
        visibility.Index.Add(new PlayerPresence(1, new PlayerAppearance(), 0, 0, 0, 0));
        visibility.Index.Add(new PlayerPresence(2, new PlayerAppearance(), 0, distance, 0, 0));

        sender.OnDataReceived(frame.Length);

        senderConnection.Sent.Should().ContainSingle();
        peerConnection.Sent.Count.Should().Be(reachesPeer ? 1 : 0);
    }

    /// <summary>An unknown type, or one only the server writes, is said to nobody, the speaker included.</summary>
    [TestCase((ChatType)0x14)]
    [TestCase((ChatType)0x64)]
    public void A_line_of_the_server_s_own_types_goes_nowhere(ChatType type)
    {
        var visibility = new PlayerVisibilityService(A.Fake<ILogger<PlayerVisibilityService>>());
        var frame = Request(type, "KICK|x|y|");
        var connection = new StorageTestHarness.FrameConnection(frame);
        var sender = StorageTestHarness.NewGameClient(connection, playerVisibilityService: visibility);
        StorageTestHarness.Session(sender).CharacterHandle = 1;
        visibility.Registry.Register(1, sender);

        sender.OnDataReceived(frame.Length);

        connection.Sent.Should().BeEmpty();
    }

    [Test]
    public void The_marks_of_the_client_s_markup_are_shown_as_text()
    {
        var frame = Request(ChatType.Normal, "<b>hi");
        var connection = new StorageTestHarness.FrameConnection(frame);
        var sender = StorageTestHarness.NewGameClient(connection);
        StorageTestHarness.Session(sender).CharacterHandle = 1;

        sender.OnDataReceived(frame.Length);

        Encoding.ASCII.GetString(connection.Sent.Single()[13..^1]).Should().Be("(b)hi");
    }

    [TestCase(ChatType.Global, 80, ChatType.Gm)]
    [TestCase(ChatType.Global, 100, ChatType.Gm)]
    [TestCase(ChatType.Global, 50, ChatType.Global)]
    [TestCase(ChatType.Whisper, 80, ChatType.GmWhisper)]
    [TestCase(ChatType.Whisper, 50, ChatType.Whisper)]
    public void A_game_master_speaks_on_the_gm_chat_types(ChatType type, int permission, ChatType delivered)
    {
        var visibility = new PlayerVisibilityService(A.Fake<ILogger<PlayerVisibilityService>>());
        var frame = Request(type, "hello", type == ChatType.Whisper ? "Target" : "");
        var senderConnection = new StorageTestHarness.FrameConnection(frame);
        var peerConnection = new StorageTestHarness.FrameConnection(Array.Empty<byte>());
        var sender = StorageTestHarness.NewGameClient(senderConnection, playerVisibilityService: visibility);
        var peer = StorageTestHarness.NewGameClient(peerConnection, playerVisibilityService: visibility);
        StorageTestHarness.Session(sender).CharacterHandle = 1;
        StorageTestHarness.Session(sender).CharacterName = "Sender";
        StorageTestHarness.Session(sender).CharacterPermission = permission;
        StorageTestHarness.Session(peer).CharacterHandle = 2;
        StorageTestHarness.Session(peer).CharacterName = "Target";
        visibility.Registry.Register(1, sender);
        visibility.Registry.Register(2, peer);

        sender.OnDataReceived(frame.Length);

        peerConnection.Sent.Should().ContainSingle().Which[30].Should().Be((byte)delivered);
    }

    [TestCase(80, true)]
    [TestCase(100, true)]
    [TestCase(50, false)]
    [TestCase(0, false)]
    public void A_game_master_wears_the_gm_status_bit(int permission, bool gm)
    {
        var info = new ConnectionInfo { CharacterPermission = permission };
        ((Navislamia.Game.Network.Packets.Game.ActorStatus.ForPlayer(info) & CreatureStatus.PlayerGm) != 0)
            .Should().Be(gm);
    }

    [Test]
    public void PartyMessageOnlyReachesMembers()
    {
        var visibility = new PlayerVisibilityService(A.Fake<ILogger<PlayerVisibilityService>>());
        var frame = Request(ChatType.Party, "party");
        var senderConnection = new StorageTestHarness.FrameConnection(frame);
        var peerConnection = new StorageTestHarness.FrameConnection(Array.Empty<byte>());
        var sender = StorageTestHarness.NewGameClient(senderConnection, playerVisibilityService: visibility);
        var peer = StorageTestHarness.NewGameClient(peerConnection, playerVisibilityService: visibility);
        StorageTestHarness.Session(sender).CharacterHandle = 1;
        StorageTestHarness.Session(sender).CharacterName = "Sender";
        StorageTestHarness.Session(sender).PartyId = 5;
        StorageTestHarness.Session(peer).CharacterHandle = 2;
        StorageTestHarness.Session(peer).CharacterName = "Target";
        StorageTestHarness.Session(peer).PartyId = 6;
        visibility.Registry.Register(1, sender);
        visibility.Registry.Register(2, peer);

        sender.OnDataReceived(frame.Length);

        senderConnection.Sent.Should().ContainSingle();
        peerConnection.Sent.Should().BeEmpty();
    }

    [TestCase("Target", ResultCode.Success, 1)]
    [TestCase("Nobody", ResultCode.NotExist, 0)]
    public void WhisperAnswersTheSenderWithAResultAndIgnoresTheRequestId(string target, ResultCode expected,
        int reachesPeer)
    {
        var visibility = new PlayerVisibilityService(A.Fake<ILogger<PlayerVisibilityService>>());
        var frame = Request(ChatType.Whisper, "psst", target, requestId: 0x41);
        var senderConnection = new StorageTestHarness.FrameConnection(frame);
        var peerConnection = new StorageTestHarness.FrameConnection(Array.Empty<byte>());
        var sender = StorageTestHarness.NewGameClient(senderConnection, playerVisibilityService: visibility);
        var peer = StorageTestHarness.NewGameClient(peerConnection, playerVisibilityService: visibility);
        StorageTestHarness.Session(sender).CharacterHandle = 1;
        StorageTestHarness.Session(sender).CharacterName = "Sender";
        StorageTestHarness.Session(peer).CharacterHandle = 2;
        StorageTestHarness.Session(peer).CharacterName = "Target";
        visibility.Registry.Register(1, sender);
        visibility.Registry.Register(2, peer);

        sender.OnDataReceived(frame.Length);

        // The sender is answered on the chat request (NGemity onChatRequest), never echoed the line.
        var result = senderConnection.Sent.Should().ContainSingle().Subject;
        BinaryPrimitives.ReadUInt16LittleEndian(result.AsSpan(4, 2)).Should().Be((ushort)GamePackets.TM_SC_RESULT);
        BinaryPrimitives.ReadUInt16LittleEndian(result.AsSpan(7, 2)).Should().Be((ushort)GamePackets.TM_CS_CHAT_REQUEST);
        BinaryPrimitives.ReadUInt16LittleEndian(result.AsSpan(9, 2)).Should().Be((ushort)expected);
        peerConnection.Sent.Count.Should().Be(reachesPeer);
    }

    [Test]
    public void APartyCommandGoesToThePartyServiceNotToTheGmCommands()
    {
        var visibility = new PlayerVisibilityService(A.Fake<ILogger<PlayerVisibilityService>>());
        var commands = A.Fake<IGmCommandService>();
        var frame = Request(ChatType.Normal, "/pcreate Wolves");
        var connection = new StorageTestHarness.FrameConnection(frame);
        var client = StorageTestHarness.NewGameClient(connection, gmCommandService: commands,
            playerVisibilityService: visibility);
        StorageTestHarness.Session(client).CharacterHandle = 1;
        StorageTestHarness.Session(client).CharacterName = "Ana";
        visibility.Registry.Register(1, client);

        client.OnDataReceived(frame.Length);

        A.CallTo(() => commands.HandleAsync(A<GameClient>._, A<string>._, A<System.Collections.Generic.IEnumerable<GameClient>>._))
            .MustNotHaveHappened();
        var create = connection.Sent.First();
        create[30].Should().Be((byte)ChatType.PartySystem);
        Encoding.ASCII.GetString(create, 31, 20).Should().Be("CREATE|Wolves|Ana|0|");
    }

    private static byte[] Request(ChatType type, string text, string target = "", byte requestId = 0)
    {
        var message = Encoding.ASCII.GetBytes(text + "\0");
        var frame = new byte[31 + message.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(0, 4), (uint)frame.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(4, 2), (ushort)GamePackets.TM_CS_CHAT_REQUEST);
        frame[6] = StorageTestHarness.Checksum(frame);
        Encoding.ASCII.GetBytes(target).CopyTo(frame, 7);
        frame[28] = requestId;
        frame[29] = (byte)message.Length;
        frame[30] = (byte)type;
        message.CopyTo(frame, 31);
        return frame;
    }
}
