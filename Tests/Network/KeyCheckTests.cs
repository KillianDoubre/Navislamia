using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.CompilerServices;
using FakeItEasy;
using FluentAssertions;
using Navislamia.AuthServer.GameServers;
using Navislamia.AuthServer.Protocol;
using Navislamia.AuthServer.Sessions;
using Navislamia.Game.Network;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Clients.Actions;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Auth;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Game;
using Serilog;
using Tests.Game;

namespace Tests.Network;

/// <summary>
/// The key checks between the clients, the real handler of the AuthServer and the game server: an answer names an account
/// only, and must still reach the connection that asked.
/// </summary>
[TestFixture]
public sealed class KeyCheckTests
{
    private const string Account = "boss";
    private const int AccountId = 42;

    private TcpListener _listener = null!;
    private NetworkService _network = null!;
    private GameServices _services = null!;
    private OneTimeKeyStore _keys = null!;
    private GameServerHandler _server = null!;
    private AuthClient _auth = null!;
    private LiveConnection _link = null!;

    [SetUp]
    public void SetUp()
    {
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        var any = StorageTestHarness.NewGameClient(NewFrames());
        _network = StorageTestHarness.Network(any);
        _services = StorageTestHarness.Services(any);
        _network.NetworkOptions.MaxConnections = 100;
        _auth = (AuthClient)RuntimeHelpers.GetUninitializedObject(typeof(AuthClient));
        typeof(ServerLine).GetField("_logger", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(_auth, Log.Logger);
        _auth.Connection = _link = NewLink();
        _network.AuthClient = _auth;
        _keys = new OneTimeKeyStore();
        _server = new GameServerHandler(A.Fake<IGameServerRegistry>(), _keys, Log.Logger);
        _server.DispatchAsync(AuthMessage.FromStruct((ushort)AuthPackets.TS_GA_LOGIN,
            new TS_GA_LOGIN(1, "Test", "", 0, "127.0.0.1", 4515))).GetAwaiter().GetResult();
    }

    [TearDown]
    public void TearDown() => _listener.Stop();

    [Test]
    public async Task The_answer_of_a_client_never_reaches_another_one()
    {
        var key = _keys.Issue(Account, AccountId, 1);
        var (gone, owner, thief) = (Connect(), Connect(), Connect());

        Ask(gone, 1);
        gone.OnDisconnect();
        StorageTestHarness.WaitFor(() => gone.Released);
        Ask(owner, key);
        await AnswerAsync(0);
        Ask(thief, 2);
        await AnswerAsync(1);
        await AnswerAsync(2);

        StorageTestHarness.WaitFor(() => AccountOf(owner) is not null);
        AccountOf(owner).Should().Be((Account, AccountId));
        AccountOf(thief).Should().BeNull();
        AccountOf(gone).Should().BeNull();
        _network.AuthorizedGameClients[Account].Should().BeSameAs(owner);
    }

    [Test]
    public async Task Wrong_keys_do_not_keep_the_owner_out()
    {
        var key = _keys.Issue(Account, AccountId, 1);
        var (stranger, owner) = (Connect(), Connect());

        Ask(stranger, 1);
        Ask(owner, key);
        await AnswerAsync(0);
        await AnswerAsync(1);

        StorageTestHarness.WaitFor(() => AccountOf(owner) is not null);
        AccountOf(owner).Should().Be((Account, AccountId));
        AccountOf(stranger).Should().BeNull();
    }

    [Test]
    public async Task The_answers_a_lost_link_owed_are_forgotten()
    {
        var key = _keys.Issue(Account, AccountId, 1);
        var (stranger, owner) = (Connect(), Connect());

        Ask(stranger, 1);
        _auth.Connection = _link = NewLink();
        Ask(owner, key);
        await AnswerAsync(0);

        StorageTestHarness.WaitFor(() => AccountOf(owner) is not null);
        AccountOf(owner).Should().Be((Account, AccountId));
        AccountOf(stranger).Should().BeNull();
    }

    [Test]
    public void A_client_asks_for_one_key_at_a_time()
    {
        var client = Connect();
        Ask(client, 1);
        Ask(client, 2);
        _link.Sent.Should().HaveCount(1);
    }

    [TestCase("boss", true)]
    [TestCase("", false)]
    [TestCase(null, false)]
    [TestCase("boss\n", false)]
    [TestCase("b\u00f6ss", false)]
    public void An_account_name_is_printable_ascii(string? name, bool accepted) =>
        KeyChecks.IsAccountName(name).Should().Be(accepted);

    private static StorageTestHarness.FrameConnection NewFrames() => new(Array.Empty<byte>());

    private LiveConnection NewLink()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Connect((IPEndPoint)_listener.LocalEndpoint);
        return new LiveConnection(socket);
    }

    private GameClient Connect() =>
        new(new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp), _network, _services) { Connection = NewFrames() };

    private void Ask(GameClient client, long key) => new GameActions(_network, _services).Execute(client,
        new Packet<TM_CS_ACCOUNT_WITH_AUTH>((ushort)GamePackets.TM_CS_ACCOUNT_WITH_AUTH,
            new TM_CS_ACCOUNT_WITH_AUTH { Account = Account, OneTimePassword = key }));

    private async Task AnswerAsync(int request) => new AuthActions(_network).Execute(_auth,
        new Packet<TS_AG_CLIENT_LOGIN>((await _server.DispatchAsync(_link.Sent[request]))!));

    private static (string, int)? AccountOf(GameClient client)
    {
        var info = StorageTestHarness.Session(client);
        return string.IsNullOrEmpty(info.AccountName) ? null : (info.AccountName, info.AccountId);
    }

    private sealed class LiveConnection(Socket socket) : Connection(socket)
    {
        public List<byte[]> Sent { get; } = new();

        public override void Send(byte[] buffer) => Sent.Add(buffer);
    }
}
