using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;

namespace Navislamia.E2ETests.Infrastructure;

/// <summary>
/// Stands between the game server and one of its partner servers (login, upload): it shows what the game asked,
/// speaks in the partner's name and cuts the line, which no player can do.
/// </summary>
public sealed class ServerRelay : IAsyncDisposable
{
    private readonly TcpListener _listener;
    private readonly int _partnerPort;
    private readonly ConcurrentQueue<byte[]> _asked = new();
    private readonly SemaphoreSlim _writing = new(1, 1);
    private TcpClient? _game;
    private TcpClient? _partner;
    private int _lines;

    public ServerRelay(int port, int partnerPort)
    {
        _partnerPort = partnerPort;
        _listener = new TcpListener(IPAddress.Loopback, port);
        _listener.Start();
        _ = AcceptAsync();
    }

    /// <summary>How many times the game server has called.</summary>
    public int Lines => Volatile.Read(ref _lines);

    /// <summary>The frames the game server sent, over every line.</summary>
    public IEnumerable<byte[]> Asked(ushort id) => _asked.Where(f => f.Id() == id);

    /// <summary>Sends a frame to the game server as its partner would.</summary>
    public async Task SayAsync(byte[] frame)
    {
        await _writing.WaitAsync();
        try { await _game!.GetStream().WriteAsync(frame); }
        finally { _writing.Release(); }
    }

    public void Cut()
    {
        _game?.Close();
        _partner?.Close();
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                var game = await _listener.AcceptTcpClientAsync();
                var partner = new TcpClient();
                await partner.ConnectAsync(IPAddress.Loopback, _partnerPort);
                (_game, _partner) = (game, partner);
                Interlocked.Increment(ref _lines);
                _ = PumpAsync(game, partner, listen: true);
                _ = PumpAsync(partner, game, listen: false);
            }
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
            // The run is over.
        }
    }

    private async Task PumpAsync(TcpClient from, TcpClient to, bool listen)
    {
        var buffer = new byte[8192];
        var pending = new List<byte>();
        try
        {
            while (true)
            {
                var read = await from.GetStream().ReadAsync(buffer);
                if (read == 0) break;
                if (listen)
                {
                    pending.AddRange(buffer[..read]);
                    while (pending.Count >= 7 && BitConverter.ToInt32([.. pending[..4]]) is var length && pending.Count >= length)
                    {
                        _asked.Enqueue([.. pending[..length]]);
                        pending.RemoveRange(0, length);
                    }

                    await to.GetStream().WriteAsync(buffer.AsMemory(0, read));
                    continue;
                }

                await _writing.WaitAsync();
                try { await to.GetStream().WriteAsync(buffer.AsMemory(0, read)); }
                finally { _writing.Release(); }
            }
        }
        catch (Exception e) when (e is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // One side hung up: so does the other.
        }

        from.Close();
        to.Close();
    }

    public ValueTask DisposeAsync()
    {
        _listener.Stop();
        Cut();
        return ValueTask.CompletedTask;
    }
}
