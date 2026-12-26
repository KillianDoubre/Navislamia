using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using FakeItEasy;
using FluentAssertions;
using Navislamia.AuthServer.Accounts;
using Navislamia.AuthServer.Net;
using Navislamia.AuthServer.Sessions;
using Navislamia.Game.Network;
using Serilog.Core;

namespace Tests.Network;

/// <summary>What one address or one connection may take of a server that is open to everybody.</summary>
[TestFixture]
public class ConnectionGuardTests
{
    private static readonly IPAddress Somewhere = IPAddress.Parse("203.0.113.7"), Elsewhere = IPAddress.Parse("203.0.113.8");

    [Test]
    public void A_client_may_burst_then_keeps_to_its_rate()
    {
        var budget = new FrameBudget(10);
        var now = Environment.TickCount64;
        for (var i = 0; i < 10 * FrameBudget.BurstSeconds; i++) budget.TryTake(now).Should().BeTrue();
        budget.TryTake(now).Should().BeFalse();

        budget.TryTake(now + 250).Should().BeTrue("a quarter of a second brings two frames");
        budget.TryTake(now + 250).Should().BeTrue();
        budget.TryTake(now + 250).Should().BeFalse();
        for (var i = 0; i < 100_000; i++) new FrameBudget(0).TryTake(now).Should().BeTrue();
    }

    [Test]
    public void An_address_holds_so_many_connections_that_have_not_logged_in()
    {
        var guard = new ConnectionGuard(2, TimeSpan.Zero);
        var first = guard.Enter(Somewhere, () => { });
        guard.Enter(Somewhere.MapToIPv6(), () => { }).Should().NotBeNull("the same peer, seen by a listener bound to IPv6");
        guard.Enter(Somewhere, () => { }).Should().BeNull();
        guard.Enter(Elsewhere, () => { }).Should().NotBeNull();

        first.Dispose();
        first.Dispose();
        guard.Enter(Somewhere, () => { }).Should().NotBeNull("one logged in");
        guard.Enter(Somewhere, () => { }).Should().BeNull("and only one");
        for (var i = 0; i < 50; i++) guard.Enter(IPAddress.Loopback, () => { }).Should().NotBeNull("this machine is not limited");
    }

    [Test]
    public async Task A_connection_that_never_logs_in_expires_and_the_others_do_not()
    {
        var guard = new ConnectionGuard(0, TimeSpan.FromMilliseconds(60));
        var silent = new TaskCompletionSource();
        var closed = 0;
        guard.Enter(Somewhere, () => silent.TrySetResult());
        guard.Enter(Somewhere, () => Interlocked.Increment(ref closed)).Dispose();

        await silent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await Task.Delay(100);
        closed.Should().Be(0);
    }

    [Test]
    public void Too_many_wrong_passwords_close_the_door_for_a_while()
    {
        var clock = new Clock();
        var throttle = new LoginThrottle(3, TimeSpan.FromMinutes(10), clock);
        for (var i = 0; i < 3; i++)
        {
            throttle.Allows(Somewhere).Should().BeTrue();
            throttle.Failed(Somewhere);
        }

        throttle.Allows(Somewhere).Should().BeFalse();
        throttle.Allows(Elsewhere).Should().BeTrue();
        clock.Now += TimeSpan.FromMinutes(10);
        throttle.Allows(Somewhere).Should().BeTrue();
        throttle.Failed(Somewhere);
        throttle.Allows(Somewhere).Should().BeTrue("the count starts again");
    }

    [Test]
    public void A_one_time_key_serves_once_and_not_for_long()
    {
        var clock = new Clock();
        var keys = new OneTimeKeyStore(clock);
        var key = keys.Issue("bob", 7, 1);
        keys.Verify("bob", key + 1, 1).Should().BeNull();
        keys.Verify("bob", key, 2).Should().BeNull("another game server cannot use it");
        keys.Verify("bob", key, 1).Should().Be(7);
        keys.Verify("bob", key, 1).Should().BeNull();

        key = keys.Issue("bob", 7, 1);
        clock.Now += OneTimeKeyStore.Lifetime + TimeSpan.FromSeconds(1);
        keys.Verify("bob", key, 1).Should().BeNull();
    }

    [Test]
    public void The_line_of_the_game_servers_is_for_this_machine_and_the_addresses_named()
    {
        var accepts = ListenerRules.OnlyFrom(" 203.0.113.7, 10.0.0.2");
        accepts(IPAddress.Loopback).Should().BeTrue();
        accepts(IPAddress.IPv6Loopback).Should().BeTrue();
        accepts(Somewhere.MapToIPv6()).Should().BeTrue();
        accepts(Elsewhere).Should().BeFalse();
        ListenerRules.OnlyFrom("")(Somewhere).Should().BeFalse();
    }

    [Test]
    public async Task A_listener_survives_peers_that_reset_flood_or_say_nothing()
    {
        var sessions = new List<IPacketSession>();
        var server = new PacketServer("Test", "127.0.0.1", 0, useCipher: false, "", _ =>
        {
            var session = A.Fake<IPacketSession>();
            A.CallTo(() => session.DispatchAsync(A<byte[]>._)).ReturnsLazily(call => Task.FromResult<byte[]>((byte[])((byte[])call.Arguments[0]).Clone()));
            lock (sessions) sessions.Add(session);
            return session;
        }, Logger.None, new ListenerRules(Guard: new ConnectionGuard(0, TimeSpan.FromMilliseconds(400)), FramesPerSecond: 2));
        server.Start();

        for (var i = 0; i < 20; i++)
        {
            using var gone = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await gone.ConnectAsync(IPAddress.Loopback, server.Port);
            gone.Close(0);
        }

        using var peer = await ConnectAsync(server.Port);
        await peer.SendAsync(Frame());
        (await ReadToEndAsync(peer)).Should().Be(7, "it answers, then closes a peer that does not log in");

        using var flood = await ConnectAsync(server.Port);
        for (var i = 0; i < 40; i++) await flood.SendAsync(Frame()).ContinueWith(_ => { });
        (await ReadToEndAsync(flood)).Should().BeLessThanOrEqualTo(7 * 11, "ten frames at once and no more");
    }

    [Test]
    public async Task A_peer_that_never_reads_is_let_go()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var peer = await ConnectAsync(((IPEndPoint)listener.LocalEndpoint).Port);
        var connection = new Connection(await listener.AcceptSocketAsync());
        var gone = new TaskCompletionSource();
        connection.OnDataReceived = _ => { };
        connection.OnDisconnected = () => gone.TrySetResult();
        connection.Start();

        var frame = new byte[64 * 1024];
        for (var i = 0; i < 2 * Connection.MaxQueuedBytes / frame.Length && !gone.Task.IsCompleted; i++) connection.Send(frame);

        await gone.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private static byte[] Frame() => [7, 0, 0, 0, 1, 0, 8];

    private static async Task<Socket> ConnectAsync(int port)
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        await socket.ConnectAsync(IPAddress.Loopback, port);
        return socket;
    }

    /// <summary>How many bytes come before the server closes.</summary>
    private static async Task<int> ReadToEndAsync(Socket socket)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var buffer = new byte[4096];
        var total = 0;
        try
        {
            while (await socket.ReceiveAsync(buffer, SocketFlags.None, limit.Token) is var read and > 0) total += read;
        }
        catch (SocketException)
        {
            // A reset closes as well.
        }

        return total;
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
