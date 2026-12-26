using System.Globalization;
using FakeItEasy;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Navislamia.Game.DataAccess.Contexts;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Combat;
using Navislamia.Game.Services.Creatures;
using Navislamia.Game.Services.Movement;

namespace Tests.Game;

/// <summary>What keeps a modified client from duplicating or inventing what a session holds.</summary>
[TestFixture]
public class SessionIntegrityTests
{
    [TestCase(GamePackets.TM_CS_LOGIN)] [TestCase(GamePackets.TM_CS_CREATE_CHARACTER)]
    [TestCase(GamePackets.TM_CS_DELETE_CHARACTER)] [TestCase(GamePackets.TM_CS_CHECK_CHARACTER_NAME)]
    [TestCase(GamePackets.TM_CS_ACCOUNT_WITH_AUTH)]
    public void The_requests_of_the_character_selection_end_at_the_world(GamePackets id)
    {
        ClientGate.Allows((ushort)id, false, false, false, false).Should().BeTrue();
        ClientGate.Allows((ushort)id, true, false, false, false).Should().BeFalse();
    }

    // trading, storage, booth
    [TestCase(GamePackets.TM_CS_SELL_ITEM, false, false, false)] [TestCase(GamePackets.TM_CS_DROP_ITEM, false, false, false)]
    [TestCase(GamePackets.TM_CS_MOVE_REQUEST, false, false, false)] [TestCase(GamePackets.TM_CS_AUCTION_REGISTER, false, false, false)]
    [TestCase(GamePackets.TM_CS_MIX, false, true, false)] [TestCase(GamePackets.TM_CS_ERASE_ITEM, false, true, false)]
    [TestCase(GamePackets.TM_CS_STORAGE, true, true, false)] [TestCase(GamePackets.TM_TRADE, true, true, false)]
    [TestCase(GamePackets.TM_CS_CHAT_REQUEST, true, true, true)] [TestCase(GamePackets.TM_CS_STOP_BOOTH, true, true, true)]
    [TestCase(GamePackets.TM_CS_LOGOUT, true, true, true)] [TestCase(GamePackets.TM_CS_RETURN_LOBBY, true, true, true)]
    [TestCase(GamePackets.TM_CS_RESURRECTION, true, true, true)] [TestCase(GamePackets.TM_TIMESYNC, true, true, true)]
    public void A_trade_the_storage_and_a_booth_suspend_what_touches_the_items(GamePackets id, bool trading, bool storage, bool booth)
    {
        ClientGate.Allows((ushort)id, true, false, false, false).Should().BeTrue();
        ClientGate.Allows((ushort)id, true, true, false, false).Should().Be(trading);
        ClientGate.Allows((ushort)id, true, false, true, false).Should().Be(storage);
        ClientGate.Allows((ushort)id, true, false, false, true).Should().Be(booth);
    }

    [TestCase(GamePackets.TM_CS_PUTON_ITEM, 9)] [TestCase(GamePackets.TM_CS_PUTOFF_ITEM, 5)] [TestCase(GamePackets.TM_CS_DROP_ITEM, 8)]
    [TestCase(GamePackets.TM_CS_ERASE_ITEM, 13)] [TestCase(GamePackets.TM_CS_CONTACT, 4)] [TestCase(GamePackets.TM_CS_BUY_ITEM, 6)]
    [TestCase(GamePackets.TM_CS_SELL_ITEM, 6)] [TestCase(GamePackets.TM_CS_TAKE_ITEM, 8)] [TestCase(GamePackets.TM_CS_STORAGE, 13)]
    public void The_dead_and_the_stunned_do_nothing_with_their_items(GamePackets id, int payload)
    {
        var frame = new byte[7 + payload];
        BitConverter.TryWriteBytes(frame, frame.Length);
        BitConverter.TryWriteBytes(frame.AsSpan(4), (ushort)id);
        frame[6] = StorageTestHarness.Checksum(frame);
        var connection = new StorageTestHarness.FrameConnection(frame);
        var client = StorageTestHarness.NewGameClient(connection);
        StorageTestHarness.Session(client).CharacterHandle = 7;

        client.OnDataReceived(connection.BytesAvailable);

        var answer = connection.Sent.Should().ContainSingle().Subject;
        (BitConverter.ToUInt16(answer, 7), BitConverter.ToUInt16(answer, 9)).Should().Be(((ushort)id, (ushort)ResultCode.NotActable));
    }

    [Test]
    public void A_session_whose_exit_is_saved_neither_spends_nor_receives()
    {
        var info = new ConnectionInfo { CharacterGold = 100, CharacterJp = 50 };

        var saved = info.CloseProgress();

        saved.Gold.Should().Be(100);
        saved.Jp.Should().Be(50);
        info.TryDebitGold(1).Should().BeFalse();
        info.TryCreditGold(1, GoldRules.MaxCarried).Should().BeFalse();
        info.TrySpendJp(1).Should().BeFalse();
        info.OpenProgress();
        info.TryDebitGold(1).Should().BeTrue();
        info.TrySpendJp(1).Should().BeTrue();
    }

    [Test]
    public async Task Leaving_waits_for_what_is_under_way_and_starts_nothing_more()
    {
        var info = new ConnectionInfo();
        var trade = info.Settle();
        var sale = info.Settle();

        var left = info.LeaveAsync();

        info.Settle().Should().BeNull();
        trade.Dispose();
        trade.Dispose();
        left.IsCompleted.Should().BeFalse("the sale is still running");
        sale.Dispose();
        await left.WaitAsync(TimeSpan.FromSeconds(2));
        info.OpenProgress();
        info.Settle().Should().NotBeNull();
    }

    [Test]
    public void Jp_are_spent_once_however_many_requests_ask_for_them()
    {
        var info = new ConnectionInfo { CharacterJp = 100 };

        Parallel.For(0, 50, _ => info.TrySpendJp(30));

        info.CharacterJp.Should().Be(10);
        info.TrySpendJp(-5).Should().BeFalse("a negative cost would give JP");
        info.RefundJp(30);
        info.CharacterJp.Should().Be(40);
    }

    [Test]
    public async Task The_progress_is_read_when_its_turn_comes_not_when_it_is_asked_for()
    {
        var character = new CharacterEntity { CharacterName = "Saver" };
        var repository = A.Fake<ICharacterRepository>();
        A.CallTo(() => repository.GetCharacterByNameAsync("Saver")).Returns(character);
        var gate = new CharacterGate();
        var service = Service(repository, gate);
        var info = new ConnectionInfo { CharacterGold = 1_000 };
        var deposit = new TaskCompletionSource();
        var ahead = gate.RunAsync("Saver", async () => { await deposit.Task; info.TryDebitGold(900); });

        var save = service.SaveProgressAsync("Saver", info.ReadProgress);
        save.IsCompleted.Should().BeFalse();
        deposit.SetResult();
        await Task.WhenAll(ahead, save);

        character.Gold.Should().Be(100, "the deposit ahead in the queue has already taken 900");
    }

    [Test]
    public async Task Consuming_more_than_the_pile_holds_takes_nothing()
    {
        var item = new ItemEntity { Id = 7, Amount = 4, Idx = 1 };
        var repository = A.Fake<ICharacterRepository>();
        repository.Holds("Eater", new CharacterEntity { CharacterName = "Eater", Items = [item] });

        (await Service(repository, new CharacterGate()).ConsumeItemAsync("Eater", 7, 6)).Should().BeNull();

        item.Amount.Should().Be(4);
    }

    [Test]
    public async Task Two_characters_never_share_a_name_whatever_its_case()
    {
        var options = new DbContextOptionsBuilder<TelecasterContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        var service = new CharacterService(A.Fake<IStarterItemsRepository>(), new CharacterRepositoryFactory(options),
            new CharacterGate(), A.Fake<ILogger<CharacterService>>());

        var created = await Task.WhenAll(new[] { "Twin", "TWIN", "twin", "Twin" }.Select(name =>
            service.CreateCharacterAsync(new CharacterEntity { CharacterName = name, Race = 3, Items = [] })));

        created.Count(c => c is not null).Should().Be(1);
        (await service.CharacterExistsAsync("tWiN")).Should().BeTrue();
    }

    [Test]
    public void The_world_is_entered_once()
    {
        var client = StorageTestHarness.NewGameClient(new StorageTestHarness.FrameConnection([]));

        client.TryBeginWorldEntry().Should().BeTrue();
        client.TryBeginWorldEntry().Should().BeFalse("the first entry is still loading");
        client.EndWorldEntry();
        StorageTestHarness.Session(client).CharacterHandle = 5;
        client.TryBeginWorldEntry().Should().BeFalse("the character is in the world");
        StorageTestHarness.Session(client).CharacterHandle = 0;
        client.TryBeginWorldEntry().Should().BeTrue();
    }

    [Test]
    public void The_lead_claimed_over_the_estimate_adds_up_and_is_forgotten_slowly()
    {
        var lead = new WalkLead();

        lead.Take(500, 120, 1_000).Should().BeTrue("the official rule allows one claim of 525");
        lead.Take(500, 120, 1_010).Should().BeFalse("but not one after another");
        lead.Take(float.NaN, 120, 1_010).Should().BeFalse();
        // 120 / 30 = 4 units per tick, a third of it forgotten: 500 units take 375 ticks.
        lead.Take(500, 120, 1_400).Should().BeTrue();
        for (uint i = 0; i < 100; i++) lead.Take(5, 120, 2_000 + i * 50).Should().BeTrue("an honest walker is never far off");
    }

    [TestCase(6006, 0, "", ActionBlock.Everything)] [TestCase(6007, 0, "", ActionBlock.Move)]
    [TestCase(13023, 0, "", ActionBlock.Move)] [TestCase(6013, 0, "", ActionBlock.Magic)]
    [TestCase(6016, 0, "", ActionBlock.Attack)] [TestCase(12678, 0, "0,1", ActionBlock.Move)]
    [TestCase(12678, 0, "0,0", ActionBlock.None)] [TestCase(1, 0, "1,1,1", ActionBlock.None)]
    [TestCase(1, 82, "1", ActionBlock.Everything)] [TestCase(1, 82, "0,1,0,1", ActionBlock.Move | ActionBlock.Skill)]
    [TestCase(1, 82, "0,0,1,0,1", ActionBlock.Attack | ActionBlock.Magic)]
    [TestCase(1, 104, "9,1,1,0", ActionBlock.Move | ActionBlock.Attack)] [TestCase(1, 104, "9,0,0,1", ActionBlock.Skill)]
    [TestCase(1, 104, "9,0,0,2", ActionBlock.Magic)]
    [TestCase(1, 104, "9,0,0,3", ActionBlock.Skill | ActionBlock.Magic)] [TestCase(1, 104, "9,0,0,0,0,1", ActionBlock.Item)]
    [TestCase(1, 114, "", ActionBlock.Skill | ActionBlock.Magic)] [TestCase(1, 114, "0,0,1", ActionBlock.None)]
    [TestCase(1, 1, "1,1,1", ActionBlock.None)]
    public void A_state_forbids_what_the_official_flags_say(int state, int effect, string values, ActionBlock expected)
    {
        var parsed = values.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(v => decimal.Parse(v, CultureInfo.InvariantCulture)).ToArray();

        AttackMechanics.Blocks(state, effect, parsed).Should().Be(expected);
    }

    [TestCase(100, 0f, 100)] [TestCase(100, 35f, 100)] [TestCase(100, 36f, 120)] [TestCase(100, 480f, 150)]
    [TestCase(200, 480f, 255)]
    public void A_creature_left_behind_hurries(byte master, float behind, byte expected)
        => CreatureRules.FollowSpeed(master, behind).Should().Be(expected);

    private static CharacterService Service(ICharacterRepository repository, CharacterGate gate)
    {
        var factory = A.Fake<ICharacterRepositoryFactory>();
        A.CallTo(() => factory.Create()).Returns(repository);
        return new CharacterService(A.Fake<IStarterItemsRepository>(), factory, gate, A.Fake<ILogger<CharacterService>>());
    }
}
