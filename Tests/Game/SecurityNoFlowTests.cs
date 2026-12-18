using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using FakeItEasy;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Navislamia.AuthServer.Accounts;
using Navislamia.AuthServer.GameServers;
using Navislamia.AuthServer.Protocol;
using Navislamia.AuthServer.Sessions;
using Navislamia.Configuration.Options;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Entities.Auth;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Clients.Actions;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Auth;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Security;
using Navislamia.Game.Services;
using Serilog;

namespace Tests.Game;

[TestFixture]
public class SecurityNoFlowTests
{
    private static readonly byte[] Code = { 49, 50, 51, 52, 53, 54 };
    private static readonly byte[] BadCode = { 54, 54, 54, 54, 54, 54 };
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
    private sealed record Harness(SecurityNoService Security, GameClient Client, ConnectionInfo Info,
        StorageTestHarness.FrameConnection Connection, List<byte[]> Wire);
    private static Harness New(SecurityNoService? service = null, ICharacterService? characters = null,
        bool always = true, TimeProvider? time = null)
    {
        service ??= new SecurityNoService(Options.Create(new GameRuleOptions {
            UseSecurityNo = true, UseSecurityNoForStorage = true, UseSecurityNoForDeletingCharacter = true,
            CheckStorageSecurityAlways = always }), time);
        var connection = new StorageTestHarness.FrameConnection(Array.Empty<byte>());
        var client = StorageTestHarness.NewGameClient(connection, characterService: characters!, securityNoService: service);
        var info = StorageTestHarness.Session(client);
        info.AccountName = "alice"; info.AccountId = 42; info.AuthVerified = true;
        info.CharacterName = "Hero"; info.CharacterHandle = 100;
        var wire = new List<byte[]>();
        service.SendToAuth = frame => { wire.Add(frame); return true; };
        return new(service, client, info, connection, wire);
    }

    private static async Task<GameServerHandler> Auth()
    {
        var options = new DbContextOptionsBuilder<AuthContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using (var db = new AuthContext(options))
        {
            db.Accounts.Add(new AccountEntity { Id = 42, Username = "alice", PasswordHash = "login-unchanged",
                SecurityNoHash = SecurityNoHasher.Hash(Code, new byte[] { 50, 48, 49, 49 }) });
            await db.SaveChangesAsync();
        }
        var handler = new GameServerHandler(new GameServerRegistry(), new OneTimeKeyStore(),
            new LoggerConfiguration().CreateLogger(), new SecurityNoStore(options));
        await handler.DispatchAsync(AuthMessage.FromStruct((ushort)AuthPackets.TS_GA_LOGIN,
            new TS_GA_LOGIN(1, "server", "", 0, "127.0.0.1", 4515)));
        return handler;
    }

    private static async Task Reply(Harness h, GameServerHandler auth, int index)
    {
        var response = await auth.DispatchAsync(h.Wire[index]);
        AuthSecurityPackets.TryReadReply(response!, out var account, out var mode, out var ok).Should().BeTrue();
        h.Wire[index].Should().OnlyContain(b => b == 0, "auth must erase the submitted plaintext frame");
        await h.Security.CompleteAsync(account, mode, ok);
    }

    private sealed class LogSink : Serilog.Core.ILogEventSink
    {
        public readonly List<string> Lines = new();
        public void Emit(Serilog.Events.LogEvent e) => Lines.Add(e.RenderMessage() + e.Exception);
    }

    [Test]
    public async Task A_store_failure_cannot_expose_the_code_in_an_auth_log()
    {
        var sink = new LogSink();
        var logger = new LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(sink).CreateLogger();
        var store = A.Fake<ISecurityNoStore>();
        A.CallTo(() => store.VerifyAsync("alice", A<ReadOnlyMemory<byte>>._))
            .Throws(new InvalidOperationException("sensitive backend failure 123456"));
        var auth = new GameServerHandler(new GameServerRegistry(), new OneTimeKeyStore(), logger, store);
        await auth.DispatchAsync(AuthMessage.FromStruct((ushort)AuthPackets.TS_GA_LOGIN,
            new TS_GA_LOGIN(1, "server", "", 0, "127.0.0.1", 4515)));
        var packet = AuthSecurityPackets.BuildCheck("alice", 1, Code);
        var reply = await auth.DispatchAsync(packet);
        AuthSecurityPackets.TryReadReply(reply!, out _, out _, out var success).Should().BeTrue();
        success.Should().BeFalse();
        packet.Should().OnlyContain(b => b == 0);
        string.Join("\n", sink.Lines).Should().NotContain("123456").And.NotContain("sensitive backend failure");
    }

    [Test]
    public void Official_defaults_and_all_wire_offsets_are_fixed()
    {
        var defaults = new GameRuleOptions();
        defaults.UseSecurityNo.Should().BeFalse(); defaults.UseSecurityNoForStorage.Should().BeFalse();
        defaults.UseSecurityNoForDeletingCharacter.Should().BeFalse(); defaults.CheckStorageSecurityAlways.Should().BeTrue();
        var request = GameSecurityPackets.BuildRequest(2);
        request.Length.Should().Be(11); new Header(request).ID.Should().Be(9004);
        BinaryPrimitives.ReadInt32LittleEndian(request.AsSpan(7)).Should().Be(2);
        var check = AuthSecurityPackets.BuildCheck("alice", 2, Code);
        check.Length.Should().Be(91); new Header(check).ID.Should().Be(40001);
        check[67].Should().Be(0); check.AsSpan(68, 6).ToArray().Should().Equal(Code); check[86].Should().Be(0);
        BinaryPrimitives.ReadInt32LittleEndian(check.AsSpan(87)).Should().Be(2);
        AuthSecurityPackets.TryReadCheck(check, out var account, out var mode, out var code).Should().BeTrue();
        account.Should().Be("alice"); mode.Should().Be(2); code.ToArray().Should().Equal(Code);
        var reply = AuthSecurityPackets.BuildReply(account, mode, true);
        reply.Length.Should().Be(76); new Header(reply).ID.Should().Be(40000);
        BinaryPrimitives.ReadInt32LittleEndian(reply.AsSpan(68)).Should().Be(2);
        BinaryPrimitives.ReadInt32LittleEndian(reply.AsSpan(72)).Should().Be(1);
        foreach (var size in new[] { 90, 92 })
            AuthSecurityPackets.TryReadCheck(new byte[size], out _, out _, out _).Should().BeFalse();
        foreach (var size in new[] { 75, 77 })
            AuthSecurityPackets.TryReadReply(new byte[size], out _, out _, out _).Should().BeFalse();
    }

    [TestCase(9006, 45)] [TestCase(9007, 45)] [TestCase(9008, 7)] [TestCase(9010, 7)] [TestCase(9012, 45)]
    public void Client_legacy_constructors_are_declared_bounded_and_dispatched(int id, int size)
    {
        Enum.IsDefined(typeof(GamePackets), (ushort)id).Should().BeTrue();
        var frame = AuthSecurityPackets.Frame((ushort)id, size);
        if (size == 45) { Code.CopyTo(frame, 7); BadCode.CopyTo(frame, 26); }
        GameSecurityPackets.TryReadLegacy(frame, (ushort)id, out var first, out var second).Should().BeTrue();
        first.ToArray().Should().Equal(size == 45 ? Code : Array.Empty<byte>());
        second.ToArray().Should().Equal(size == 45 ? BadCode : Array.Empty<byte>());
        GameSecurityPackets.TryReadLegacy(new byte[size + 1], (ushort)id, out _, out _).Should().BeFalse();
        var connection = new StorageTestHarness.FrameConnection(frame);
        var client = StorageTestHarness.NewGameClient(connection);
        client.OnDataReceived(frame.Length);
        connection.Sent.Should().ContainSingle();
        new Packet<TS_SC_RESULT>(connection.Sent[0]).GetDataStruct<TS_SC_RESULT>().Result.Should().Be((ushort)ResultCode.NotActable);
    }

    [TestCase(9002, 7)] [TestCase(9009, 7)] [TestCase(9011, 8)]
    public void Legacy_server_layouts_match_the_documented_73_fields(int id, int length)
    {
        var packet = GameSecurityPackets.BuildManagementPrompt((ushort)id, true);
        packet.Length.Should().Be(length); new Header(packet).ID.Should().Be((ushort)id);
        if (id == 9011) packet[7].Should().Be(1);
    }

    [Test]
    public async Task Warehouse_waits_for_auth_and_wrong_code_never_reads_or_opens_it()
    {
        var h = New(); var auth = await Auth(); var repo = A.Fake<IStorageRepository>();
        A.CallTo(() => repo.GetStorageItemsAsync("Hero")).Returns(Array.Empty<ItemEntity>());
        var storage = new StorageService(repo, new CharacterGate(), security: h.Security);
        await storage.OpenAsync(h.Client);
        h.Connection.Sent.Should().ContainSingle(p => new Header(p).ID == 9004);
        A.CallTo(() => repo.GetStorageItemsAsync("Hero")).MustNotHaveHappened();
        h.Security.Submit(h.Client, 2, Code); h.Wire.Should().BeEmpty();
        h.Security.Submit(h.Client, 1, BadCode); await Reply(h, auth, 0);
        h.Info.StorageSecurityCheck.Should().BeFalse();
        A.CallTo(() => repo.GetStorageItemsAsync("Hero")).MustNotHaveHappened();
        var refusal = new Packet<TS_SC_RESULT>(h.Connection.Sent.Last()).GetDataStruct<TS_SC_RESULT>();
        refusal.Result.Should().Be(18); refusal.RequestMsgID.Should().Be(9005);
        await storage.OpenAsync(h.Client);
        h.Security.Submit(h.Client, 1, Code); h.Security.Submit(h.Client, 1, Code);
        h.Wire.Should().HaveCount(2);
        await Reply(h, auth, 1);
        h.Info.StorageSecurityCheck.Should().BeTrue();
        h.Connection.Sent.Should().Contain(p => new Header(p).ID == 211);
        A.CallTo(() => repo.GetStorageItemsAsync("Hero")).MustHaveHappenedOnceExactly();
        await h.Security.CompleteAsync("alice", 1, true);
        A.CallTo(() => repo.GetStorageItemsAsync("Hero")).MustHaveHappenedOnceExactly();
    }

    [TestCase(false)] [TestCase(true)]
    public async Task Deletion_keeps_its_selected_character_until_auth_answers(bool correct)
    {
        var characters = A.Fake<ICharacterService>();
        A.CallTo(() => characters.DeleteCharacterByNameAsync("Victim")).Returns(42L);
        var h = New(characters: characters); var auth = await Auth();
        h.Info.CharacterName = ""; h.Info.CharacterHandle = 0; h.Info.CharacterList.Add("Victim");
        var packet = new Packet<TS_CS_DELETE_CHARACTER>((ushort)GamePackets.TM_CS_DELETE_CHARACTER,
            new TS_CS_DELETE_CHARACTER { Name = "Victim" });
        new GameActions(StorageTestHarness.Network(h.Client)).Execute(h.Client, packet);
        h.Connection.Sent.Should().ContainSingle(p => new Header(p).ID == 9004);
        A.CallTo(() => characters.DeleteCharacterByNameAsync("Victim")).MustNotHaveHappened();
        h.Security.Submit(h.Client, 2, correct ? Code : BadCode); await Reply(h, auth, 0);
        var result = new Packet<TS_SC_RESULT>(h.Connection.Sent.Last()).GetDataStruct<TS_SC_RESULT>();
        result.RequestMsgID.Should().Be((ushort)GamePackets.TM_CS_DELETE_CHARACTER);
        result.Result.Should().Be(correct ? (ushort)0 : (ushort)18);
        if (correct) A.CallTo(() => characters.DeleteCharacterByNameAsync("Victim")).MustHaveHappenedOnceExactly();
        else A.CallTo(() => characters.DeleteCharacterByNameAsync("Victim")).MustNotHaveHappened();
    }

    [TestCase(false)] [TestCase(true)]
    public async Task Always_option_controls_repeated_prompts_without_changing_the_open_flag(bool always)
    {
        var h = New(always: always); var called = 0;
        h.Security.RequestStorage(h.Client, () => { called++; return Task.CompletedTask; }).Should().BeTrue();
        h.Security.Submit(h.Client, 1, Code); await Reply(h, await Auth(), 0);
        called.Should().Be(1);
        h.Info.StorageSecurityCheck = false;
        h.Security.RequestStorage(h.Client, () => Task.CompletedTask).Should().Be(always);
    }

    [Test]
    public async Task Replies_cannot_approve_unsolicited_expired_disconnected_or_replacement_sessions()
    {
        var clock = new Clock(); var h = New(time: clock); var executed = 0;
        Task Resume() { executed++; return Task.CompletedTask; }
        h.Security.Submit(h.Client, 1, Code); await h.Security.CompleteAsync("alice", 1, true);
        executed.Should().Be(0); h.Wire.Should().BeEmpty();
        h.Security.RequestStorage(h.Client, Resume); h.Security.Submit(h.Client, 1, Code);
        clock.Now = clock.Now.AddMinutes(2);
        await Reply(h, await Auth(), 0); executed.Should().Be(0);
        h.Security.RequestStorage(h.Client, Resume); h.Security.Submit(h.Client, 1, Code);
        h.Client.Dispose();
        var replacement = New(h.Security, time: clock);
        replacement.Security.RequestStorage(replacement.Client, Resume);
        replacement.Security.Submit(replacement.Client, 1, Code); replacement.Wire.Should().BeEmpty();
        await h.Security.CompleteAsync("alice", 1, true); executed.Should().Be(0);
        replacement.Security.RequestStorage(replacement.Client, Resume);
        replacement.Security.Submit(replacement.Client, 1, Code); await Reply(replacement, await Auth(), 0);
        executed.Should().Be(1);
    }

    [Test]
    public async Task Provisioning_preserves_login_password_and_auth_refuses_unregistered_servers()
    {
        var options = new DbContextOptionsBuilder<AuthContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using (var db = new AuthContext(options))
        { db.Accounts.Add(new AccountEntity { Username = "alice", PasswordHash = "unchanged" }); await db.SaveChangesAsync(); }
        var store = new SecurityNoStore(options);
        (await store.VerifyAsync("alice", Code)).Should().BeFalse();
        (await store.SetAsync("alice", Code)).Should().BeTrue();
        (await store.VerifyAsync("alice", Code)).Should().BeTrue();
        (await store.VerifyAsync("alice", BadCode)).Should().BeFalse();
        var handler = new GameServerHandler(new GameServerRegistry(), new OneTimeKeyStore(),
            new LoggerConfiguration().CreateLogger(), store);
        var frame = AuthSecurityPackets.BuildCheck("alice", 1, Code);
        var reply = await handler.DispatchAsync(frame);
        AuthSecurityPackets.TryReadReply(reply!, out _, out _, out var success).Should().BeTrue();
        success.Should().BeFalse(); frame.Should().OnlyContain(b => b == 0);
        (await store.ClearAsync("alice")).Should().BeTrue();
        (await store.VerifyAsync("alice", Code)).Should().BeFalse();
        await using var check = new AuthContext(options);
        (await check.Accounts.SingleAsync()).PasswordHash.Should().Be("unchanged");
    }

    [Test]
    public async Task Auth_disconnect_drains_inflight_checks_and_replies_db_error()
    {
        var h = New();
        var called = 0;
        h.Security.RequestStorage(h.Client, () => { called++; return Task.CompletedTask; }).Should().BeTrue();
        h.Security.Submit(h.Client, 1, Code);
        h.Wire.Should().ContainSingle();

        h.Security.OnAuthDisconnected();

        var refusal = new Packet<TS_SC_RESULT>(h.Connection.Sent.Last()).GetDataStruct<TS_SC_RESULT>();
        refusal.RequestMsgID.Should().Be((ushort)GamePackets.TM_CS_SECURITY_NO);
        refusal.Result.Should().Be((ushort)ResultCode.DBError);
        called.Should().Be(0);

        // Account is no longer wedged and can immediately start and complete a fresh check.
        h.Security.RequestStorage(h.Client, () => { called++; return Task.CompletedTask; }).Should().BeTrue();
        h.Security.Submit(h.Client, 1, Code);
        h.Wire.Should().HaveCount(2);
        await Reply(h, await Auth(), 1);
        called.Should().Be(1);
    }
}

