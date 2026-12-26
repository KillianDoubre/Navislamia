using System;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Navislamia.Game.Services;
using NUnit.Framework;

namespace Tests.Game;

[TestFixture]
public class RefreshTurnTests
{
    [Test]
    public async Task A_burst_costs_two_reads_and_every_request_waits_for_one_begun_after_it()
    {
        var turn = new RefreshTurn();
        var release = new TaskCompletionSource();
        var reads = 0;
        async Task Read() { reads++; await release.Task; }

        var first = turn.RunAsync(Read);
        var others = Enumerable.Range(0, 10).Select(_ => turn.RunAsync(Read)).ToArray();
        reads.Should().Be(1);
        others.Should().OnlyContain(task => !task.IsCompleted);

        release.SetResult();
        await Task.WhenAll(others.Append(first));
        reads.Should().Be(2);
        turn.IsDue.Should().BeFalse();
    }

    [Test]
    public async Task A_read_that_fails_or_is_only_asked_for_leaves_the_next_one_due()
    {
        var turn = new RefreshTurn();
        var failing = () => turn.RunAsync(() => throw new InvalidOperationException());
        await failing.Should().ThrowAsync<InvalidOperationException>();
        turn.IsDue.Should().BeTrue();

        var reads = 0;
        await turn.RunAsync(() => { reads++; return Task.CompletedTask; });
        turn.IsDue.Should().BeFalse();
        turn.Ask();
        turn.IsDue.Should().BeTrue();
        await turn.RunAsync(() => { reads++; return Task.CompletedTask; });
        (reads, turn.IsDue).Should().Be((2, false));
    }
}
