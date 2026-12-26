using FluentAssertions;
using Navislamia.AuthServer.GameServers;
using Navislamia.AuthServer.Protocol;
using Navislamia.AuthServer.Sessions;
using Navislamia.Game.Network.Packets.Auth;
using Navislamia.Game.Network.Packets.Enums;
using Serilog;

namespace Tests.AuthServer;

/// <summary>An account plays on one game server at a time.</summary>
[TestFixture]
public class PlayingAccountsTests
{
    private static readonly ILogger Silent = new LoggerConfiguration().CreateLogger();
    private readonly OneTimeKeyStore _keys = new();
    private readonly PlayingAccounts _playing = new(Silent);
    private readonly GameServerRegistry _registry = new();

    private async Task<(GameServerHandler Handler, List<byte[]> Told)> ServerAsync(ushort index)
    {
        var told = new List<byte[]>();
        var handler = new GameServerHandler(_registry, _keys, Silent, playing: _playing) { Push = told.Add };
        await handler.DispatchAsync(AuthMessage.FromStruct((ushort)AuthPackets.TS_GA_LOGIN,
            new TS_GA_LOGIN(index, "Server" + index, "about:blank", 0, "127.0.0.1", 4515)));
        return (handler, told);
    }

    private async Task<ushort> EnterAsync(GameServerHandler server, string account, ushort index, long wrong = 0)
    {
        var key = _keys.Issue(account, 42, index);
        var answer = await server.DispatchAsync(AuthMessage.FromStruct((ushort)AuthPackets.TS_GA_CLIENT_LOGIN,
            new TS_GA_CLIENT_LOGIN(account, key + wrong)));
        return AuthMessage.ToStruct<TS_AG_CLIENT_LOGIN>(answer!).Result;
    }

    private static string Kicked(byte[] frame)
    {
        BitConverter.ToUInt16(frame, 4).Should().Be(20013);
        var kick = AuthMessage.ToStruct<TS_AG_KICK_CLIENT>(frame);
        kick.KickType.Should().Be(KickType.AnotherLogin);
        return kick.Account;
    }

    [Test]
    public async Task Going_to_another_server_disconnects_the_account_from_the_first()
    {
        var (first, toldFirst) = await ServerAsync(1);
        var (second, toldSecond) = await ServerAsync(2);
        (await EnterAsync(first, "alice", 1)).Should().Be(0);
        (await EnterAsync(first, "alice", 1)).Should().Be(0);
        toldFirst.Should().BeEmpty("the server itself disconnects the first connection of an account it holds");

        (await EnterAsync(second, "alice", 2)).Should().Be(0);
        Kicked(toldFirst.Single()).Should().Be("alice");
        toldSecond.Should().BeEmpty();

        // The first server says she has left: she still plays on the second.
        await first.DispatchAsync(AuthMessage.FromStruct((ushort)AuthPackets.TS_GA_CLIENT_LOGOUT, new TS_GA_CLIENT_LOGOUT("alice", 0)));
        await EnterAsync(first, "alice", 1);
        Kicked(toldSecond.Single()).Should().Be("alice");
    }

    [Test]
    public async Task A_refused_key_disconnects_nobody_and_who_has_left_is_not_told_again()
    {
        var (first, toldFirst) = await ServerAsync(1);
        var (second, _) = await ServerAsync(2);
        await EnterAsync(first, "bob", 1);
        (await EnterAsync(second, "bob", 2, wrong: 1)).Should().NotBe(0);
        toldFirst.Should().BeEmpty();

        await first.DispatchAsync(AuthMessage.FromStruct((ushort)AuthPackets.TS_GA_CLIENT_LOGOUT, new TS_GA_CLIENT_LOGOUT("bob", 0)));
        await EnterAsync(second, "bob", 2);
        toldFirst.Should().BeEmpty();
    }

    [Test]
    public async Task A_server_that_does_not_know_the_account_is_not_asked_twice_and_a_new_line_replaces_the_old()
    {
        var (first, before) = await ServerAsync(1);
        await EnterAsync(first, "carol", 1);
        var (again, after) = await ServerAsync(1);
        _playing.KickElsewhere("carol", 2);
        before.Should().BeEmpty();
        Kicked(after.Single()).Should().Be("carol");

        await again.DispatchAsync(AuthMessage.FromStruct((ushort)AuthPackets.TM_GA_CLIENT_KICK_FAILED,
            new TS_GA_CLIENT_KICK_FAILED { Account = "carol" }));
        _playing.KickElsewhere("carol", 2);
        after.Should().HaveCount(1);
    }
}
