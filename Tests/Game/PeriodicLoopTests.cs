using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Navislamia.Game.Services;

namespace Tests.Game;

[TestFixture]
public class PeriodicLoopTests
{
    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(5);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    [Test]
    public async Task A_turn_that_throws_does_not_end_the_loop()
    {
        var turns = 0;
        var third = new TaskCompletionSource();
        using var loop = PeriodicLoop.Start("test", Short, () =>
        {
            if (Interlocked.Increment(ref turns) == 3) third.TrySetResult();
            throw new InvalidOperationException("one bad turn");
        });

        await third.Task.WaitAsync(Patience);
    }

    [Test]
    public async Task Stopping_waits_for_the_turn_in_progress_and_no_other_comes()
    {
        var (turns, ended) = (0, 0);
        var begun = new TaskCompletionSource();
        var loop = PeriodicLoop.Start("test", Short, async () =>
        {
            turns++;
            begun.TrySetResult();
            await Task.Delay(100);
            ended++;
        });
        await begun.Task.WaitAsync(Patience);

        await loop.StopAsync(Patience);

        ended.Should().Be(turns);
        await Task.Delay(50);
        turns.Should().Be(ended);
    }

    [Test]
    public void One_element_that_fails_costs_only_itself()
    {
        var (served, failed) = (new List<int>(), new List<int>());

        PeriodicLoop.Each("test", new[] { 1, 2, 3 }, n =>
        {
            if (n == 2) throw new InvalidOperationException();
            served.Add(n);
        }, n =>
        {
            failed.Add(n);
            throw new InvalidOperationException("even the remedy fails");
        });

        served.Should().Equal(1, 3);
        failed.Should().Equal(2);
    }

    [Test]
    public async Task A_step_that_fails_leaves_the_next_ones()
    {
        var done = false;
        PeriodicLoop.Step("test", () => throw new InvalidOperationException());
        await PeriodicLoop.StepAsync("test", () => Task.FromException(new InvalidOperationException()));
        await PeriodicLoop.StepAsync("test", () =>
        {
            done = true;
            return Task.CompletedTask;
        });
        done.Should().BeTrue();
    }
}
