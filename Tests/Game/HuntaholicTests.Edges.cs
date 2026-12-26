using System;
using System.Buffers.Binary;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using FakeItEasy;
using FluentAssertions;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Services.Huntaholic;
using NUnit.Framework;

namespace Tests.Game;

/// <summary>HuntaHolic: the NPC's Lua functions, the refusals, and the ends of a hunt nobody chose.</summary>
public partial class HuntaholicTests
{
    private const string GoToLobby = "go_to_huntaholic( 10000, 1.0 )";

    private static string LastPage(GameClient client)
    {
        var frames = Frames(client, GamePackets.TM_SC_DIALOG);
        return frames.Count == 0 ? null : Encoding.ASCII.GetString(frames[^1]);
    }

    private static string[] Lines(GameClient client) => Frames(client, GamePackets.TM_SC_CHAT)
        .Select(f => Encoding.ASCII.GetString(f)).ToArray();

    [Test]
    public async Task TheNpcSendsToTheLobbyForAThousandRupeesAndNamesEachRefusal()
    {
        _service.HandlesDialog("go_to_huntaholic").Should().BeTrue();
        _service.HandlesDialog("open_storage").Should().BeFalse();

        async Task<GameClient> Ask(uint handle, Action<ConnectionInfo> with, float x = 50000)
        {
            var player = Player(handle, $"Hunter{handle}", x: x, y: x);
            StorageTestHarness.Session(player).CharacterGold = 5_000;
            with(StorageTestHarness.Session(player));
            await _service.SelectDialogAsync(player, "go_to_huntaholic", GoToLobby);
            return player;
        }

        var paid = await Ask(20, _ => { });
        (StorageTestHarness.Session(paid).X, StorageTestHarness.Session(paid).CharacterGold).Should().Be((1800f, 4_000L));
        BinaryPrimitives.ReadInt64LittleEndian(Frames(paid, GamePackets.TM_SC_GOLD_UPDATE).Single().AsSpan(7)).Should().Be(4_000);

        void Refused(GameClient player, string page, long gold = 5_000)
        {
            LastPage(player).Should().Contain(page);
            StorageTestHarness.Session(player).CharacterGold.Should().Be(gold, "a refusal costs nothing");
        }

        Refused(await Ask(21, i => i.CharacterGold = 999), "@90996942", 999);
        Refused(await Ask(22, i => i.PkMode = true), "@90996949");
        Refused(await Ask(23, i => i.CharacterLevel = 200), "@90996951");
        Refused(await Ask(24, _ => { }, x: 1800), "@90996945");

        var member = Player(25, "Gil", x: 50000, y: 50000);
        StorageTestHarness.Session(member).CharacterGold = 5_000;
        _parties.TryHandleCommand(member, "/pcreate Friends");
        await _service.SelectDialogAsync(member, "go_to_huntaholic", GoToLobby);
        Refused(member, "@90996948");
    }

    [TestCase(1, 20_000, 1100703)]
    [TestCase(2, 90_000, 1100702)]
    [TestCase(3, 200_000, 1100701)]
    public async Task AJpBoxCostsItsGrade(int grade, long cost, int item)
    {
        var player = Player(1, "Ana");
        var info = StorageTestHarness.Session(player);
        info.CharacterJp = cost - 1;
        await _service.SelectDialogAsync(player, "hunterholic_jpbox_sell", $"hunterholic_jpbox_sell( {grade} )");
        Lines(player).Should().ContainSingle(l => l.Contains("@91000273"));
        info.CharacterJp.Should().Be(cost - 1);
        A.CallTo(() => _characters.AddItemAsync(A<string>._, A<int>._, A<long>._)).MustNotHaveHappened();

        info.CharacterJp = cost + 5;
        await _service.SelectDialogAsync(player, "hunterholic_jpbox_sell", $"hunterholic_jpbox_sell( {grade} )");
        info.CharacterJp.Should().Be(5);
        A.CallTo(() => _characters.AddItemAsync("Ana", item, 1)).MustHaveHappenedOnceExactly();
        Lines(player).Should().ContainSingle(l => l.Contains("@91000272"));
    }

    [Test]
    public async Task AJpBoxThatCannotBeGivenIsNotPaid()
    {
        var player = Player(1, "Ana");
        StorageTestHarness.Session(player).CharacterJp = 30_000;
        foreach (var trigger in new[] { "hunterholic_jpbox_sell( 9 )", "hunterholic_jpbox_sell( x )", "hunterholic_jpbox_sell" })
            await _service.SelectDialogAsync(player, "hunterholic_jpbox_sell", trigger);
        Frames(player, GamePackets.TM_SC_EXP_UPDATE).Should().BeEmpty("no such grade");

        A.CallTo(() => _characters.AddItemAsync(A<string>._, A<int>._, A<long>._)).Returns(Task.FromResult<ItemEntity>(null));
        await _service.SelectDialogAsync(player, "hunterholic_jpbox_sell", "hunterholic_jpbox_sell( 1 )");
        StorageTestHarness.Session(player).CharacterJp.Should().Be(30_000);
        Frames(player, GamePackets.TM_SC_EXP_UPDATE).Should().HaveCount(2, "taken, then given back");
    }

    [Test]
    public void OutsideTheAreaNoRoomRequestIsAnswered()
    {
        var stranger = Player(9, "Fay", x: 50000, y: 50000);
        _service.InstanceList(stranger, 1);
        LastResult(stranger).Should().Be(((ushort)4000, (ushort)ResultCode.AccessDenied, 0));
        _service.BeginHunting(stranger);
        LastResult(stranger).Result.Should().Be((ushort)ResultCode.AccessDenied);

        var looker = Player(10, "Gus");
        _service.InstanceList(looker, -1);
        LastResult(looker).Result.Should().Be((ushort)ResultCode.InvalidArgument);
    }

    [Test]
    public void AHuntNeedsAnEntryFromEveryMemberAndItsLeader()
    {
        var (leader, member) = Room();
        StorageTestHarness.Session(leader).HuntaholicEnterCount = 0;
        _service.BeginHunting(leader);
        LastResult(leader).Result.Should().Be((ushort)ResultCode.NotEnoughBullet);

        StorageTestHarness.Session(leader).HuntaholicEnterCount = 12;
        StorageTestHarness.Session(member).HuntaholicEnterCount = 0;
        _service.BeginHunting(leader);
        StorageTestHarness.Session(member).HuntaholicEnterCount = 12;
        _service.BeginHunting(member);
        _now += 1000;
        _service.Process(_now);
        _world.WithinRange(9000, 1800, 1000).Should().BeEmpty("neither start counted");
        StorageTestHarness.Session(leader).HuntaholicEnterCount.Should().Be(12);
    }

    [Test]
    public void TheHuntersAreWarnedOnceBeforeTheEnd()
    {
        var (leader, member, _) = Hunting();
        _now += (uint)(1500 * 100 - HuntaholicRules.EndNoticeTicks + 1);
        _service.Process(_now);
        _service.Process(_now + 100);
        foreach (var client in new[] { leader, member })
            Lines(client).Should().ContainSingle(l => l.Contains("@1111"));
        Frames(leader, GamePackets.TM_SC_HUNTAHOLIC_HUNTING_SCORE).Should().BeEmpty("the hunt goes on");
    }

    [Test]
    public void ADeadHunterRaisedLeavesTheHuntFailedByDeath()
    {
        var (leader, member, _) = Hunting();
        var info = StorageTestHarness.Session(member);
        info.CharacterHp = 0;

        _events.TryResurrect(member).Should().BeTrue();

        Frames(member, GamePackets.TM_SC_HUNTAHOLIC_HUNTING_SCORE).Single()[47].Should().Be((byte)HuntingResult.FailedByDeath);
        info.CharacterHp.Should().Be(info.CharacterMaxHp);
        (info.X < 3600, info.Layer).Should().Be((true, (byte)0));
        info.HuntaholicEnterCount.Should().Be(11, "a death costs no entry more");
        A.CallTo(() => _casts.ApplyState(member, A<int>._, A<int>._, A<uint>._)).MustNotHaveHappened();
        _parties.PartyIdOf(member).Should().Be(0);
        _parties.PartyIdOf(leader).Should().NotBe(0, "the others hunt on");

        StorageTestHarness.Session(leader).X = 50000;
        _events.TryResurrect(leader).Should().BeFalse("outside HuntaHolic, the ordinary resurrection");
    }

    [Test]
    public void ARoomLeftByAWarpFromTheLobbyIsLeftWithoutAPenalty()
    {
        var (leader, member) = Room();
        _warp.Warp(leader, 50000, 50000, 0);
        _parties.PartyIdOf(leader).Should().Be(0);
        _parties.IsPartyLeader(_parties.PartyIdOf(member), member).Should().BeTrue("the room goes to the one who stays");
        StorageTestHarness.Session(leader).HuntaholicEnterCount.Should().Be(12);
        LastResult(leader).Request.Should().Be((ushort)4005);
    }

    [Test]
    public void ARoomLeftDuringItsCountdownCostsAnEntryMore()
    {
        var (leader, member) = Room();
        _service.BeginHunting(leader);
        _warp.Warp(member, 50000, 50000, 0);
        _parties.PartyIdOf(member).Should().Be(0);
        StorageTestHarness.Session(member).HuntaholicEnterCount.Should().Be(11, "the entry of the start is lost");
    }

    [Test]
    public void ADisconnectionRetiresFromTheHuntAndEmptiesTheRoom()
    {
        var (leader, member, _) = Hunting();
        _service.OnWorldExit(member);
        StorageTestHarness.Session(member).HuntaholicEnterCount.Should().Be(10, "retired");
        StorageTestHarness.Session(leader).CharacterHp = 0;
        _service.OnWorldExit(leader);
        StorageTestHarness.Session(leader).HuntaholicEnterCount.Should().Be(11, "dead, not retired");
        _world.WithinRange(9000, 1800, 1000).Should().BeEmpty("the last one out ends the hunt");
    }

    [Test]
    public void TheLobbyWindowOpensOnTheContact()
    {
        var player = Player(1, "Ana");
        _events.ShowLobbyWindow(player, 0x40000005);
        var frame = Frames(player, GamePackets.TM_SC_DIALOG).Single();
        BinaryPrimitives.ReadInt32LittleEndian(frame.AsSpan(7)).Should().Be(HuntaholicDefaults.LobbyDialogType);
        BinaryPrimitives.ReadUInt32LittleEndian(frame.AsSpan(11)).Should().Be(0x40000005);
    }

    [Test]
    public void APartyIsLeftForAnInstanceGame()
    {
        var (a, b, c) = (Player(30, "Hal", x: 50000, y: 50000), Player(31, "Ida", x: 50000, y: 50000), Player(32, "Jon"));
        _parties.LeaveForInstanceGame(a);
        _parties.TryHandleCommand(a, "/pcreate Trio");
        _parties.TryHandleCommand(a, "/pinvite Ida");
        var invite = Lines(b).Single(l => l.Contains("INVITE|"));
        var fields = invite[invite.IndexOf("INVITE|", StringComparison.Ordinal)..].TrimEnd('\0').Split('|');
        _parties.TryHandleCommand(b, $"/pjoin {fields[3]} {fields[4]}");
        _parties.PartyIdOf(b).Should().Be(_parties.PartyIdOf(a)).And.NotBe(0);
        _parties.TryHandleCommand(a, "/pinvite Jon");
        Lines(a).Should().Contain(l => l.Contains("ERROR_TARGET_IN_HUNTAHOLIC"));

        _parties.LeaveForInstanceGame(a);
        _parties.PartyIdOf(a).Should().Be(0);
        _parties.IsPartyLeader(_parties.PartyIdOf(b), b).Should().BeTrue("the next member leads");
        _parties.LeaveForInstanceGame(b);
        _parties.PartyIdOf(b).Should().Be(0, "alone, the party ends");
        _parties.TryHandleCommand(c, "/pcreate Lobby");
        Lines(c).Should().Contain(l => l.Contains("ERROR_IN_HUNTAHOLIC"));
    }
}
