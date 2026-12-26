using System.Net.Sockets;
using Microsoft.EntityFrameworkCore;

namespace Navislamia.E2ETests.Scenarios;

/// <summary>Connecting, leaving, coming back: what must hold whatever the client does.</summary>
public sealed class SessionTests : Scenario
{
    [Test]
    public async Task A_connection_closed_before_the_login_leaves_the_server_up()
    {
        for (var i = 0; i < 5; i++)
        {
            using var socket = new TcpClient();
            await socket.ConnectAsync("127.0.0.1", GameWorld.GamePort);
        }

        await Task.Delay(500);
        GameWorld.ServerIsUp.Should().BeTrue();
        (await EnterAsync()).Handle.Should().NotBe(0);
    }

    [Test]
    public async Task A_garbage_frame_only_costs_its_sender_the_connection()
    {
        using (var socket = new TcpClient())
        {
            await socket.ConnectAsync("127.0.0.1", GameWorld.GamePort);
            await socket.GetStream().WriteAsync(Enumerable.Range(0, 4096).Select(i => (byte)(i * 31)).ToArray());
            await Task.Delay(300);
        }

        GameWorld.ServerIsUp.Should().BeTrue();
        (await EnterAsync()).Handle.Should().NotBe(0);
    }

    [Test]
    public async Task Many_players_log_in_at_the_same_instant()
    {
        var lobbies = await Task.WhenAll(Enumerable.Range(0, 12).Select(_ => LobbyAsync()));

        lobbies.Should().OnlyContain(p => p.Connected);
    }

    [Test]
    public async Task A_wrong_one_time_key_is_refused_and_leaves_the_account_free()
    {
        var player = await LobbyAsync();
        await player.DisconnectAsync();

        (await player.TryConnectAsync(keyOffset: 1)).Should().NotBe(ResultCode.Success);

        await player.ConnectAsync();
        (await player.CharacterListAsync()).Should().BeEmpty();
    }

    [Test]
    public async Task A_second_login_takes_the_account_over_and_keeps_what_the_first_one_did()
    {
        var first = await EnterAsync(new Setup { Admin = true });
        await first.CommandAsync("/gold 4321");
        await first.UntilAsync(() => first.Gold == 4321, "the gold");

        var second = await Player.SameAccountAsync(first);
        Keep(second);

        await first.UntilAsync(() => !first.Connected, "the first session to be cut");
        await second.EnterWorldAsync();
        second.Gold.Should().Be(4321);
    }

    [Test]
    public async Task Returning_to_the_lobby_keeps_the_connection_and_the_character()
    {
        var player = await EnterAsync(new Setup { Gold = 777 });

        await player.ReturnToLobbyAsync();
        (await player.CharacterListAsync()).Should().ContainSingle(c => c.Name == player.Name);
        await player.EnterWorldAsync();

        player.Gold.Should().Be(777);
    }

    [Test]
    public async Task Position_gold_and_items_survive_a_reconnection()
    {
        var player = await EnterAsync(new Setup { Gold = 5000, Items = new[] { (601001, 12L), (101101, 1L) } });
        var (x, y) = (player.X + 120, player.Y + 40);
        await player.WalkAsync(x, y);

        await player.ReconnectAsync();

        player.Gold.Should().Be(5000);
        player.CountOf(601001).Should().Be(12);
        player.CountOf(101101).Should().BeGreaterThanOrEqualTo(1);
        player.X.Should().BeApproximately(x, 5);
        player.Y.Should().BeApproximately(y, 5);
    }

    [Test]
    public async Task A_character_of_another_account_cannot_be_deleted()
    {
        var owner = await EnterAsync();
        var thief = await LobbyAsync();

        // TS_CS_DELETE_CHARACTER: the name on 19 bytes.
        thief.Send(2003, new Text(owner.Name, 19));
        await thief.UntilAsync(() => !thief.Connected, "the cheater to be cut");

        var neighbour = await EnterAsync();
        await neighbour.ReturnToLobbyAsync();
        await neighbour.CharacterListAsync();
        (await neighbour.AskAsync(2003, new Text(owner.Name, 19))).Should().NotBe(ResultCode.Success);

        await using var db = GameWorld.Telecaster();
        (await db.Characters.AnyAsync(c => c.CharacterName == owner.Name)).Should().BeTrue();
    }

    [Test]
    public async Task A_character_is_deleted_by_its_owner()
    {
        var player = await EnterAsync();
        await player.ReturnToLobbyAsync();

        (await player.AskAsync(2003, new Text(player.Name, 19))).Should().Be(ResultCode.Success);

        (await player.CharacterListAsync()).Should().BeEmpty();
    }

    [Test]
    public async Task A_taken_name_is_refused()
    {
        var owner = await EnterAsync();
        var other = await LobbyAsync();

        (await other.AskAsync(2006, new Text(owner.Name, 19))).Should().Be(ResultCode.AlreadyExist);
        (await other.AskAsync(2006, new Text(Player.NewName(), 19))).Should().Be(ResultCode.Success);
    }

    [TestCase(Race.Deva)]
    [TestCase(Race.Asura)]
    [TestCase(Race.Gaia)]
    public async Task Each_race_starts_on_its_own_spot_of_the_trainee_island(Race race)
    {
        var (x, y) = race switch { Race.Deva => (164474, 52932), Race.Asura => (168356, 55399), _ => (164335, 49510) };

        var player = await EnterAsync(new Setup { Race = race });

        player.X.Should().BeApproximately(x, 60);
        player.Y.Should().BeApproximately(y, 60);
    }

    [Test]
    public async Task The_clock_handshake_ends_with_the_clients_gap()
    {
        var player = await EnterAsync();

        player.Everything(10).Should().ContainSingle("TS_SC_SET_TIME closes the TIMESYNC exchange")
            .Which.I32(7).Should().BeInRange(0, 10, "it only makes up for the way here, the client having taken the server's time");
        player.Everything(1101).Should().NotBeEmpty("the world time");
    }
}
