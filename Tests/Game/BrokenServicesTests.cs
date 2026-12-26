using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading.Tasks;
using FakeItEasy;
using FakeItEasy.Sdk;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Navislamia.Configuration.Options;
using Navislamia.Game.Network;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Services.Interfaces;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Creatures;
using NUnit.Framework;

namespace Tests.Game;

/// <summary>
/// A database that is down, a service that fails: every request of the client is still read to the end, and leaving the
/// world still lets go of the player and saves it.
/// </summary>
[TestFixture]
public class BrokenServicesTests
{
    /// <summary>Without the leaving ones, nor 15 and 16, whose service takes a span no fake can receive.</summary>
    private static readonly GamePackets[] FromClient = Enum.GetValues<GamePackets>()
        .Where(p => p.ToString().StartsWith("TM_CS_") || p is GamePackets.TM_TRADE or GamePackets.TM_EQUIP_SUMMON)
        .Where(p => (ushort)p is not (1 or 15 or 16 or 23 or 25 or 26 or 27 or 2001 or 2005)).Distinct().ToArray();

    private sealed class Broken
    {
        public readonly Dictionary<Type, object> Fakes = new();
        public readonly HashSet<string> Failed = new();
        public GameClient Client;
        public NetworkService Network;
        public StorageTestHarness.FrameConnection Wire;

        public T Of<T>() => (T)Fakes[typeof(T)];

        public Broken(byte[] input, bool synchronousToo, params Type[] sound)
        {
            var services = new GameServices();
            foreach (var property in typeof(GameServices).GetProperties()) property.SetValue(services, Dependency(property.PropertyType));
            object Dependency(Type type)
            {
                if (!type.IsInterface) return null;
                // Its indexes are plain classes: the real one, unless its failure is what is tested.
                if (type == typeof(IPlayerVisibilityService) && !synchronousToo)
                    return new PlayerVisibilityService(A.Fake<ILogger<PlayerVisibilityService>>());
                var fake = Create.Fake(type);
                Fakes[type] = fake;
                if (sound.Contains(type)) return fake;
                void Fail(System.Reflection.MethodInfo method) { lock (Failed) Failed.Add($"{type.Name}.{method.Name}"); }
                if (synchronousToo)
                    A.CallTo(fake).Where(call => !call.Method.IsSpecialName).Invokes(call => Fail(call.Method))
                        .Throws(() => new InvalidOperationException("the database is down"));
                // An asynchronous method fails in its task, never in the caller's hands.
                A.CallTo(fake).Where(call => typeof(Task).IsAssignableFrom(call.Method.ReturnType)).WithNonVoidReturnType()
                    .ReturnsLazily(call =>
                    {
                        Fail(call.Method);
                        return Faulted(call.Method.ReturnType);
                    });
                return fake;
            }
            var network = Network = new NetworkService(A.Fake<ILogger<NetworkService>>(),
                Options.Create(new NetworkOptions { CipherKey = "broken-test-key", MaxFramesPerSecond = 0 }), Options.Create(new ServerOptions()),
                new SecurityNoService(Options.Create(new GameRuleOptions())), new Navislamia.Game.Services.Guilds.GuildUploadRelay());
            Wire = new StorageTestHarness.FrameConnection(input);
            Client = new GameClient(new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp),
                network, services) { Connection = Wire };
            var info = StorageTestHarness.Session(Client);
            info.CharacterHandle = 7;
            info.CharacterName = "Ana";
            info.AccountName = "ana";
            info.AccountId = 1;
            info.CharacterLevel = 100;
            info.CharacterHp = info.CharacterMaxHp = 100;
            info.CharacterGold = 1_000_000;
        }
    }

    private static object Faulted(Type task)
    {
        var failure = new InvalidOperationException("the database is down");
        return task == typeof(Task)
            ? Task.FromException(failure)
            : typeof(Task).GetMethods().Single(m => m is { Name: nameof(Task.FromException), IsGenericMethod: true })
                .MakeGenericMethod(task.GetGenericArguments()[0]).Invoke(null, new object[] { failure });
    }

    private static byte[] Frame(ushort id, byte[] body)
    {
        var frame = new byte[7 + body.Length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)frame.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(4), id);
        frame[6] = StorageTestHarness.Checksum(frame);
        body.CopyTo(frame, 7);
        return frame;
    }

    /// <summary>Every id the enumeration knows has its place in the dispatch: none reaches the exception at its end.</summary>
    [Test]
    public void No_declared_packet_is_without_an_arm()
    {
        var orphans = new List<string>();
        foreach (var packet in Enum.GetValues<GamePackets>().Distinct().Where(p => (ushort)p is not (15 or 16)))
        {
            var frame = Frame((ushort)packet, new byte[120]);
            var broken = new Broken(frame, synchronousToo: false);
            StorageTestHarness.Session(broken.Client).CharacterHandle = 0;
            try
            {
                broken.Client.OnDataReceived(frame.Length);
            }
            catch (Exception exception) when (exception.Message.StartsWith("Unknown Packet Type", StringComparison.Ordinal))
            {
                orphans.Add(packet.ToString());
            }
            catch (Exception)
            {
                // A fake behind the handler: the arm exists.
            }
        }

        orphans.Should().BeEmpty();
    }

    [Test]
    public async Task Every_request_is_read_to_the_end_whatever_fails_behind_it()
    {
        using var input = new MemoryStream();
        var bodies = new[] { new byte[] { 0 }, new byte[] { 1 }, new byte[] { 7, 0, 0, 0 } };
        foreach (var packet in FromClient)
        foreach (var length in Enumerable.Range(0, 60).Append(96 - 7).Append(103 - 7).Append(97 - 7))
        foreach (var pattern in bodies)
        {
            var body = Enumerable.Range(0, length).Select(i => pattern[i % pattern.Length]).ToArray();
            input.Write(Frame((ushort)packet, body));
        }

        var bytes = input.ToArray();
        var broken = new Broken(bytes, synchronousToo: false);
        broken.Client.OnDataReceived(bytes.Length);
        broken.Wire.BytesAvailable.Should().Be(0, "no request stops the loop");
        await Task.Delay(200);

        // The storm really reached the services behind the handlers.
        broken.Failed.Should().Contain(new[]
        {
            "IEquipmentService.EquipAsync", "IEquipmentService.UnequipAsync", "IInventoryService.ArrangeAsync",
            "IItemUseService.UseAsync", "IStorageService.HandleAsync", "IGroundItemService.TakeAsync"
        }, string.Join(", ", broken.Failed.Order()));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Leaving_the_world_saves_the_character_whatever_fails_on_the_way(bool byTheLobby)
    {
        var input = byTheLobby ? Frame((ushort)GamePackets.TM_CS_RETURN_LOBBY, Array.Empty<byte>()) : Array.Empty<byte>();
        var broken = new Broken(input, synchronousToo: true, typeof(ICharacterService));
        var characters = broken.Of<ICharacterService>();
        var saved = new TaskCompletionSource();
        A.CallTo(characters).Where(call => call.Method.Name == nameof(ICharacterService.SaveProgressAsync))
            .WithReturnType<Task>().Invokes(() => saved.TrySetResult()).Returns(Task.CompletedTask);

        if (byTheLobby) broken.Client.OnDataReceived(input.Length);
        else broken.Client.OnDisconnect();
        await saved.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Nothing was skipped because of what failed before it.
        broken.Failed.Should().Contain(new[]
        {
            "ICombatService.StopAttack", "ICreatureService.OnWorldExit", "IPlayerVisibilityService.LeaveWorld",
            "IPartyService.OnWorldExit", "IGuildService.OnWorldExitAsync", "IQuestService.LeaveWorldAsync"
        }, string.Join(", ", broken.Failed.Order()));
        if (byTheLobby)
        {
            StorageTestHarness.WaitFor(() => broken.Wire.Sent.Count > 0);
            StorageTestHarness.Session(broken.Client).CharacterHandle.Should().Be(0u);
            BinaryPrimitives.ReadUInt16LittleEndian(broken.Wire.Sent[^1].AsSpan(7)).Should().Be(23);
        }
    }

    /// <summary>A database that no longer answers holds the last save longer than the server may wait.</summary>
    [Test]
    public async Task A_character_whose_save_outlasts_the_stop_of_the_server_is_kept_in_a_file()
    {
        var broken = new Broken(Array.Empty<byte>(), synchronousToo: false, typeof(ICharacterService), typeof(ICreatureService));
        var info = StorageTestHarness.Session(broken.Client);
        (info.CharacterName, info.CharacterGold) = ("Outlasted", 4321);
        A.CallTo(broken.Of<ICharacterService>()).Where(call => call.Method.Name == nameof(ICharacterService.SaveProgressAsync))
            .WithReturnType<Task>().Returns(new TaskCompletionSource().Task);
        broken.Network.AuthorizedGameClients["ana"] = broken.Client;
        var folder = Path.Combine(Directory.GetCurrentDirectory(), "rescue");
        string[] Kept() => Directory.Exists(folder) ? Directory.GetFiles(folder, "*-Outlasted-*") : Array.Empty<string>();
        foreach (var old in Kept()) File.Delete(old);

        (await broken.Network.DisconnectPlayersAsync(TimeSpan.FromMilliseconds(500))).Should().BeFalse();

        var files = Kept();
        files.Select(file => file.Split('-')[^1]).Should().BeEquivalentTo("creatures.json", "character.json");
        File.ReadAllText(files.Single(file => file.EndsWith("character.json", StringComparison.Ordinal))).Should().Contain("4321");
        foreach (var file in files) File.Delete(file);
    }

    /// <summary>What was not loaded would be written empty over what the database holds.</summary>
    [Test]
    public async Task A_character_whose_entry_failed_leaves_unsaved()
    {
        var broken = new Broken(Array.Empty<byte>(), synchronousToo: false, typeof(ICharacterService));
        StorageTestHarness.Session(broken.Client).CharacterHandle = 0;
        broken.Client.TryBeginWorldEntry().Should().BeTrue();

        broken.Client.FailWorldEntry((ushort)GamePackets.TM_CS_LOGIN);
        broken.Client.EndWorldEntry();
        await broken.Client.LeaveForShutdownAsync().WaitAsync(TimeSpan.FromSeconds(5));

        BinaryPrimitives.ReadUInt16LittleEndian(broken.Wire.Sent[^1].AsSpan(9)).Should().Be((ushort)ResultCode.DBError);
        A.CallTo(broken.Of<ICharacterService>()).Where(call => call.Method.Name == nameof(ICharacterService.SaveProgressAsync))
            .MustNotHaveHappened();
        broken.Failed.Should().NotContain("ISkillCastService.SaveBuffsAsync").And.Contain("IGuildService.OnWorldExitAsync");
    }
}
