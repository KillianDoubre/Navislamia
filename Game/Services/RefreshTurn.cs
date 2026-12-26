using System;
using System.Threading;
using System.Threading.Tasks;

namespace Navislamia.Game.Services;

/// <summary>
/// Reads something again after each change, one read at a time. A read serves every request made before it began, so a
/// burst of changes costs two reads; a request completes once such a read is done, whoever ran it.
/// </summary>
public sealed class RefreshTurn
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private int _asked;
    private int _done;

    /// <summary>A change nobody has read yet: <see cref="IsDue"/> stays true until the next read.</summary>
    public void Ask() => Interlocked.Increment(ref _asked);

    public bool IsDue => Volatile.Read(ref _asked) != Volatile.Read(ref _done);

    public async Task RunAsync(Func<Task> read)
    {
        var asked = Interlocked.Increment(ref _asked);
        await _gate.WaitAsync();
        try
        {
            if (unchecked(_done - asked) >= 0)
            {
                return;
            }

            var served = Volatile.Read(ref _asked);
            await read();
            Volatile.Write(ref _done, served);
        }
        finally
        {
            _gate.Release();
        }
    }
}
