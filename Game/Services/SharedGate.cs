using System.Threading;
using System.Threading.Tasks;

namespace Navislamia.Game.Services;

/// <summary>
/// An asynchronous lock that readers share and a writer holds alone. Everybody takes their turn at the same door: a writer
/// that waits lets no new reader in, so neither side starves, and what a reader sends never crosses what a writer publishes.
/// Not reentrant.
/// </summary>
public sealed class SharedGate
{
    private readonly SemaphoreSlim _door = new(1, 1);
    private readonly SemaphoreSlim _room = new(1, 1);
    private int _readers;

    /// <summary>Alone.</summary>
    public async Task WaitAsync()
    {
        await _door.WaitAsync();
        await _room.WaitAsync();
    }

    public void Release()
    {
        _room.Release();
        _door.Release();
    }

    /// <summary>With the other readers.</summary>
    public async Task WaitSharedAsync()
    {
        await _door.WaitAsync();
        if (Interlocked.Increment(ref _readers) == 1) await _room.WaitAsync();
        _door.Release();
    }

    public void ReleaseShared()
    {
        if (Interlocked.Decrement(ref _readers) == 0) _room.Release();
    }
}
