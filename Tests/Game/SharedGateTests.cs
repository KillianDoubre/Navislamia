using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Navislamia.Game.Services;

namespace Tests.Game;

[TestFixture]
public class SharedGateTests
{
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    [Test]
    public async Task Readers_share_a_writer_waits_for_them_and_holds_the_next_ones_back()
    {
        var gate = new SharedGate();
        await gate.WaitSharedAsync().WaitAsync(Patience);
        await gate.WaitSharedAsync().WaitAsync(Patience);

        var writer = gate.WaitAsync();
        var late = gate.WaitSharedAsync();
        gate.ReleaseShared();
        writer.IsCompleted.Should().BeFalse("one still reads");
        gate.ReleaseShared();
        await writer.WaitAsync(Patience);
        late.IsCompleted.Should().BeFalse("a writer is alone");

        gate.Release();
        await late.WaitAsync(Patience);
        gate.ReleaseShared();
        await gate.WaitAsync().WaitAsync(Patience);
    }

    [Test]
    public async Task Nobody_reads_while_somebody_writes()
    {
        var gate = new SharedGate();
        var (writing, readers, broken) = (0, 0, 0);
        await Task.WhenAll(Enumerable.Range(0, 16).Select(i => Task.Run(async () =>
        {
            for (var n = 0; n < 300; n++)
            {
                if (i % 4 == 0)
                {
                    await gate.WaitAsync();
                    if (Interlocked.Increment(ref writing) != 1 || Volatile.Read(ref readers) != 0) Interlocked.Increment(ref broken);
                    await Task.Yield();
                    Interlocked.Decrement(ref writing);
                    gate.Release();
                }
                else
                {
                    await gate.WaitSharedAsync();
                    Interlocked.Increment(ref readers);
                    if (Volatile.Read(ref writing) != 0) Interlocked.Increment(ref broken);
                    await Task.Yield();
                    Interlocked.Decrement(ref readers);
                    gate.ReleaseShared();
                }
            }
        }))).WaitAsync(Patience);

        broken.Should().Be(0);
    }

    [Test]
    public async Task A_bounded_turn_is_taken_one_at_a_time_and_refuses_past_its_queue()
    {
        var turn = new BoundedTurn(2);
        turn.TryQueue().Should().BeTrue();
        await turn.WaitAsync();
        turn.TryQueue().Should().BeTrue();
        var second = turn.WaitAsync();
        second.IsCompleted.Should().BeFalse();
        turn.TryQueue().Should().BeFalse("two are there already");

        turn.Release();
        await second.WaitAsync(TimeSpan.FromSeconds(5));
        turn.TryQueue().Should().BeTrue();
    }
}
