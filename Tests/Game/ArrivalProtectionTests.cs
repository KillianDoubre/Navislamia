using FluentAssertions;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Combat;

namespace Tests.Game;

/// <summary>Who just arrived cannot be struck until it acts, or for 20 s (SetInvincible, INVINCIBLE_DURATION).</summary>
[TestFixture]
public class ArrivalProtectionTests
{
    [Test]
    public void It_lasts_twenty_seconds()
    {
        var info = StorageTestHarness.Session(StorageTestHarness.NewGameClient(new StorageTestHarness.FrameConnection([])));
        ArrivalProtection.Covers(info, 5).Should().BeFalse("nobody arrived");
        info.ArrivedAt = uint.MaxValue - 99;
        ArrivalProtection.Covers(info, uint.MaxValue).Should().BeTrue();
        ArrivalProtection.Covers(info, 1900).Should().BeTrue("the clock wraps");
        ArrivalProtection.Covers(info, 1901).Should().BeFalse();
    }

    /// <summary>The ids are those of the Epic 7 server's own test (0x14013fbbc).</summary>
    [Test]
    public void Only_what_the_client_sends_by_itself_leaves_it()
    {
        var survivors = Enumerable.Range(0, 10_000).Where(id => ArrivalProtection.Survives((ushort)id, 9)).ToArray();
        survivors.Should().Equal(2, 7, 13, 20, 150, 503, 508, 513, 517, 707, 900, 903, 1100, 3001);
        ArrivalProtection.Survives(511, 0).Should().BeTrue("letting go of a target is no act");
        ArrivalProtection.Survives(511, 9).Should().BeFalse();
    }

    [TestCase(517, true)]
    [TestCase(511, false)]
    public void The_first_act_ends_it(int request, bool still)
    {
        var frame = new byte[11];
        BitConverter.TryWriteBytes(frame, 11u);
        BitConverter.TryWriteBytes(frame.AsSpan(4), (ushort)request);
        frame[6] = StorageTestHarness.Checksum(frame);
        frame[7] = 9;
        var client = StorageTestHarness.NewGameClient(new StorageTestHarness.FrameConnection(frame));
        var info = StorageTestHarness.Session(client);
        info.CharacterHandle = 7;
        info.ArrivedAt = ServerClock.Now;

        client.OnDataReceived(frame.Length);

        ArrivalProtection.Covers(info, ServerClock.Now).Should().Be(still);
    }
}
