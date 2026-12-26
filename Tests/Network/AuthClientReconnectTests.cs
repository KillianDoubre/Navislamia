using System;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Navislamia.Configuration.Options;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Auth;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Upload;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Guilds;
using Navislamia.Game.Services.Belt;
using Navislamia.Game.Services.Interfaces;
using Navislamia.Game.Services.Party;
using Navislamia.Game.Services.Pets;
using Navislamia.Game.Services.Trade;
using Navislamia.Game.Services.Weight;

namespace Tests.Network;

[TestFixture]
public class AuthClientReconnectTests
{
    private static NetworkService CreateNetworkService(int authPort, int uploadPort)
    {
        var net = Options.Create(new NetworkOptions
        {
            Auth = new AuthOptions { Ip = "127.0.0.1", Port = authPort },
            Upload = new UploadOptions { Ip = "127.0.0.1", Port = (ushort)uploadPort },
            Game = new GameOptions { Ip = "127.0.0.1", Port = 4514 }
        });
        var server = Options.Create(new ServerOptions
        {
            Index = 1,
            Name = "Navislamia",
            ScreenshotUrl = "http://localhost/",
            IsAdultServer = 0
        });

        return new NetworkService(A.Fake<ILogger<NetworkService>>(), net, server,
            new SecurityNoService(Options.Create(new GameRuleOptions())), new GuildUploadRelay());
    }

    private static async Task<byte[]> ReadFrameAsync(NetworkStream stream, CancellationToken ct)
    {
        var header = new byte[7];
        await stream.ReadExactlyAsync(header, ct);
        var total = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(0, 4));
        var frame = new byte[total];
        Buffer.BlockCopy(header, 0, frame, 0, 7);
        if (total > 7)
        {
            await stream.ReadExactlyAsync(frame.AsMemory(7, total - 7), ct);
        }
        return frame;
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 4000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 >= deadline)
            {
                Assert.Fail("Condition was not met within timeout.");
            }
            await Task.Delay(20);
        }
    }

    [Test]
    public async Task AuthClient_reconnects_and_re_registers_after_AuthServer_restart()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var listener1 = new TcpListener(IPAddress.Loopback, 0);
        listener1.Start();
        var port = ((IPEndPoint)listener1.LocalEndpoint).Port;

        var network = CreateNetworkService(authPort: port, uploadPort: 0);
        using var authClient = new AuthClient(network, TimeSpan.FromMilliseconds(40), TimeSpan.FromMilliseconds(100));
        network.AuthClient = authClient;

        // 1. Initial connection and TS_GA_LOGIN handshake.
        using (var serverClient1 = await listener1.AcceptTcpClientAsync(cts.Token))
        {
            var stream1 = serverClient1.GetStream();
            authClient.SendServerLogin();

            var loginFrame = await ReadFrameAsync(stream1, cts.Token);
            BinaryPrimitives.ReadUInt16LittleEndian(loginFrame.AsSpan(4, 2))
                .Should().Be((ushort)AuthPackets.TS_GA_LOGIN);

            var ok = new Packet<TS_AG_LOGIN_RESULT>((ushort)AuthPackets.TS_AG_LOGIN_RESULT, new TS_AG_LOGIN_RESULT { Result = 0 });
            await stream1.WriteAsync(ok.Data, cts.Token);
            await WaitUntilAsync(() => authClient.Ready);
            authClient.Ready.Should().BeTrue();

            // 2. Simulate AuthServer stopping abruptly.
            serverClient1.Close();
        }
        listener1.Stop();

        await WaitUntilAsync(() => !authClient.Ready);
        authClient.Ready.Should().BeFalse();

        // Sending while disconnected drops cleanly without throwing.
        var logoutWhileDown = new Packet<TS_GA_CLIENT_LOGOUT>(
            (ushort)AuthPackets.TS_GA_CLIENT_LOGOUT, new TS_GA_CLIENT_LOGOUT("test", 0));
        var act = () => authClient.SendMessage(logoutWhileDown);
        act.Should().NotThrow();

        // 3. Restart AuthServer on the same port: AuthClient must automatically reconnect and re-send TS_GA_LOGIN.
        var listener2 = new TcpListener(IPAddress.Loopback, port);
        listener2.Start();
        try
        {
            using var serverClient2 = await listener2.AcceptTcpClientAsync(cts.Token);
            var stream2 = serverClient2.GetStream();

            var reLoginFrame = await ReadFrameAsync(stream2, cts.Token);
            BinaryPrimitives.ReadUInt16LittleEndian(reLoginFrame.AsSpan(4, 2))
                .Should().Be((ushort)AuthPackets.TS_GA_LOGIN);

            var ok2 = new Packet<TS_AG_LOGIN_RESULT>((ushort)AuthPackets.TS_AG_LOGIN_RESULT, new TS_AG_LOGIN_RESULT { Result = 0 });
            await stream2.WriteAsync(ok2.Data, cts.Token);

            await WaitUntilAsync(() => authClient.Ready);
            authClient.Ready.Should().BeTrue();
        }
        finally
        {
            listener2.Stop();
        }
    }

    [Test]
    public async Task A_frame_shorter_than_its_header_drops_the_line_which_comes_back()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var network = CreateNetworkService(((IPEndPoint)listener.LocalEndpoint).Port, 0);
            using var authClient = new AuthClient(network, TimeSpan.FromMilliseconds(40), TimeSpan.FromMilliseconds(100));
            network.AuthClient = authClient;
            using (var first = await listener.AcceptTcpClientAsync(cts.Token))
            {
                // Its checksum is right: only its length, 0, is not.
                await first.GetStream().WriteAsync(new byte[] { 0, 0, 0, 0, 1, 0, 1 }, cts.Token);
                using var second = await listener.AcceptTcpClientAsync(cts.Token);
                (await ReadFrameAsync(second.GetStream(), cts.Token)).Length.Should().BeGreaterThan(7, "it logs in again");
            }
        }
        finally
        {
            listener.Stop();
        }
    }

    /// <summary>A port proxy in front of a dead server does this: it accepts, then closes at once.</summary>
    [Test]
    public async Task A_line_closed_as_soon_as_opened_is_tried_again_until_it_holds()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            var network = CreateNetworkService(((IPEndPoint)listener.LocalEndpoint).Port, 0);
            using var authClient = new AuthClient(network, TimeSpan.FromMilliseconds(1), TimeSpan.FromMilliseconds(5));
            network.AuthClient = authClient;
            for (var i = 0; i < 150; i++)
            {
                using var refused = await listener.AcceptSocketAsync(cts.Token);
                refused.LingerState = new LingerOption(true, 0);
            }

            using var held = await listener.AcceptTcpClientAsync(cts.Token);
            (await ReadFrameAsync(held.GetStream(), cts.Token)).Length.Should().BeGreaterThan(7, "it logs in");
        }
        finally
        {
            listener.Stop();
        }
    }

    [Test]
    public async Task UploadClient_reconnects_and_re_registers_after_UploadServer_restart()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var listener1 = new TcpListener(IPAddress.Loopback, 0);
        listener1.Start();
        var port = ((IPEndPoint)listener1.LocalEndpoint).Port;

        var network = CreateNetworkService(authPort: 0, uploadPort: port);
        using var uploadClient = new UploadClient(network, TimeSpan.FromMilliseconds(40), TimeSpan.FromMilliseconds(100));
        network.UploadClient = uploadClient;

        using (var serverClient1 = await listener1.AcceptTcpClientAsync(cts.Token))
        {
            var stream1 = serverClient1.GetStream();
            uploadClient.SendServerLogin();

            var loginFrame = await ReadFrameAsync(stream1, cts.Token);
            BinaryPrimitives.ReadUInt16LittleEndian(loginFrame.AsSpan(4, 2))
                .Should().Be((ushort)UploadPackets.TS_SU_LOGIN);

            var ok = new Packet<TS_US_LOGIN_RESULT>((ushort)UploadPackets.TS_US_LOGIN_RESULT, new TS_US_LOGIN_RESULT());
            await stream1.WriteAsync(ok.Data, cts.Token);
            await WaitUntilAsync(() => uploadClient.Ready);
            uploadClient.Ready.Should().BeTrue();

            serverClient1.Close();
        }
        listener1.Stop();

        await WaitUntilAsync(() => !uploadClient.Ready);
        uploadClient.Ready.Should().BeFalse();

        var listener2 = new TcpListener(IPAddress.Loopback, port);
        listener2.Start();
        try
        {
            using var serverClient2 = await listener2.AcceptTcpClientAsync(cts.Token);
            var stream2 = serverClient2.GetStream();

            var reLoginFrame = await ReadFrameAsync(stream2, cts.Token);
            BinaryPrimitives.ReadUInt16LittleEndian(reLoginFrame.AsSpan(4, 2))
                .Should().Be((ushort)UploadPackets.TS_SU_LOGIN);

            var ok2 = new Packet<TS_US_LOGIN_RESULT>((ushort)UploadPackets.TS_US_LOGIN_RESULT, new TS_US_LOGIN_RESULT());
            await stream2.WriteAsync(ok2.Data, cts.Token);

            await WaitUntilAsync(() => uploadClient.Ready);
            uploadClient.Ready.Should().BeTrue();
        }
        finally
        {
            listener2.Stop();
        }
    }
}
