using System;
using System.Collections.Generic;

namespace Navislamia.Game.Services;

/// <summary>
/// Where the things that move may be now: each one is filed under every cell its current walk crosses, so a search looks
/// at its neighbours and not at everything that ever walked. Not safe for several threads: its owner's lock covers it.
/// </summary>
public sealed class WhereaboutsIndex(float cellSize)
{
    private readonly record struct Box(int MinX, int MinY, int MaxX, int MaxY);

    private readonly Dictionary<(int X, int Y), HashSet<long>> _cells = new();
    private readonly Dictionary<long, Box> _boxes = new();

    public int Count => _boxes.Count;

    /// <summary>The thing is somewhere in this rectangle until told otherwise.</summary>
    public void Set(long id, float minX, float minY, float maxX, float maxY)
    {
        // Interpolating a walk may round to just outside of its ends.
        var box = new Box(Cell(minX - 1), Cell(minY - 1), Cell(maxX + 1), Cell(maxY + 1));
        if (_boxes.TryGetValue(id, out var known))
        {
            if (known == box) return;
            Remove(id);
        }

        _boxes[id] = box;
        for (var x = box.MinX; x <= box.MaxX; x++)
        for (var y = box.MinY; y <= box.MaxY; y++)
        {
            if (!_cells.TryGetValue((x, y), out var ids)) _cells[(x, y)] = ids = new HashSet<long>();
            ids.Add(id);
        }
    }

    public void Remove(long id)
    {
        if (!_boxes.Remove(id, out var box)) return;
        for (var x = box.MinX; x <= box.MaxX; x++)
        for (var y = box.MinY; y <= box.MaxY; y++)
        {
            if (!_cells.TryGetValue((x, y), out var ids)) continue;
            ids.Remove(id);
            if (ids.Count == 0) _cells.Remove((x, y));
        }
    }

    /// <summary>Those that may be within range, each once: the caller measures where they really are.</summary>
    public IReadOnlyCollection<long> Near(float x, float y, float range)
    {
        HashSet<long> near = null;
        var (min, max) = ((X: Cell(x - range), Y: Cell(y - range)), (X: Cell(x + range), Y: Cell(y + range)));
        if ((max.X - min.X + 1L) * (max.Y - min.Y + 1L) > _cells.Count) return _boxes.Keys;

        for (var cellX = min.X; cellX <= max.X; cellX++)
        for (var cellY = min.Y; cellY <= max.Y; cellY++)
        {
            if (_cells.TryGetValue((cellX, cellY), out var ids)) (near ??= new HashSet<long>()).UnionWith(ids);
        }

        return near ?? (IReadOnlyCollection<long>)Array.Empty<long>();
    }

    private int Cell(float value) => (int)MathF.Floor(value / cellSize);
}
