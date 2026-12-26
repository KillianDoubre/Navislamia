using System;
using System.Buffers.Binary;
using System.Linq;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Navislamia.Configuration.Options;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Services;

namespace Tests.Game;

/// <summary>Who may leave the world at once (StructPlayer::CanLogoutNow, onRequestLogoutTimer).</summary>
[TestFixture]
public class LogoutServiceTests
{
    private const uint Delay = 1000;

    [TestCase(false, false, 0, false, ExpectedResult = true, TestName = "Anybody leaves a field")]
    [TestCase(false, false, 0, true, ExpectedResult = false, TestName = "Unless the server limits the fields")]
    [TestCase(false, true, 0, true, ExpectedResult = true, TestName = "A limited field is no town")]
    [TestCase(true, true, 0, false, ExpectedResult = false, TestName = "The PK mode waits even in a town")]
    [TestCase(false, false, 99, false, ExpectedResult = true, TestName = "A few points of immorality do not wait")]
    [TestCase(false, false, 100, false, ExpectedResult = false, TestName = "A murderer waits in a field")]
    [TestCase(false, true, 5000, false, ExpectedResult = true, TestName = "A murderer leaves a town")]
    public bool Without_a_request(bool pk, bool town, int immoral, bool limited) =>
        LogoutRules.CanLeave(Delay, pk, town, immoral, limited, null, 50_000);

    [Test]
    public void The_permission_comes_after_the_wait_and_lasts_ten_seconds()
    {
        bool At(uint now) => LogoutRules.CanLeave(Delay, true, false, 0, false, 50_000, now);
        At(50_000).Should().BeFalse();
        At(50_999).Should().BeFalse();
        At(51_000).Should().BeTrue();
        At(52_000).Should().BeTrue();
        At(52_001).Should().BeFalse("it must be asked again");

        LogoutRules.CanLeave(0, true, false, 5000, true, null, 1).Should().BeTrue("no delay, no wait");
        LogoutRules.CanLeave(Delay, true, false, 0, false, uint.MaxValue - 499, 500).Should().BeTrue("the clock wraps");
    }

    [TestCase((short)1, true)]
    [TestCase((short)10, true)]
    [TestCase((short)2, false)]
    [TestCase((short)0, false)]
    public void A_town_is_a_town_or_the_flea_market(short type, bool expected) =>
        LogoutRules.IsTown(type).Should().Be(expected);

    private static (LogoutService Service, Navislamia.Game.Network.Clients.ConnectionInfo Info) Build(int delay)
    {
        var rules = A.Fake<IOptionsMonitor<GameRuleOptions>>();
        A.CallTo(() => rules.CurrentValue).Returns(new GameRuleOptions { LogoutDelaySeconds = delay });
        var client = StorageTestHarness.NewGameClient(new StorageTestHarness.FrameConnection(Array.Empty<byte>()));
        var info = StorageTestHarness.Session(client);
        info.CharacterHandle = 7;
        info.PkMode = true;
        return (new LogoutService(A.Fake<IPkFieldService>(), rules), info);
    }

    [Test]
    public void A_player_in_pk_mode_is_told_to_wait_and_lingers_if_it_does_not()
    {
        var (service, info) = Build(10);
        service.Request(info).Should().Be(10);
        service.CanLeave(info).Should().BeFalse();
        service.Linger(info).Should().Be(TimeSpan.FromSeconds(10));

        info.LogoutRequestedAt = unchecked(ServerClock.Now - 1100);
        service.CanLeave(info).Should().BeTrue("it waited");
        service.Linger(info).Should().Be(TimeSpan.Zero);
        service.Request(info).Should().Be(10, "asking again starts the wait again");

        info.PkMode = false;
        service.Request(info).Should().Be(0);
        info.PkMode = true;
        info.CharacterHandle = 0;
        service.Linger(info).Should().Be(TimeSpan.Zero, "nobody is in the world");
    }

    [Test]
    public void Without_a_delay_nobody_waits()
    {
        var (service, info) = Build(0);
        service.Request(info).Should().Be(0);
        service.Linger(info).Should().Be(TimeSpan.Zero);
    }
}
