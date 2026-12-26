using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services;

namespace Navislamia.Game.Network.Clients;

/// <summary>Cuts the received bytes into frames and judges, before any handler, whether each may be asked now.</summary>
public partial class GameClient
{
    private static readonly int HeaderLength = Marshal.SizeOf<Header>();

    /// <summary>The receive buffer's size: a frame larger than it can never be assembled.</summary>
    private const int MaxFrameLength = 32768;

    /// <summary>
    /// Every declared <see cref="GamePackets"/> id, indexed by id. <c>Enum.IsDefined</c> boxed the id and
    /// went through reflection on every packet received; this is one array read.
    /// </summary>
    private static readonly bool[] DefinedPackets = BuildDefinedPackets();

    private static bool[] BuildDefinedPackets()
    {
        var defined = new bool[ushort.MaxValue + 1];
        foreach (var id in Enum.GetValues<GamePackets>())
        {
            defined[(ushort)id] = true;
        }

        return defined;
    }

    public override void OnDataReceived(int bytesReceived)
    {
        var timer = new ServerMetrics.FrameTimer();
        try
        {
            ReceiveFrames(bytesReceived, ref timer);
        }
        finally
        {
            timer.End();
        }
    }

    private void ReceiveFrames(int bytesReceived, ref ServerMetrics.FrameTimer timer)
    {
        var remainingData = bytesReceived;

        while (remainingData >= Marshal.SizeOf<Header>())
        {
            var header = new Header(Connection.Peek(HeaderLength));
            var isValidMsg = header.Checksum == header.CalculateChecksum();

            // A length shorter than its own header never advances the loop (Read(0) forever, on the I/O
            // thread), and one larger than the receive buffer can never complete.
            if (isValidMsg && (header.Length < HeaderLength || header.Length > MaxFrameLength))
            {
                _logger.Error("Invalid frame length {length} (ID: {id}) received from {clientTag}", header.Length,
                    header.ID, ClientTag);
                Connection.Disconnect();
                return;
            }

            if (header.Length > remainingData)
            {
                _logger.Verbose(
                    "Waiting for rest of packet from {clientTag} (ID: {id} Length: {length} Available: {remaining})",
                    ClientTag, header.ID, header.Length, remainingData);

                return;
            }

            if (!isValidMsg)
            {
                // The stream is desynchronised: nothing after this point can be framed. Disconnect and stop
                // here instead of throwing out of the receive callback.
                _logger.Error("Invalid Message received from {clientTag} !!!", ClientTag);
                Connection.Disconnect();
                return;
            }

            if (!_frames.TryTake())
            {
                _logger.Warning("{clientTag} sends too many frames (ID: {id}); disconnecting", ClientTag, header.ID);
                Connection.Disconnect();
                return;
            }

            var msgBuffer = Connection.Read((int)header.Length);

            remainingData -= msgBuffer.Length;
            timer.Begin(header.ID);

            if (!DefinedPackets[header.ID])
            {
                _logger.Debug("Undefined packet ID: {id} Length: {length}) received from {clientTag}", header.ID, header.Length, ClientTag);
                continue;
            }

            if (header.ID == (ushort)GamePackets.TM_NONE)
            {
                _logger.Verbose("Keepalive (TM_NONE) Length: {length} from {clientTag}", header.Length, ClientTag);
                continue;
            }

            // Read and bounded only: nothing is answered and nothing is verified.
            if (header.ID == (ushort)GamePackets.TM_CS_SECURITY_NO)
            {
                HandleSecurityNo(msgBuffer);
                continue;
            }

            if (GameSecurityPackets.IsLegacyRequest(header.ID))
            {
                try
                {
                    // No obsolete login-password/security-password coupling. Provision through auth's
                    // masked local tool (official 2012 symbols).
                    if (GameSecurityPackets.TryReadLegacy(msgBuffer, header.ID, out _, out _))
                        SendResult(header.ID, (ushort)ResultCode.NotActable);
                }
                finally { CryptographicOperations.ZeroMemory(msgBuffer); }
                continue;
            }

            if (!ClientGate.Allows(header.ID, ConnectionInfo.CharacterHandle != 0, ConnectionInfo.IsTrading,
                    ConnectionInfo.StorageSecurityCheck, ConnectionInfo.IsBoothOpen && !BoothRules.IsGuardedAction(header.ID)))
            {
                _logger.Debug("{id} dropped for {clientTag}: not from where it stands", header.ID, ClientTag);
                continue;
            }

            // One booth gate in front of every handler: while a booth is open, every action the client
            // itself announces as refused (smsg_booth_not_use_item / _use_skill / _not_action) is answered
            // with 55 (ResultCode.NotActableWhileUsingBooth) and nothing else runs. TM_CS_STOP_BOOTH (701)
            // is deliberately outside the set: it is the way out of the lock.
            var boothGate = BoothRules.GateAction(ConnectionInfo.IsBoothOpen, header.ID);
            if (boothGate != ResultCode.Success)
            {
                _logger.Debug("{id} refused for {clientTag}: booth open ({result})", header.ID, ClientTag, boothGate);
                SendResult(header.ID, (ushort)boothGate);
                continue;
            }

            if (ConnectionInfo.ArrivedAt is not null && !Services.Combat.ArrivalProtection.Survives(header.ID,
                    header.Length >= 11 ? BinaryPrimitives.ReadUInt32LittleEndian(msgBuffer.AsSpan(7)) : 0))
            {
                ConnectionInfo.ArrivedAt = null;
            }

            if (ConnectionInfo.CharacterHandle != 0 && ClientGate.NeedsToAct(header.ID) && !CanAct())
            {
                SendResult(header.ID, (ushort)ResultCode.NotActable);
                continue;
            }

            Dispatch(header.ID, msgBuffer);
            if (_stopReading) return;
        }
    }
}
