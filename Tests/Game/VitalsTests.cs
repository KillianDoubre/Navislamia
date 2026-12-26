using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Navislamia.Game.Services.Casting;
using Navislamia.Game.Services.Combat;

namespace Tests.Game;

/// <summary>Blows, heals and costs come from several threads: none is lost, and one death is one death.</summary>
[TestFixture]
public class VitalsTests
{
    private static void Together(int threads, Action<int> act)
    {
        using var go = new Barrier(threads);
        Task.WaitAll(Enumerable.Range(0, threads).Select(i => Task.Run(() =>
        {
            go.SignalAndWait();
            act(i);
        })).ToArray());
    }

    [Test]
    public void Changes_made_together_all_count()
    {
        var vitals = new Vitals(1_000_000, 1_000_000);
        Together(4, i =>
        {
            for (var n = 0; n < 20_000; n++)
            {
                if (i % 2 == 0) vitals.Change((hp, mp) => (hp - 3, mp));
                else vitals.Give(1, 0, 2_000_000, 0);
                vitals.TakeMp(1);
            }
        });

        vitals.Hp.Should().Be(1_000_000 - 2 * 20_000 * 3 + 2 * 20_000);
        vitals.Mp.Should().Be(1_000_000 - 4 * 20_000);
    }

    [Test]
    public void Two_blows_on_the_player_at_once_both_land_and_kill_once()
    {
        var (combat, client, info, _) = CombatMechanicsTests.Defender(new(77, Array.Empty<int>(), 0, 0, 0, new decimal[20]), 0);
        const int each = 5000;
        ((StorageTestHarness.FrameConnection)client.Connection).Sent.Capacity = 1_000_000;
        info.CharacterHp = 10_000_000;

        Together(2, _ => { for (var i = 0; i < each; i++) combat.DamagePlayer(client, 1); });

        info.CharacterHp.Should().Be(10_000_000 - 2 * each);

        var deaths = 0;
        var vitals = new Vitals(100);
        Together(8, _ => { if (vitals.Change((hp, mp) => (Math.Max(0, hp - 100), mp)).Died) Interlocked.Increment(ref deaths); });
        deaths.Should().Be(1);
    }

    [Test]
    public void The_dead_are_given_nothing_and_raised_once()
    {
        var vitals = new Vitals(0, 5);

        vitals.Give(50, 50, 100, 100).Should().Be(new VitalChange(0, 5, 0, 5));
        vitals.TryRevive(mp => (10, mp + 1)).Should().BeTrue();
        vitals.TryRevive(_ => (99, 99)).Should().BeFalse();
        (vitals.Hp, vitals.Mp).Should().Be((10, 6));
    }

    [Test]
    public void Giving_stops_at_the_maximum_and_a_cost_is_paid_whole()
    {
        var vitals = new Vitals(90, 200);

        vitals.Give(50, 50, 100, 100).Should().Be(new VitalChange(90, 200, 100, 200), "what stands above a maximum stays");
        vitals.Cap(100, 100);
        vitals.TrySpendMp(101).Should().BeFalse();
        vitals.TrySpendMp(100).Should().BeTrue();
        vitals.TakeMp(5).Should().Be(0);
    }
}
