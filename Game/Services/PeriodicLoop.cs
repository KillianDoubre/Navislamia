using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Navislamia.Game.Network;
using Serilog;

namespace Navislamia.Game.Services;

/// <summary>
/// The one periodic loop of the server. A turn that throws is logged and the next one comes anyway: no error may end a loop
/// for good. A turn never overlaps the previous one, and is timed under the name of the loop (<see cref="ServerMetrics"/>).
/// A turn that serves several players or monsters goes through <see cref="Each{T}"/>, so that one of them never costs the
/// others theirs.
/// </summary>
public sealed class PeriodicLoop : IDisposable
{
    private static readonly ConcurrentDictionary<PeriodicLoop, byte> Running = new();

    /// <summary>A loop that fails at every turn writes one line per second, not twenty.</summary>
    private static readonly TimeSpan LogEvery = TimeSpan.FromSeconds(1);
    private static readonly ConcurrentDictionary<string, long> LastLogged = new();

    private readonly CancellationTokenSource _stop = new();
    private readonly string _name;
    private Task _run = Task.CompletedTask;

    private PeriodicLoop(string name) => _name = name;

    public static PeriodicLoop Start(string name, TimeSpan interval, Action turn) => Start(name, interval, () =>
    {
        turn();
        return Task.CompletedTask;
    });

    public static PeriodicLoop Start(string name, TimeSpan interval, Func<Task> turn)
    {
        var loop = new PeriodicLoop(name);
        Running[loop] = 0;
        loop._run = loop.RunAsync(interval, turn);
        return loop;
    }

    private async Task RunAsync(TimeSpan interval, Func<Task> turn)
    {
        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(_stop.Token))
            {
                try
                {
                    using var _ = ServerMetrics.Tick(_name);
                    await turn();
                }
                catch (Exception exception)
                {
                    Report(_name, exception);
                }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested)
        {
        }
        finally
        {
            Running.TryRemove(this, out _);
        }
    }

    /// <summary>
    /// Does <paramref name="act"/> for every element, each one on its own: a failure is logged, handed to
    /// <paramref name="failed"/> and does not reach the next one.
    /// </summary>
    public static void Each<T>(string name, IEnumerable<T> elements, Action<T> act, Action<T> failed = null)
    {
        foreach (var element in elements)
        {
            try
            {
                act(element);
            }
            catch (Exception exception)
            {
                Report(name, exception);
                if (failed is null) continue;
                try
                {
                    failed(element);
                }
                catch (Exception second)
                {
                    Report(name, second);
                }
            }
        }
    }

    /// <summary>One step of a turn: its failure does not cost the turn its other steps.</summary>
    public static void Step(string name, Action act)
    {
        try
        {
            act();
        }
        catch (Exception exception)
        {
            Report(name, exception);
        }
    }

    /// <inheritdoc cref="Step"/>
    public static async Task StepAsync(string name, Func<Task> act)
    {
        try
        {
            await act();
        }
        catch (Exception exception)
        {
            Report(name, exception);
        }
    }

    private static void Report(string name, Exception exception)
    {
        var now = Stopwatch.GetTimestamp();
        var last = LastLogged.GetOrAdd(name, 0L);
        if (last != 0 && Stopwatch.GetElapsedTime(last, now) < LogEvery || !LastLogged.TryUpdate(name, now, last)) return;
        Log.ForContext<PeriodicLoop>().Error(exception, "The {Loop} loop failed; it goes on", name);
    }

    /// <summary>Asks the loop to end, without waiting for the turn in progress. A loop may stop itself.</summary>
    public void Dispose() => _stop.Cancel();

    /// <summary>Ends the loop and waits for the turn in progress, <paramref name="patience"/> at most.</summary>
    public async Task StopAsync(TimeSpan patience)
    {
        _stop.Cancel();
        await _run.WaitAsync(patience).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }

    /// <summary>The stop of the server: every loop ends, wherever it was started.</summary>
    public static Task StopAllAsync(TimeSpan patience) =>
        Task.WhenAll(Running.Keys.ToArray().Select(loop => loop.StopAsync(patience)));
}
