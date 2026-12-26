using System;
using System.Buffers;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using System.Threading;
using System.Threading.Channels;
using System.Security.Cryptography;

using Serilog;

namespace Navislamia.Game.Network;

/// <summary>
/// Socket wrapper for handling Auth/Upload/Game connections
/// </summary>
public class Connection
{
    private readonly ILogger _logger = Log.ForContext<Connection>();

    private readonly Socket _socket;

    /// <summary>The peer, kept once known: the socket cannot name it any more when it is closed.</summary>
    private IPEndPoint _remote;

    /// <summary>0 while the connection is alive, 1 once the disconnect has been signalled.</summary>
    private int _disconnectSignaled;

    /// <summary>1 once <see cref="Disconnect"/> was called: what is queued still leaves, and nothing the peer says counts any more.</summary>
    private int _closing;

    private volatile bool _started;

    internal volatile int BytesReceived;

    /// <summary>
    /// Unread data is <c>ReceiveBuffer[ReadOffset .. ReadOffset + _dataLength)</c>. Reads advance the
    /// offset; the remainder is moved to the front once per receive, in <see cref="Listen"/>.
    /// </summary>
    /// <remarks>
    /// Every <see cref="Read"/> used to move the whole remainder to the front of the buffer, so a burst of
    /// small packets coalesced in one TCP read was copied over and over: quadratic in the burst.
    /// </remarks>
    private int _dataLength;

    protected int ReadOffset { get; private set; }

    /// <summary>How many unread bytes follow <see cref="ReadOffset"/>.</summary>
    protected int AvailableLength => _dataLength;

    internal readonly byte[] ReceiveBuffer = new byte[32768];

    /// <summary>
    /// Outgoing messages. A channel rather than a polled queue: the send loop parks on
    /// <c>WaitToReadAsync</c> and wakes the moment something is queued, and it collapses a burst into
    /// one wake-up instead of one per message.
    /// </summary>
    private readonly Channel<Outgoing> _sendChannel =
        Channel.CreateUnbounded<Outgoing>(new UnboundedChannelOptions { SingleReader = true });

    /// <summary>A queued message and when it was queued (0 while nobody measures <see cref="ServerMetrics.SendDelay"/>).</summary>
    private readonly record struct Outgoing(byte[] Buffer, long QueuedAt, bool Sensitive = false);

    /// <summary>
    /// What may wait for a peer that has stopped reading. A player in the thickest fight has some tens of KB waiting; nothing
    /// used to bound the queue of a client that keeps its connection and never reads.
    /// </summary>
    public const long MaxQueuedBytes = 8 * 1024 * 1024;
    private long _queuedBytes;
    private int _overflowed;

    /// <summary>Caps how much of a burst is copied into one pooled buffer before it is flushed.</summary>
    private const int MaxSendBatchBytes = 64 * 1024;

    /// <summary>How long a client shown out has to read what was still on its way.</summary>
    private static readonly TimeSpan ClosingGrace = TimeSpan.FromSeconds(2);

    internal readonly CancellationTokenSource CancellationTokenSource = new();

    /// <summary>
    /// Event triggered when data has been sent to the remote connection. (includes count of bytes sent)
    /// </summary>
    public Action<int> OnDataSent { get; set; }

    /// <summary>
    /// Event triggered when data has been received from the remote connection (includes count of bytes received)
    /// </summary>
    public Action<int> OnDataReceived { get; set; }

    /// <summary>
    /// Event triggered when the remote connection has disconnected
    /// </summary>
    public Action OnDisconnected { get; set; }

    /// <summary>
    /// Creates a new instance of the connection wrapper
    /// </summary>
    /// <param name="socket">Socket being wrapped</param>
    public Connection(Socket socket)
    {
        _socket = socket;
        _ = Remote;
    }

    /// <summary>
    /// Connects to the remote host at provided ip and port
    /// </summary>
    /// <param name="ip">Remote host ip address</param>
    /// <param name="port">Remote host port</param>
    public void Connect(string ip, int port)
    {
        _socket.Connect(ip, port);
    }

    /// <summary>
    /// Shows the peer out. The send loop first writes what is queued — the reason of the disconnect comes last, and closing at
    /// once lost it every time — then closes and signals the disconnect. Nothing received meanwhile is read.
    /// </summary>
    public void Disconnect()
    {
        if (!Connected || Interlocked.Exchange(ref _closing, 1) != 0)
        {
            return;
        }

        if (_started)
        {
            _sendChannel.Writer.TryComplete();
            _ = EndAsync();
            return;
        }

        try
        {
            _socket.Disconnect(false);
        }
        catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
        {
            // Already gone.
        }
    }

    /// <summary>
    /// What a client has not read yet holds the end of its connection back, for as long as it likes: a player shown out would
    /// stay in the world by no longer reading.
    /// </summary>
    private async Task EndAsync()
    {
        await Task.Delay(ClosingGrace);
        SignalDisconnect();
    }

    /// <summary>The peer's address, null when it was gone before it was known.</summary>
    public IPAddress RemoteAddress => Remote?.Address;

    /// <summary>
    /// Remote IP Address of the wrapped socket
    /// </summary>
    public string RemoteIp => Remote?.Address.ToString();

    /// <summary>
    /// Remote port of the wrapped socket
    /// </summary>
    public int RemotePort => Remote?.Port ?? -1;

    private IPEndPoint Remote
    {
        get
        {
            if (_remote is not null)
            {
                return _remote;
            }

            try
            {
                return _remote = _socket?.RemoteEndPoint as IPEndPoint;
            }
            catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
            {
                // Read from error paths, where the socket may already be gone.
                return null;
            }
        }
    }

    /// <summary>
    /// Whether the connection is still usable. It no longer polls the socket: the receive loop learns of
    /// a disconnect first (an empty or failed receive) and records it.
    /// </summary>
    public bool Connected => _socket.Connected && Volatile.Read(ref _disconnectSignaled) == 0 && !IsClosing;

    private bool IsClosing => Volatile.Read(ref _closing) != 0;

    /// <summary>
    /// Starts internal processes like sending messages and begins listening
    /// </summary>
    /// <remarks>
    /// A disconnect used to be detected by a loop per connection that woke every 100 ms and called
    /// <c>Socket.Poll(1000 µs)</c>, which blocks a thread-pool thread for the whole millisecond whenever
    /// nothing is pending, i.e. almost always: 1% of a thread per player, for information the receive
    /// already has. A peer that closes makes the pending receive complete with 0 bytes, and a reset makes
    /// it throw; both now signal the disconnect directly.
    /// </remarks>
    public virtual void Start()
    {
        _started = true;
        // Always enter the loop: even an already-cancelled connection must wipe queued secrets.
        Task.Run(SendLoop);

        Listen();
    }

    /// <summary>
    /// Peeks the receive buffer for data.
    /// </summary>
    /// <param name="length">Amount of data to be peeked from the receive buffer</param>
    /// <returns>ReadOnlySpan pointing to the data inside the receive buffer</returns>
    public virtual ReadOnlySpan<byte> Peek(int length)
    {
        return new ReadOnlySpan<byte>(ReceiveBuffer, ReadOffset, length);
    }

    /// <summary>
    /// Reads data from the receive buffer and advances past it.
    /// </summary>
    /// <param name="input">Amount of data to be read</param>
    /// <returns>Byte array containing read data</returns>
    public virtual byte[] Read(int input)
    {
        // Set the read input to be the smaller of available data in the buffer or the input provided
        var length = Math.Clamp(input, 0, _dataLength);
        var readBuffer = new byte[length];

        Buffer.BlockCopy(ReceiveBuffer, ReadOffset, readBuffer, 0, length);

        // Wipe what was consumed. The receive buffer lives as long as the connection, and a cipher
        // connection decodes in place, so without this a secret frame (a security password, a one-time
        // key) would stay readable in clear until later traffic happened to overwrite it. The frame is
        // now in the caller's hands alone, and a handler can zero that copy too.
        Array.Clear(ReceiveBuffer, ReadOffset, length);

        _dataLength -= length;
        ReadOffset = _dataLength == 0 ? 0 : ReadOffset + length;

        return readBuffer;
    }

    /// <summary>
    /// Queues a message for sending. Derived connections must route through here rather than touch the
    /// channel, or their messages are queued without ever waking the send loop. The buffer is never
    /// modified: any transformation happens on the send loop's own copy (<see cref="EncodeOutgoing"/>).
    /// </summary>
    /// <param name="buffer">Message data to be sent</param>
    public virtual void Send(byte[] buffer)
    {
        // A closed connection has no send loop left: queuing would only keep the message alive.
        if (Volatile.Read(ref _disconnectSignaled) != 0 || IsClosing)
        {
            return;
        }

        if (Interlocked.Add(ref _queuedBytes, buffer.Length) > MaxQueuedBytes)
        {
            Overflow();
            return;
        }

        _sendChannel.Writer.TryWrite(new Outgoing(buffer,
            ServerMetrics.SendDelay.Enabled ? ServerMetrics.Timestamp() : 0));
    }

    /// <summary>Closes the connection from a thread of its own: the sender may hold the locks the disconnect handler takes.</summary>
    private void Overflow()
    {
        if (Interlocked.Exchange(ref _overflowed, 1) != 0) return;
        _logger.Warning("{remote} no longer reads what it is sent; disconnecting", RemoteIp);
        _ = Task.Run(SignalDisconnect);
    }

    /// <summary>Transfers sole ownership of a secret frame to the send loop. It is wiped after copying,
    /// including on disconnect; the pooled wire buffer is cleared too. Do not reuse this array.</summary>
    public virtual void SendSensitive(byte[] buffer)
    {
        Interlocked.Add(ref _queuedBytes, buffer.Length);
        if (Volatile.Read(ref _disconnectSignaled) != 0 || !_sendChannel.Writer.TryWrite(new Outgoing(buffer, 0, true)))
            CryptographicOperations.ZeroMemory(buffer);
    }

    /// <summary>
    /// Transforms outgoing bytes in place, in exactly the order they go on the wire. Runs on the send loop
    /// only, so a stream cipher needs no lock: the single reader dequeues, encodes and writes in one order.
    /// </summary>
    /// <param name="buffer">The send loop's pooled copy; the first <paramref name="length"/> bytes are sent.</param>
    protected virtual void EncodeOutgoing(byte[] buffer, int length)
    {
    }

    /// <summary>
    /// Drains queued messages onto the socket, coalescing whatever is already queued into a single
    /// write.
    /// </summary>
    /// <remarks>
    /// This used to poll: it drained the queue, then slept 100 ms unconditionally, so anything queued
    /// just after a drain waited up to 100 ms before leaving the server. Every object entering the
    /// player's view paid that, which is what made things pop in late while walking. It also spun at
    /// 100% CPU on a disconnect with a non-empty queue, because the disconnect branch skipped the
    /// dequeue and the queue therefore never emptied.
    /// <para>
    /// Coalescing is safe and is what the wire already looks like: TCP is a byte stream and the client
    /// splits messages by the header length, which is why a lone header-only packet only ever arrived
    /// coalesced with other traffic.
    /// </para>
    /// </remarks>
    protected async Task SendLoop()
    {
        var pending = new List<Outgoing>();
        long oldestQueuedAt = 0;

        try
        {
            // SignalDisconnect completes the channel, so WaitToReadAsync wakes on disconnect without
            // registering/unregistering a CancellationToken on every send-loop cycle.
            while (Volatile.Read(ref _disconnectSignaled) == 0 && await _sendChannel.Reader.WaitToReadAsync())
            {
                if (Volatile.Read(ref _disconnectSignaled) != 0)
                {
                    return;
                }

                pending.Clear();
                var total = 0;
                oldestQueuedAt = 0;

                while (total < MaxSendBatchBytes && _sendChannel.Reader.TryRead(out var message))
                {
                    if (pending.Count == 0) oldestQueuedAt = message.QueuedAt;
                    pending.Add(message);
                    total += message.Buffer.Length;
                }

                if (total > 0)
                {
                    await SendBatchAsync(pending, total);
                    Interlocked.Add(ref _queuedBytes, -total);
                    ServerMetrics.BytesSent.Add(total);
                    if (ServerMetrics.FramesPerWrite.Enabled) ServerMetrics.FramesPerWrite.Record(pending.Count);
                    if (oldestQueuedAt != 0) ServerMetrics.SendDelay.Record(ServerMetrics.ElapsedMs(oldestQueuedAt));
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
            // The socket is gone.
            SignalDisconnect();
        }
        finally
        {
            foreach (var message in pending)
                if (message.Sensitive) CryptographicOperations.ZeroMemory(message.Buffer);
            while (_sendChannel.Reader.TryRead(out var message))
                if (message.Sensitive) CryptographicOperations.ZeroMemory(message.Buffer);
            if (IsClosing) Close();
        }
    }

    /// <summary>The end of a connection shown out, once everything it was sent has left.</summary>
    private void Close()
    {
        try
        {
            _socket.Shutdown(SocketShutdown.Send);
        }
        catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
        {
            // Already gone.
        }

        SignalDisconnect();
    }

    private async Task SendBatchAsync(List<Outgoing> pending, int total)
    {
        // Always a copy, even for one message: the encoding happens on it, never on the caller's array,
        // so one packet can safely be handed to several connections.
        var batch = ArrayPool<byte>.Shared.Rent(total);
        var anySensitive = false;

        try
        {
            var offset = 0;
            foreach (var message in pending)
            {
                var buffer = message.Buffer;
                Buffer.BlockCopy(buffer, 0, batch, offset, buffer.Length);
                offset += buffer.Length;
                if (message.Sensitive)
                {
                    anySensitive = true;
                    CryptographicOperations.ZeroMemory(buffer);
                }
            }

            EncodeOutgoing(batch, total);

            var sent = 0;
            while (sent < total)
            {
                var written = await _socket.SendAsync(batch.AsMemory(sent, total - sent), SocketFlags.None);
                if (written <= 0)
                {
                    SignalDisconnect();
                    return;
                }

                sent += written;
            }

            OnDataSent?.Invoke(sent);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(batch, clearArray: anySensitive);
        }
    }

    /// <summary>
    /// Listen for new data sent by the remote connection as long as the connection hasn't been disconnected
    /// </summary>
    protected virtual void Listen()
    {
        if (Volatile.Read(ref _disconnectSignaled) != 0 || IsClosing)
        {
            return;
        }

        // Once per receive, not once per packet: move what is left unread to the front.
        if (ReadOffset > 0)
        {
            Buffer.BlockCopy(ReceiveBuffer, ReadOffset, ReceiveBuffer, 0, _dataLength);
            ReadOffset = 0;
        }

        if (_dataLength >= ReceiveBuffer.Length)
        {
            // A frame larger than the buffer can never complete: the peer is not speaking this protocol.
            _logger.Warning("Receive buffer full without a complete frame from {remote}; disconnecting", RemoteIp);
            Disconnect();
            SignalDisconnect();
            return;
        }

        // receive the data into the receive buffer @ the current data input (to preserve any partial packets that may remain in the buffer)
        _socket.BeginReceive(ReceiveBuffer, _dataLength, ReceiveBuffer.Length - _dataLength, SocketFlags.None, OnReceive, _socket);
    }

    /// <summary>
    /// Receives data from the remote connection and add trigger hooked actions for the data to be processed, then trigger listen again
    /// </summary>
    /// <param name="ar"></param>
    private void OnReceive(IAsyncResult ar)
    {
        // Always ended, even on a connection already over: the failure of a receive nobody ends is reported by ForgottenTasks.
        int receiveBytes;
        try
        {
            receiveBytes = _socket.EndReceive(ar);
        }
        catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
        {
            // A reset or a socket closed by Disconnect.
            SignalDisconnect();
            return;
        }

        if (receiveBytes <= 0)
        {
            // An orderly close by the peer.
            SignalDisconnect();
            return;
        }

        // The send loop, or the end of the grace, signals the disconnect.
        if (IsClosing || Volatile.Read(ref _disconnectSignaled) != 0)
        {
            return;
        }

        BytesReceived += receiveBytes;
        _dataLength += receiveBytes;

        // A handler that throws has consumed its own frame, not the ones received with it: without another
        // pass they would wait for the peer to send something more.
        int unread;
        bool failed;
        do
        {
            unread = _dataLength;
            failed = false;
            try
            {
                OnDataReceived(_dataLength);
            }
            catch (Exception exception)
            {
                // This runs on an I/O completion thread: an exception escaping it terminates the process, so
                // one malformed packet or one handler bug used to take the whole server down. The session
                // goes on unless the handler disconnected it.
                failed = true;
                _logger.Error(exception, "Unhandled exception while processing data from {remote}", RemoteIp);
            }
        } while (failed && _dataLength > 0 && _dataLength < unread && Volatile.Read(ref _disconnectSignaled) == 0);

        try
        {
            Listen();
        }
        catch (Exception exception) when (exception is SocketException or ObjectDisposedException)
        {
            SignalDisconnect();
        }
    }

    /// <summary>
    /// Records the disconnect once, stops the send loop and raises <see cref="OnDisconnected"/>.
    /// </summary>
    private void SignalDisconnect()
    {
        if (Interlocked.Exchange(ref _disconnectSignaled, 1) != 0)
        {
            return;
        }

        _sendChannel.Writer.TryComplete();
        CancellationTokenSource.Cancel();

        try
        {
            OnDisconnected?.Invoke();
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Disconnect handler failed for {remote}", RemoteIp);
        }
        finally
        {
            // Disconnect() does nothing once the disconnect is signalled: without this, a socket whose peer closed first
            // stayed half open until the finalizer, the client waiting for the end of its own close.
            _socket.Dispose();
        }
    }
}
