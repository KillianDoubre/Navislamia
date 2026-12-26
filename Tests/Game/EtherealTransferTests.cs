#nullable disable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using FakeItEasy;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Creatures;
using NUnit.Framework;

namespace Tests.Game;

/// <summary>The ethereal stone poured into equipment: one item (263) or everything worn (264).</summary>
[TestFixture]
public class EtherealTransferTests
{
    private const int Blade = 112101, Boss = 307001, Potion = 602001;
    private const uint Ana = 1, Bob = 2;
    private const ushort One = (ushort)GamePackets.TM_CS_TRANSMIT_ETHEREAL_DURABILITY;
    private const ushort All = (ushort)GamePackets.TM_CS_TRANSMIT_ETHEREAL_DURABILITY_TO_EQUIPMENT;

    private sealed class Catalog : IItemMatchCatalog
    {
        public bool TryGetFields(long code, out ItemMatchFields fields)
        {
            fields = code switch
            {
                Blade => new ItemMatchFields(Blade, ItemGroup.Weapon, ItemType.OnehandSword, 1, ItemWearType.Weapon)
                    { Mix = ItemMixFields.Empty with { MaxEtherealDurability = 1_000_000 } },
                Boss => new ItemMatchFields(Boss, ItemGroup.EquipmentOnBelt, default, 1, ItemWearType.None)
                    { Mix = ItemMixFields.Empty with { MaxEtherealDurability = 1_000_000 } },
                Potion => new ItemMatchFields(Potion, ItemGroup.Etc, default, 1, ItemWearType.None) { Mix = ItemMixFields.Empty },
                _ => default
            };
            return fields.Id != 0;
        }
    }

    private DbContextOptions<TelecasterContext> _options;
    private CharacterService _characters;
    private StorageTestHarness.FrameConnection _connection;
    private GameClient _client;
    private CraftingSocleService _service;

    [SetUp]
    public async Task SetUp()
    {
        _options = new DbContextOptionsBuilder<TelecasterContext>().UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning)).Options;
        _characters = new CharacterService(A.Fake<IStarterItemsRepository>(), new CharacterRepositoryFactory(_options),
            new CharacterGate(), A.Fake<ILogger<CharacterService>>(), itemTemplates: new Catalog());
        await using var db = new TelecasterContext(_options);
        db.Characters.Add(new CharacterEntity { Id = Ana, CharacterName = "Ana", AccountId = 7, AccountName = "ana", EtherealStoneDurability = 500_000 });
        db.Characters.Add(new CharacterEntity { Id = Bob, CharacterName = "Bob", AccountId = 8, AccountName = "bob" });
        await db.SaveChangesAsync();

        _connection = new StorageTestHarness.FrameConnection(Array.Empty<byte>());
        _client = StorageTestHarness.NewGameClient(_connection);
        var session = StorageTestHarness.Session(_client);
        session.CharacterName = "Ana";
        session.CharacterHandle = 77;
        session.EtherealStone = 500_000;
        _service = new CraftingSocleService(_characters, A.Fake<IMixResourceCatalog>(), new Catalog());
    }

    private async Task<uint> ItemAsync(int durability, ItemWearType wear = ItemWearType.None, int code = Blade, uint owner = Ana,
        ItemFlag flag = 0, long? summon = null)
    {
        await using var db = new TelecasterContext(_options);
        var item = new ItemEntity
        {
            CharacterId = owner, ItemResourceId = code, Amount = 1, Level = 1, EtherealDurability = durability, WearInfo = wear, Flag = flag,
            EquippedBySummonId = (int?)summon, Idx = await db.Items.CountAsync() + 1
        };
        db.Items.Add(item);
        await db.SaveChangesAsync();
        return (uint)item.Id;
    }

    private async Task<int> DurabilityAsync(uint id)
    {
        await using var db = new TelecasterContext(_options);
        return (await db.Items.AsNoTracking().SingleAsync(item => item.Id == id)).EtherealDurability;
    }

    private async Task<int> StoneAsync()
    {
        await using var db = new TelecasterContext(_options);
        return (await db.Characters.AsNoTracking().SingleAsync(character => character.Id == Ana)).EtherealStoneDurability;
    }

    private static byte[] Frame(ushort id, int length, Action<byte[]> body)
    {
        var frame = new byte[length];
        BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)length);
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(4), id);
        body(frame);
        return frame;
    }

    private Task OneAsync(uint handle) =>
        _service.HandleAsync(_client, One, Frame(One, 11, f => BinaryPrimitives.WriteUInt32LittleEndian(f.AsSpan(7), handle)));

    private Task AllAsync(float rate) =>
        _service.HandleAsync(_client, All, Frame(All, 11, f => BinaryPrimitives.WriteSingleLittleEndian(f.AsSpan(7), rate)));

    private static ushort IdOf(byte[] frame) => BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(4));

    private ResultCode? Answer() => _connection.Sent.Where(frame => IdOf(frame) == (ushort)GamePackets.TM_SC_RESULT)
        .Select(frame => (ResultCode?)BinaryPrimitives.ReadUInt16LittleEndian(frame.AsSpan(9))).SingleOrDefault();

    private string[] Lines() => _connection.Sent.Where(frame => IdOf(frame) == (ushort)GamePackets.TM_SC_CHAT)
        .Select(frame => Encoding.ASCII.GetString(frame)).ToArray();

    [TestCase(400_000, 1_000_000, 10_000_000, 1.0, 60, TestName = "Points_what_is_missing")]
    [TestCase(400_000, 1_000_000, 500_000, 1.0, 49, TestName = "Points_leaves_one_point_in_the_stone")]
    [TestCase(400_000, 1_000_000, 19_999, 1.0, 0, TestName = "Points_an_almost_empty_stone_gives_nothing")]
    [TestCase(400_000, 1_000_000, 0, 1.0, 0, TestName = "Points_an_empty_stone_gives_nothing")]
    [TestCase(0, 1_000_000, 10_000_000, 1.0, 0, TestName = "Points_a_worn_out_item_takes_nothing")]
    [TestCase(995_000, 1_000_000, 10_000_000, 1.0, 0, TestName = "Points_less_than_a_point_missing")]
    [TestCase(1_200_000, 1_000_000, 10_000_000, 1.0, 0, TestName = "Points_an_item_above_its_maximum")]
    [TestCase(400_000, 1_000_000, 10_000_000, 0.5, 10, TestName = "Points_up_to_the_rate")]
    [TestCase(600_000, 1_000_000, 10_000_000, 0.5, 0, TestName = "Points_already_over_the_rate")]
    [TestCase(400_000, 1_000_000, 10_000_000, 5.0, 0, TestName = "Points_a_rate_over_one_gives_nothing")]
    public void Points(int current, int max, long stone, double rate, int expected) =>
        EtherealTransfer.Points(current, max, stone, (decimal)rate).Should().Be(expected);

    [Test]
    public async Task One_item_is_refilled_and_the_stone_pays()
    {
        var blade = await ItemAsync(800_000);

        await OneAsync(blade);

        (await DurabilityAsync(blade), await StoneAsync()).Should().Be((1_000_000, 300_000));
        StorageTestHarness.Session(_client).EtherealStone.Should().Be(300_000);
        _connection.Sent.Select(IdOf).Should().Equal((ushort)GamePackets.TM_SC_INVENTORY, (ushort)GamePackets.TM_SC_PROPERTY,
            (ushort)GamePackets.TM_SC_CHAT, (ushort)GamePackets.TM_SC_RESULT);
        Lines().Single().Should().Contain("@7901").And.Contain("20");
        Answer().Should().Be(ResultCode.Success);
    }

    [Test]
    public async Task Requests_sent_together_never_spend_a_point_twice()
    {
        var blades = new[] { await ItemAsync(100_000), await ItemAsync(100_000), await ItemAsync(100_000) };

        await Task.WhenAll(blades.Concat(blades).Select(OneAsync));

        var given = 0;
        foreach (var blade in blades) given += await DurabilityAsync(blade) - 100_000;
        (given, await StoneAsync()).Should().Be((490_000, 10_000));
    }

    [Test]
    public async Task An_item_that_cannot_take_any_is_refused()
    {
        foreach (var item in new[] { await ItemAsync(0), await ItemAsync(1_000_000), await ItemAsync(5, code: Potion) })
        {
            _connection.Sent.Clear();
            await OneAsync(item);
            Answer().Should().Be(ResultCode.NotActable);
            _connection.Sent.Should().ContainSingle();
        }

        (await StoneAsync()).Should().Be(500_000);
    }

    [Test]
    public async Task Another_players_item_an_unknown_one_and_a_farmed_card_do_not_exist()
    {
        var others = await ItemAsync(100_000, owner: Bob);
        var farmed = await ItemAsync(100_000, flag: CreatureFarmRules.WithFarmedSummon(0));
        foreach (var handle in new[] { others, farmed, 0u, 999u })
        {
            _connection.Sent.Clear();
            await OneAsync(handle);
            Answer().Should().Be(ResultCode.NotExist);
        }

        (await DurabilityAsync(others), await StoneAsync()).Should().Be((100_000, 500_000));
    }

    [Test]
    public async Task Everything_worn_is_refilled_in_order_without_an_answer()
    {
        var spare = await ItemAsync(700_000, ItemWearType.SpareWeapon);
        var boss = await ItemAsync(900_000, code: Boss);
        var weapon = await ItemAsync(900_000, ItemWearType.Weapon);
        var armor = await ItemAsync(100_000, ItemWearType.Armor);
        var bag = await ItemAsync(100_000);
        var creatures = await ItemAsync(100_000, ItemWearType.Weapon, summon: 5);
        var outOfReach = await ItemAsync(100_000, (ItemWearType)14);
        StorageTestHarness.Session(_client).BeltItemIds = new long[] { boss };

        await AllAsync(1f);

        (await DurabilityAsync(spare), await DurabilityAsync(boss), await DurabilityAsync(weapon)).Should().Be((1_000_000, 1_000_000, 990_000));
        // 30 + 10 of the 49 available points went first, the weapon took 9 at most: the armour gets what is left.
        (await StoneAsync()).Should().Be(10_000);
        (await DurabilityAsync(armor)).Should().Be(100_000);
        foreach (var untouched in new[] { bag, creatures, outOfReach }) (await DurabilityAsync(untouched)).Should().Be(100_000);
        Answer().Should().BeNull();
        Lines().Should().HaveCount(3);
    }

    [Test]
    public async Task Equipment_is_only_refilled_up_to_the_rate()
    {
        var weapon = await ItemAsync(300_000, ItemWearType.Weapon);
        var armor = await ItemAsync(600_000, ItemWearType.Armor);

        await AllAsync(0.5f);

        (await DurabilityAsync(weapon), await DurabilityAsync(armor), await StoneAsync()).Should().Be((500_000, 600_000, 300_000));
    }

    [TestCase(0f)]
    [TestCase(-1f)]
    [TestCase(1.5f)]
    [TestCase(float.NaN)]
    [TestCase(float.PositiveInfinity)]
    public async Task A_rate_the_client_cannot_write_is_refused(float rate)
    {
        var weapon = await ItemAsync(300_000, ItemWearType.Weapon);

        await AllAsync(rate);

        Answer().Should().Be(ResultCode.InvalidArgument);
        (await DurabilityAsync(weapon)).Should().Be(300_000);
    }

    [Test]
    public async Task Malformed_frames_are_refused_and_nothing_is_said_outside_the_world()
    {
        await _service.HandleAsync(_client, All, Frame(All, 12, f => BinaryPrimitives.WriteSingleLittleEndian(f.AsSpan(7), 1f)));
        Answer().Should().Be(ResultCode.InvalidArgument);
        _connection.Sent.Clear();
        await _service.HandleAsync(_client, One, Frame(One, 10, _ => { }));
        Answer().Should().Be(ResultCode.InvalidArgument);

        _connection.Sent.Clear();
        StorageTestHarness.Session(_client).CharacterHandle = 0;
        await AllAsync(1f);
        _connection.Sent.Should().BeEmpty();
    }

    [Test]
    public async Task A_database_failure_is_answered()
    {
        var failing = A.Fake<ICharacterService>();
        A.CallTo(() => failing.TransmitEtherealAsync(A<string>._, A<uint>._)).ThrowsAsync(new InvalidOperationException());
        _service = new CraftingSocleService(failing, A.Fake<IMixResourceCatalog>(), new Catalog());

        await OneAsync(1);

        Answer().Should().Be(ResultCode.DBError);
    }
}
