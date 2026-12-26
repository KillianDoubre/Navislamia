using System.Threading;
using System.Threading.Tasks;

namespace Navislamia.Game.Services;

/// <summary>A turn taken one at a time, with a queue that ends: past it, the asker is refused instead of waiting.</summary>
public sealed class BoundedTurn(int capacity)
{
    private readonly SemaphoreSlim _turn = new(1);
    private int _queued;

    /// <summary>Takes a place; whoever has one goes on with <see cref="WaitAsync"/>, then <see cref="Release"/>.</summary>
    public bool TryQueue()
    {
        if (Interlocked.Increment(ref _queued) <= capacity) return true;
        Interlocked.Decrement(ref _queued);
        return false;
    }

    public Task WaitAsync() => _turn.WaitAsync();

    public void Release()
    {
        _turn.Release();
        Interlocked.Decrement(ref _queued);
    }
}
