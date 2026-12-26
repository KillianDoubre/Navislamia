using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Navislamia.Game.Network.Interfaces;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Auth;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Interfaces;
using Serilog;

namespace Navislamia.Game.Network.Clients.Actions;

public class AuthActions : IActions
{
    private readonly ILogger _logger = Log.ForContext<AuthActions>();
    private readonly Dictionary<ushort, Action<AuthClient, IPacket>> _actions = new();

    private readonly NetworkService _networkService;

    public AuthActions(NetworkService networkService)
    {
        _networkService = networkService;

        _actions[(ushort)AuthPackets.TS_AG_LOGIN_RESULT] = OnLoginResult;
        _actions[(ushort)AuthPackets.TS_AG_CLIENT_LOGIN] = OnAuthClientLoginResult;
        _actions[(ushort)AuthPackets.TM_AG_KICK_CLIENT] = OnKickClient;
    }
    
    public void Execute(Client client, IPacket packet)
    {
        if (!_actions.TryGetValue(packet.Id, out var action))
        {
            return;
        }

        action?.Invoke(client as AuthClient, packet);
    }
    
    private void OnLoginResult(AuthClient client, IPacket packet)
    {
        var msg = packet.GetDataStruct<TS_AG_LOGIN_RESULT>();

        if (msg.Result > 0)
        {
            throw new Exception("Failed to register to the Auth Server!");
        }

        client.Ready = true;
        
        _logger.Debug("Successfully registered to the Auth Server!");
    }
    
    private void OnAuthClientLoginResult(AuthClient authClient, IPacket packet)
    {
        var loginMsg = packet.GetDataStruct<TS_AG_CLIENT_LOGIN>();

        if (!_networkService.KeyChecks.TryAnswer(loginMsg.Account, authClient.Connection, out var gameClient))
        {
            _logger.Warning("Key check of {accountName} answered, which nobody asked for", loginMsg.Account);
            return;
        }

        // Its answer is its own, right or wrong: nobody else may have it.
        if (gameClient.Released)
        {
            _logger.Warning("Key check of {accountName} answered after its client left", loginMsg.Account);
            return;
        }

        // A refused key authorizes nothing: the account stays free for its owner.
        if (loginMsg.Result != (ushort)ResultCode.Success)
        {
            _logger.Warning("{clientTag} gave a refused key for {accountName} ({result})", gameClient.ClientTag,
                loginMsg.Account, (ResultCode)loginMsg.Result);
            gameClient.SendResult((ushort)GamePackets.TM_CS_ACCOUNT_WITH_AUTH, loginMsg.Result);
            return;
        }

        _ = AuthorizeAsync(gameClient, loginMsg);
    }

    /// <summary>
    /// Gives the account to the client. A session already playing it is told <c>DUPLICATED_LOGIN</c> and disconnected
    /// (official <c>onKickClient</c>), and the new one waits until its exit save is written, so it never reads a stale
    /// character. The official AuthServer refuses that new login once (<c>RESULT_ALREADY_EXIST</c>) and lets the player
    /// try again; here the key is already spent, so it is served.
    /// </summary>
    private async Task AuthorizeAsync(GameClient gameClient, TS_AG_CLIENT_LOGIN loginMsg)
    {
        try
        {
            GameClient previous = null;
            var deadline = DateTime.UtcNow + ExitTimeout;
            while (!_networkService.AuthorizedGameClients.TryAdd(loginMsg.Account, gameClient))
            {
                if (_networkService.AuthorizedGameClients.TryGetValue(loginMsg.Account, out var playing) &&
                    !ReferenceEquals(playing, previous))
                {
                    previous = playing;
                    _logger.Information("{clientTag} is disconnected: {accountName} logs in again", playing.ClientTag,
                        loginMsg.Account);
                    await DisconnectAsync(playing, DisconnectType.DuplicatedLogin);
                }

                if (gameClient.Released) return;
                if (DateTime.UtcNow > deadline)
                {
                    gameClient.SendResult((ushort)GamePackets.TM_CS_ACCOUNT_WITH_AUTH, (ushort)ResultCode.AlreadyExist);
                    return;
                }

                await Task.Delay(ExitPoll);
            }

            var info = gameClient.ConnectionInfo;
            info.AccountId = loginMsg.AccountID;
            info.PcBangMode = loginMsg.PcBangMode;
            info.EventCode = loginMsg.EventCode;
            info.Age = loginMsg.Age;
            info.ContinuousPlayTime = loginMsg.ContinuousPlayTime;
            info.ContinuousLogoutTime = loginMsg.ContinuousLogoutTime;
            info.AuthVerified = true;
            info.AccountName = loginMsg.Account;
            gameClient.LoggedIn();

            // Gone while it waited: its disconnection saw no account to give back.
            if (gameClient.Released)
            {
                _networkService.AuthorizedGameClients.TryRemove(
                    new KeyValuePair<string, GameClient>(loginMsg.Account, gameClient));
                return;
            }

            gameClient.SendResult((ushort)GamePackets.TM_CS_ACCOUNT_WITH_AUTH, loginMsg.Result);
            _logger.Debug("{clientTag} successfully verified and registered!", gameClient.ClientTag);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not authorize {clientTag}", gameClient.ClientTag);
        }
    }

    /// <summary>
    /// <c>onKickClient</c>: the account plays on another game server from now on. The connection closes with the reason and
    /// the character leaves as after any closed connection, the wait of a player at war included. An account that is not
    /// here is said so (<c>TS_GA_CLIENT_KICK_FAILED</c>, 20014).
    /// </summary>
    private void OnKickClient(AuthClient authClient, IPacket packet)
    {
        var kick = packet.GetDataStruct<TS_AG_KICK_CLIENT>();
        if (!_networkService.AuthorizedGameClients.TryGetValue(kick.Account, out var playing))
        {
            authClient.SendMessage(new Packet<TS_GA_CLIENT_KICK_FAILED>((ushort)AuthPackets.TM_GA_CLIENT_KICK_FAILED,
                new TS_GA_CLIENT_KICK_FAILED { Account = kick.Account }));
            return;
        }

        _logger.Information("{clientTag} is disconnected by the auth server ({reason})", playing.ClientTag, kick.KickType);
        _ = DisconnectAsync(playing, (DisconnectType)kick.KickType);
    }

    private async Task DisconnectAsync(GameClient client, DisconnectType reason)
    {
        try
        {
            client.SendDisconnectDesription(reason);
            // The send loop writes the reason before the socket closes.
            await Task.Delay(ReasonDelay);
            client.Connection.Disconnect();
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not disconnect {clientTag}", client.ClientTag);
        }
    }

    private static readonly TimeSpan ExitTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ReasonDelay = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan ExitPoll = TimeSpan.FromMilliseconds(50);
}
