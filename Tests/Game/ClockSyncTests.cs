using FluentAssertions;
using Navislamia.Game.Services;
using NUnit.Framework;

namespace Tests.Game;

/// <summary>
/// The handshake against a client written after <c>SFrame.exe</c>: TIMESYNC (2) sets its clock and is sent back as it is,
/// SET_TIME (10) adds to it.
/// </summary>
[TestFixture]
public class ClockSyncTests
{
    /// <summary>Plays the whole handshake; <paramref name="trips"/> gives, per round, the way there and the way back.</summary>
    private static (int Late, int Rounds) Play(uint serverNow, params (uint There, uint Back)[] trips)
    {
        var sync = new ClockSync();
        var sent = sync.Begin(serverNow);
        for (var round = 0; ; round++)
        {
            var (there, back) = trips[Math.Min(round, trips.Length - 1)];
            var received = unchecked(serverNow + there);
            var clientOffset = unchecked((int)(sent - received)); // its clock, minus the server's
            serverNow = unchecked(received + back);
            var step = sync.Echo(sent, serverNow, out var value);
            if (step == ClockStep.Again)
            {
                sent = value;
                continue;
            }

            step.Should().Be(ClockStep.Settled);
            return (clientOffset + (int)value, sync.Rounds);
        }
    }

    [Test]
    public void A_client_on_its_loading_screen_ends_up_on_the_servers_clock()
    {
        // What the logs of real sessions show: an average of 1 to 2 s over four rounds, nearly all of it in the first.
        // That average was sent as the gap, which put the client that much ahead.
        Play(1_000_000, (480, 1), (1, 1), (1, 1), (1, 1)).Should().Be((0, 4));
    }

    [Test]
    public void The_way_to_a_distant_client_is_made_up_for()
    {
        Play(1_000_000, (6, 6)).Late.Should().Be(0);
        Math.Abs(Play(1_000_000, (300, 8), (9, 7), (8, 8), (7, 9)).Late).Should().BeLessThanOrEqualTo(1);
    }

    [Test]
    public void It_goes_on_while_the_client_still_loads_and_not_for_ever()
    {
        Play(1_000_000, (1, 1), (1, 1), (1, 1), (200, 1), (150, 1), (1, 1)).Should().Be((0, 6));
        Play(1_000_000, (1, 1), (200, 1)).Rounds.Should().Be(ClockSync.MaxRounds);
    }

    [Test]
    public void The_clock_may_wrap_meanwhile() => Play(uint.MaxValue - 5, (4, 4)).Late.Should().Be(0);

    [Test]
    public void Another_time_than_the_one_sent_is_not_an_echo()
    {
        var sync = new ClockSync();
        sync.Echo(0, 50, out _).Should().Be(ClockStep.Ignore, "nothing was asked");
        sync.Begin(100);
        sync.Echo(99, 101, out _).Should().Be(ClockStep.Ignore);
        sync.Begin(200);
        sync.Echo(100, 201, out _).Should().Be(ClockStep.Ignore, "the echo of the handshake that was replaced");
        sync.Echo(200, 201, out _).Should().Be(ClockStep.Again);
    }

    [Test]
    public void A_clock_that_left_the_servers_is_set_again_at_most_once_a_minute()
    {
        var sync = new ClockSync();
        sync.HasDrifted(0, 100_000).Should().BeFalse("it was never set");
        for (var (time, step) = (sync.Begin(1000), ClockStep.Again); step == ClockStep.Again;) step = sync.Echo(time, time, out time);

        sync.HasDrifted(0, 1000 + ClockSync.DriftInterval - 1).Should().BeFalse("just set");
        var later = 1000 + ClockSync.DriftInterval;
        sync.HasDrifted(later - ClockSync.DriftTolerance, later).Should().BeFalse("the time of the way");
        sync.HasDrifted(later - ClockSync.DriftTolerance - 1, later).Should().BeTrue();
        sync.HasDrifted(later + ClockSync.DriftTolerance + 1, later).Should().BeTrue();
        sync.Begin(later);
        sync.HasDrifted(0, later).Should().BeFalse("a handshake is under way");
    }
}
