using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace Navislamia.Game.Services;

/// <summary>What lies on the ground, found by its handle or by its place: every step of every player asks what is near.</summary>
internal sealed class GroundItemMap
{
    private readonly Lock _lock = new();
    private readonly Dictionary<uint, GroundItem> _byHandle = new();
    private readonly Dictionary<(int X, int Y), List<GroundItem>> _cells = new();

    /// <summary>The item keeps this place until it is removed.</summary>
    public void Add(GroundItem item)
    {
        lock (_lock)
        {
            _byHandle.Add(item.Handle, item);
            var cell = (Cell(item.X), Cell(item.Y));
            if (!_cells.TryGetValue(cell, out var items)) _cells[cell] = items = new List<GroundItem>();
            items.Add(item);
        }
    }

    public bool Remove(GroundItem item)
    {
        lock (_lock)
        {
            if (!_byHandle.Remove(item.Handle)) return false;
            var cell = (Cell(item.X), Cell(item.Y));
            var items = _cells[cell];
            items.Remove(item);
            if (items.Count == 0) _cells.Remove(cell);
            return true;
        }
    }

    public bool TryGet(uint handle, out GroundItem item)
    {
        lock (_lock) return _byHandle.TryGetValue(handle, out item);
    }

    public IReadOnlyList<GroundItem> All()
    {
        lock (_lock) return _byHandle.Values.ToArray();
    }

    /// <summary>Those of the cells around: the caller measures.</summary>
    public IReadOnlyList<GroundItem> Near(float x, float y, float range)
    {
        lock (_lock)
        {
            if (_byHandle.Count == 0) return Array.Empty<GroundItem>();
            var near = new List<GroundItem>();
            for (var cellX = Cell(x - range); cellX <= Cell(x + range); cellX++)
            for (var cellY = Cell(y - range); cellY <= Cell(y + range); cellY++)
                if (_cells.TryGetValue((cellX, cellY), out var items)) near.AddRange(items);
            return near;
        }
    }

    private static int Cell(float value) => (int)MathF.Floor(value / WorldVisibility.ViewRange);
}
