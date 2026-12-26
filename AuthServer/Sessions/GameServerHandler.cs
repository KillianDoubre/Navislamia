using System.Buffers.Binary;
using System.Threading.Tasks;
using Navislamia.AuthServer.GameServers;
using Navislamia.AuthServer.Net;
using Navislamia.AuthServer.Protocol;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Auth;
using Navislamia.Game.Network.Packets.Enums;
using Serilog;
using System.Security.Cryptography;
using Navislamia.AuthServer.Accounts;

namespace Navislamia.AuthServer.Sessions;

public sealed class GameServerHandler : IPacketSession, IPushSession
{
    private readonly IGameServerRegistry _registry;
    private readonly IOneTimeKeyStore _keyStore;
    private readonly ILogger _logger;
    private readonly ISecurityNoStore? _security;
    private readonly PlayingAccounts? _playing;
    private bool _registered;
    private int _index;

    public bool LoggedIn => _registered;

    public Action<byte[]>? Push { get; set; }

    public GameServerHandler(IGameServerRegistry registry, IOneTimeKeyStore keyStore, ILogger logger,
        ISecurityNoStore? security = null, PlayingAccounts? playing = null)
    {
        _playing = playing;
        _registry = registry;
        _keyStore = keyStore;
        _logger = logger;
        _security = security;
    }

    public async Task<byte[]?> DispatchAsync(byte[] packet)
    {
        var id = BinaryPrimitives.ReadUInt16LittleEndian(packet.AsSpan(4, 2));
        if (id == AuthSecurityPackets.CheckId)
        {
            try
            {
                if (!AuthSecurityPackets.TryReadCheck(packet, out var account, out var mode, out var code)) return null;
                var success = false;
                try { success = _registered && _security is not null && await _security.VerifyAsync(account, code); }
                catch { /* Fail closed; never include code or database parameters in a diagnostic. */ }
                return AuthSecurityPackets.BuildReply(account, mode, success);
            }
            finally { CryptographicOperations.ZeroMemory(packet); }
        }

        byte[]? response = (AuthPackets)id switch
        {
            AuthPackets.TS_GA_LOGIN => HandleServerLogin(packet),
            AuthPackets.TS_GA_CLIENT_LOGIN => HandleClientLogin(packet),
            AuthPackets.TS_GA_CLIENT_LOGOUT => Forget(AuthMessage.ToStruct<TS_GA_CLIENT_LOGOUT>(packet).Account),
            AuthPackets.TM_GA_CLIENT_KICK_FAILED => Forget(AuthMessage.ToStruct<TS_GA_CLIENT_KICK_FAILED>(packet).Account),
            _ => null
        };

        return response;
    }

    /// <summary>The account no longer plays here: its player left, or it was unknown when it had to be disconnected.</summary>
    private byte[]? Forget(string account)
    {
        if (_registered) _playing?.Leave(account, _index);
        return null;
    }

    private byte[] HandleServerLogin(byte[] packet)
    {
        var msg = AuthMessage.ToStruct<TS_GA_LOGIN>(packet);

        _registry.Register(new GameServerInfo
        {
            Index = msg.ServerIndex,
            Name = msg.ServerName,
            IsAdultServer = msg.IsAdultServer != 0,
            ScreenshotUrl = msg.ServerScreenshotURL,
            Ip = msg.ServerIP,
            Port = msg.ServerPort
        });
        _registered = true;
        _index = msg.ServerIndex;
        if (Push is not null) _playing?.Attach(_index, Push);

        _logger.Information("Game server registered: [{idx}] {name} @ {ip}:{port}",
            msg.ServerIndex, msg.ServerName, msg.ServerIP, msg.ServerPort);

        return AuthMessage.FromStruct((ushort)AuthPackets.TS_AG_LOGIN_RESULT,
            new TS_AG_LOGIN_RESULT { Result = (ushort)ResultCode.Success });
    }

    private byte[] HandleClientLogin(byte[] packet)
    {
        var msg = AuthMessage.ToStruct<TS_GA_CLIENT_LOGIN>(packet);

        var accountId = _registered ? _keyStore.Verify(msg.Account, msg.OneTimeKey, _index) : null;
        var result = accountId is not null ? ResultCode.Success : ResultCode.AccessDenied;

        if (accountId is not null) _playing?.Enter(msg.Account, _index);

        _logger.Debug("Game server: client login verify {account} → {result}", msg.Account, result);

        return AuthMessage.FromStruct((ushort)AuthPackets.TS_AG_CLIENT_LOGIN,
            new TS_AG_CLIENT_LOGIN
            {
                Account = msg.Account,
                AccountID = accountId ?? 0,
                Result = (ushort)result
            });
    }
}
