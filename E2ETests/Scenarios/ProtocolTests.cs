using System.Text;
using Navislamia.Game.Network.Packets.Enums;

namespace Navislamia.E2ETests.Scenarios;

/// <summary>The small packets of the client, and what the server does with the frames no client would send.</summary>
public sealed class ProtocolTests : Scenario
{
    /// <summary>Ids that end the session by themselves: leaving the world is their job.</summary>
    private static readonly ushort[] Leaving = { 1, 23, 25, 26, 27, 2001, 2005 };

    /// <summary>A mix no client can write: the official server flags the account and closes the connection (<c>onMix</c>).</summary>
    private const ushort ForgedMix = (ushort)GamePackets.TM_CS_MIX;

    private static readonly GamePackets[] FromClient = Enum.GetValues<GamePackets>()
        .Where(p => p.ToString().StartsWith("TM_CS_") || p is GamePackets.TM_TRADE or GamePackets.TM_EQUIP_SUMMON)
        .Where(p => !Leaving.Contains((ushort)p)).Distinct().ToArray();

    /// <summary>
    /// Every packet of the client, empty, truncated, full of zeros, full of ones and full of noise: the server refuses or
    /// ignores each one, keeps the connection and its receive loop, and never throws (<c>ServerLogTests</c>). The mix alone,
    /// which comes last, ends the connection.
    /// </summary>
    [Test]
    public async Task No_frame_of_any_length_or_content_breaks_the_session([Values(0, 1, 5, 17, 60, 400)] int length,
        [Values((byte)0, (byte)0xFF, (byte)7)] byte content)
    {
        var player = await EnterAsync();
        var noise = new Random(length * 31 + content);
        foreach (var packet in FromClient.Where(p => (ushort)p != ForgedMix)) player.Send((ushort)packet, Body());

        // The answers of the asynchronous handlers, then a sign of life.
        await player.SettleAsync();
        player.Connected.Should().BeTrue(player.Describe());
        (await player.CommandAsync("/position")).Should().NotBeEmpty();

        player.Send(ForgedMix, Body());
        await player.UntilAsync(() => !player.Connected, "the end of who forges a mix");

        byte[] Body()
        {
            var body = new byte[length];
            if (content == 7) noise.NextBytes(body);
            else Array.Fill(body, content);
            return body;
        }
    }

    /// <summary>What only a server says, and what nobody ever said: read, thrown away, and never repeated to anybody.</summary>
    [Test]
    public async Task A_client_that_speaks_like_the_server_is_not_heard([Values(0, 4, 60)] int length)
    {
        var (liar, other) = (await EnterAsync(), await EnterAsync());
        var known = Enum.GetValues<GamePackets>().Select(p => (ushort)p).ToHashSet();
        var said = Enum.GetValues<GamePackets>().Except(FromClient).Select(p => (ushort)p).Where(p => !Leaving.Contains(p))
            .Concat(Enumerable.Range(1, 12_000).Select(p => (ushort)p).Where(p => !known.Contains(p) && p % 37 == 0)).Distinct().ToArray();
        // One length at a time: the three together are more than a client may say in five seconds (FrameBudget).
        said.Should().HaveCountGreaterThan(300);
        Player.MarkAll(liar, other);
        foreach (var id in said) liar.Send(id, new byte[length]);

        await liar.SettleAsync();
        liar.Connected.Should().BeTrue(liar.Describe());
        (await other.CommandAsync("/position")).Should().NotBeNull();
    }

    /// <summary>A real client says some ten things a second: whoever says hundreds of them is shown out, alone.</summary>
    [Test]
    public async Task A_client_that_never_stops_talking_is_shown_out()
    {
        var (noisy, other) = (await EnterAsync(), await EnterAsync());
        for (var i = 0; i < 1_000 && noisy.Connected; i++) noisy.Send((ushort)GamePackets.TM_CS_TARGETING, new byte[4]);

        await noisy.UntilAsync(() => !noisy.Connected, "the end of the connection");
        (await other.CommandAsync("/position")).Should().NotBeNull();
    }

    /// <summary>The same storm at the character selection, where no character stands behind the handlers.</summary>
    [Test]
    public async Task A_player_without_a_character_can_ask_nothing([Values(0, 8, 60)] int length)
    {
        var player = await LobbyAsync();
        foreach (var packet in FromClient)
        {
            if ((ushort)packet is 2002 or 2003) continue;
            player.Send((ushort)packet, new byte[length]);
        }

        await player.SettleAsync();
        player.Connected.Should().BeTrue(player.Describe());
        (await player.CharacterListAsync()).Should().BeEmpty();
    }

    [Test]
    public async Task The_region_the_location_and_its_weather_are_told()
    {
        var player = await EnterAsync(new Setup { At = Places.DevaTown });
        player.Send(550, 7405f, 6340f);
        var region = await player.ExpectAsync(11);
        (region.I32(7), region.I32(11)).Should().Be((41, 35), "regions of 180 units, truncated");

        player.Send(900, 7405f, 6340f);
        var location = (await player.ExpectAsync(901)).I32(11);
        location.Should().BeGreaterThan(0, "the town is a location");
        player.Send(903, (uint)location);
        (await player.ExpectAsync(902)).I32(7).Should().Be(location);
        player.Send(903, 999_999u);
        await player.ExpectNothingAsync(902, what: "the weather of nowhere");
    }

    [Test]
    public async Task The_key_bindings_and_the_hidden_equipment_are_kept()
    {
        var player = await EnterAsync();
        var bindings = "QS2=0,1,2|KMT=77|CHAT=1";
        player.Send(508, new Text("client_info", 16), Encoding.ASCII.GetBytes(bindings), (byte)0);
        player.Send(221, 0x40u);
        (await player.ExpectAsync(222, what: "the hidden equipment")).U32(11).Should().Be(0x40);
        player.Send(508, new Text("permission", 16), "100"u8.ToArray(), (byte)0);
        await player.SettleAsync();

        await player.ReconnectAsync();
        var kept = player.Everything(507).Last(f => f.Ascii(12, 16) == "client_info");
        Encoding.ASCII.GetString(kept).Should().Contain(bindings);
        player.Everything(222).Last().U32(11).Should().Be(0x40);
        (await player.CommandAsync("/item 602001 1")).Should().StartWith("Unknown command", "a client grants itself nothing");
    }

    /// <summary>The frames the server reads and leaves without an answer, on purpose.</summary>
    [Test]
    public async Task The_silent_frames_stay_silent()
    {
        var player = await EnterAsync();
        foreach (var (id, size) in new[] { (54, 402), (57, 4), (59, 128), (60, 3), (450, 0), (13, 8), (517, 4), (15, 8), (16, 8), (604, 4), (8000, 2) })
        {
            player.Send((ushort)id, new byte[size]);
            await player.ExpectNothingAsync(0, during: TimeSpan.FromMilliseconds(80), what: $"an answer to {id}");
        }
    }

    [Test]
    public async Task An_attack_without_a_right_or_a_target_is_told()
    {
        var player = await EnterAsync(new Setup { At = Places.Ground() });
        player.Mark();
        player.Send(LoadTest.Frames.AttackFrame(player.Handle + 9999, 1));
        var refusal = await player.ExpectAsync(102, what: "somebody else's sword");
        ((ResultCode)refusal.I32(15)).Should().Be(ResultCode.NotOwn);
        player.Mark();
        player.Send(LoadTest.Frames.AttackFrame(player.Handle, 0x7FFFFFF0));
        ((ResultCode)(await player.ExpectAsync(102)).I32(15)).Should().Be(ResultCode.NotExist);
    }

    /// <summary>The client leaves by 26, then 27 closes the connection.</summary>
    [Test]
    public async Task The_player_leaves_by_the_logout_button()
    {
        var player = await EnterAsync(new Setup { Gold = 5 });
        player.Send(26);
        await player.SettleAsync();
        // The client closes its connection itself after the 27.
        player.Send(27);
        await player.DisconnectAsync();
        await player.ConnectAsync();
        await player.EnterWorldAsync();
        player.Gold.Should().Be(5);
    }
}
