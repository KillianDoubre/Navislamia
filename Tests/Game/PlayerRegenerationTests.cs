using System;
using System.Buffers.Binary;
using FakeItEasy;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Navislamia.Configuration.Options;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Compete;
using Navislamia.Game.Services.Deathmatch;
using Navislamia.Game.Services.Stats;
using Navislamia.Game.Network.Packets.Enums;

namespace Tests.Game;

[TestFixture]
public class PlayerRegenerationTests
{
    [Test]
    public void TickRestoresVitalsFasterWhileSittingAndLeavesDeadPlayersDead()
    {
        var visibility = new PlayerVisibilityService(A.Fake<ILogger<PlayerVisibilityService>>());
        var stats = A.Fake<IStatService>();
        var connection = new StorageTestHarness.FrameConnection(Array.Empty<byte>());
        var client = StorageTestHarness.NewGameClient(connection, playerVisibilityService: visibility);
        var info = StorageTestHarness.Session(client);
        info.CharacterHandle = 1;
        info.CharacterHp = 50;
        info.CharacterMp = 50;
        visibility.Registry.Register(1, client);
        A.CallTo(() => stats.Compute(info)).Returns(new CharacterStatResult(
            new StatBlock { MaxHp = 100, MaxMp = 100, HpRegenPoint = 100, MpRegenPoint = 100,
                HpRegenPercentage = 5, MpRegenPercentage = 5 }, new StatBlock()));
        var service = new PlayerRegenerationService(visibility, stats,
            A.Fake<ILogger<PlayerRegenerationService>>());

        service.Tick();
        info.CharacterHp.Should().Be(55);
        info.CharacterMp.Should().Be(55);
        var first = connection.Sent[0];
        BinaryPrimitives.ReadUInt16LittleEndian(first.AsSpan(4, 2))
            .Should().Be((ushort)GamePackets.TM_SC_REGEN_HPMP);
        BinaryPrimitives.ReadInt32LittleEndian(first.AsSpan(11, 4)).Should().Be(5);
        BinaryPrimitives.ReadInt32LittleEndian(first.AsSpan(19, 4)).Should().Be(55);

        info.IsSitting = true;
        service.Tick();
        info.CharacterHp.Should().Be(65);
        info.CharacterMp.Should().Be(65);

        info.CharacterHp = 0;
        service.Tick();
        info.CharacterHp.Should().Be(0);
        info.CharacterMp.Should().Be(65);
    }

    // ---- the rest of a sitting player: a repository decision, not an official rule ----

    /// <summary>10 000 HP and MP, 5 % and 100 points a minute: 30 a tick standing, 60 sitting.</summary>
    private static StatBlock HighLevel() => new()
    {
        MaxHp = 10000, MaxMp = 10000, HpRegenPoint = 100, MpRegenPoint = 100,
        HpRegenPercentage = 5, MpRegenPercentage = 5
    };

    private static (PlayerRegenerationService Service, ConnectionInfo Info, GameClient Client) Resting(
        StatBlock block = null, GameRuleOptions options = null, ICompeteService compete = null,
        IDeathmatchService deathmatch = null)
    {
        var visibility = new PlayerVisibilityService(A.Fake<ILogger<PlayerVisibilityService>>());
        var client = StorageTestHarness.NewGameClient(new StorageTestHarness.FrameConnection(Array.Empty<byte>()),
            playerVisibilityService: visibility);
        var info = StorageTestHarness.Session(client);
        info.CharacterHandle = 1;
        info.CharacterHp = 1000;
        info.CharacterMp = 1000;
        info.IsSitting = true;
        visibility.Registry.Register(1, client);
        var stats = A.Fake<IStatService>();
        A.CallTo(() => stats.Compute(info)).Returns(new CharacterStatResult(block ?? HighLevel(), new StatBlock()));
        var rules = A.Fake<IOptionsMonitor<GameRuleOptions>>();
        A.CallTo(() => rules.CurrentValue).Returns(options ?? new GameRuleOptions());
        return (new PlayerRegenerationService(visibility, stats, A.Fake<ILogger<PlayerRegenerationService>>(),
            rules: rules, compete: compete, deathmatch: deathmatch), info, client);
    }

    /// <summary>The HP each of the next <paramref name="count"/> ticks gives.</summary>
    private static int[] Gains(PlayerRegenerationService service, ConnectionInfo info, int count)
    {
        var gains = new int[count];
        for (var i = 0; i < count; i++)
        {
            var before = info.CharacterHp;
            service.Tick();
            gains[i] = info.CharacterHp - before;
        }

        return gains;
    }

    [Test]
    public void Rest_AfterSixCalmSeconds_FillsAMinutesShareEachTick()
    {
        var (service, info, _) = Resting();

        Gains(service, info, 4).Should().Equal(60, 60, 500, 500);
        info.CharacterMp.Should().Be(1000 + 60 + 60 + 500 + 500);
    }

    [Test]
    public void Rest_FillsAnEmptyCharacterInAboutAMinute()
    {
        var (service, info, _) = Resting();
        info.CharacterHp = 1;

        Gains(service, info, 22);

        info.CharacterHp.Should().Be(10000);
    }

    [Test]
    public void Rest_TurnedOff_IsTheOfficialRate()
    {
        var (service, info, _) = Resting(options: new GameRuleOptions { RestFullRecoverySeconds = 0 });

        Gains(service, info, 5).Should().OnlyContain(gain => gain == 60);
    }

    [Test]
    public void Rest_NeverGivesLessThanTheOfficialRate()
    {
        // 100 maximum: a minute's share is 5 a tick, the official sitting rate 20.
        var (service, info, _) = Resting(new StatBlock { MaxHp = 100, MaxMp = 100, HpRegenPoint = 195, MpRegenPoint = 195,
            HpRegenPercentage = 5, MpRegenPercentage = 5 });
        info.CharacterHp = 10;
        info.CharacterMp = 10;

        Gains(service, info, 4).Should().OnlyContain(gain => gain == 20);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Rest_StartsAgainWhenAHitOrASpentManaLowersTheVitals(bool hp)
    {
        var (service, info, _) = Resting();
        Gains(service, info, 3)[2].Should().Be(500);

        if (hp) info.CharacterHp -= 100;
        else info.CharacterMp -= 100;

        Gains(service, info, 3).Should().Equal(60, 60, 500);
    }

    [Test]
    public void Rest_StartsAgainAfterStandingUp()
    {
        var (service, info, _) = Resting();
        Gains(service, info, 3)[2].Should().Be(500);

        info.IsSitting = false;
        Gains(service, info, 1).Should().Equal(30);
        info.IsSitting = true;

        Gains(service, info, 3).Should().Equal(60, 60, 500);
    }

    [Test]
    public void Rest_DoesNotStartWhileTheCharacterStillWalks()
    {
        // /sitdown sent in the middle of a walk: the character is not resting until it stands still.
        var (service, info, _) = Resting();
        info.BeginWalk(1000f, 1000f, new[] { (1000000f, 1000f) }, ServerClock.Now - 500);

        for (var i = 0; i < 4; i++)
        {
            System.Threading.Thread.Sleep(30);
            Gains(service, info, 1).Should().Equal(60);
        }
    }

    [Test]
    public void Rest_IsNotGivenInADuelNorInTheDeathmatch()
    {
        var compete = A.Fake<ICompeteService>();
        var (service, info, client) = Resting(compete: compete);
        A.CallTo(() => compete.IsCompeting(client)).Returns(true);
        Gains(service, info, 5).Should().OnlyContain(gain => gain == 60);

        var deathmatch = A.Fake<IDeathmatchService>();
        (service, info, client) = Resting(deathmatch: deathmatch);
        A.CallTo(() => deathmatch.IsInDeathmatch(client)).Returns(true);
        Gains(service, info, 5).Should().OnlyContain(gain => gain == 60);
    }

    [Test]
    public void AStateThatStopsTheRegenerationStopsTheRestToo()
    {
        // StructCreature::regenHPMP: isHPRegenStopped / isMPRegenStopped skip their half.
        var block = HighLevel();
        block.HpRegenStop = 1;
        var (service, info, _) = Resting(block);

        Gains(service, info, 4).Should().OnlyContain(gain => gain == 0);
        info.CharacterMp.Should().Be(1000 + 60 + 60 + 500 + 500);
    }
}
