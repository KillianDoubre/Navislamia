using System;
using System.Collections.Generic;

namespace Navislamia.Game.Maps;

/// <summary>A point of the world.</summary>
public readonly struct PointF(float x, float y)
{
    public readonly float X = x;
    public readonly float Y = y;
}

/// <summary>
/// A polygon of the client's map files (a location or an event area) and the client's own containment test. One that
/// crosses itself or has fewer than three points is refused, as the client does: it holds no point and contains nothing.
/// </summary>
public sealed class PolygonF
{
    private enum Meeting { Apart, Touch, Cross }

    private readonly PointF[] _points;

    public PolygonF(PointF[] points)
    {
        _points = IsSimple(points) ? points : [];
        if (_points.Length == 0) return;

        (Left, Top, Right, Bottom) = (points[0].X, points[0].Y, points[0].X, points[0].Y);
        foreach (var point in points)
        {
            Left = MathF.Min(Left, point.X);
            Top = MathF.Min(Top, point.Y);
            Right = MathF.Max(Right, point.X);
            Bottom = MathF.Max(Bottom, point.Y);
        }
    }

    public float Left { get; }
    public float Top { get; }
    public float Right { get; }
    public float Bottom { get; }

    /// <summary>How many points it keeps: none when the polygon was refused.</summary>
    public int Count => _points.Length;

    /// <summary>
    /// The bounding box, then the parity of the edges met by a line going right from the point. An edge touched by its
    /// end counts once, by its upper point; exactly on a corner the answer is no.
    /// </summary>
    public bool IsIncluded(float x, float y)
    {
        if (_points.Length == 0 || x < Left || x > Right || y < Top || y > Bottom) return false;

        var point = new PointF(x, y);
        var far = new PointF(Right + 1, y);
        var met = 0;
        for (var i = 0; i < _points.Length; i++)
        {
            var (a, b) = (_points[i], _points[Next(_points, i)]);
            var meeting = Meet(a, b, far, point);
            if (meeting == Meeting.Cross || meeting == Meeting.Touch && y == MathF.Min(a.Y, b.Y) && a.Y != b.Y) met++;
        }

        return met % 2 == 1;
    }

    private static int Next(PointF[] points, int index) => index == points.Length - 1 ? 0 : index + 1;

    private static bool IsSimple(PointF[] points)
    {
        if (points.Length < 3) return false;

        for (var i = 0; i < points.Length; i++)
        {
            for (var j = i + 1; j < points.Length; j++)
            {
                var (afterI, afterJ) = (Next(points, i), Next(points, j));
                var meeting = Meet(points[i], points[afterI], points[j], points[afterJ]);
                if (meeting == Meeting.Cross || meeting == Meeting.Touch && afterI != j && i != afterJ) return false;
            }
        }

        return true;
    }

    /// <summary>How the segments a-b and c-d meet, by the side each end lies on.</summary>
    private static Meeting Meet(PointF a, PointF b, PointF c, PointF d)
    {
        if (a.X > b.X) (a, b) = (b, a);
        if (c.X > d.X) (c, d) = (d, c);
        if (a.X > d.X || c.X > b.X) return Meeting.Apart;
        if (MathF.Min(a.Y, b.Y) > MathF.Max(c.Y, d.Y) || MathF.Min(c.Y, d.Y) > MathF.Max(a.Y, b.Y)) return Meeting.Apart;

        var (cSide, dSide) = (Side(a, b, c), Side(a, b, d));
        var (aSide, bSide) = (Side(c, d, a), Side(c, d, b));
        if (cSide * dSide < 0 && aSide * bSide < 0) return Meeting.Cross;
        if (cSide == 0 && dSide == 0) return Meeting.Touch;

        // One end lies on the line of the other segment: it touches when it is on the segment itself.
        if (cSide == 0) return On(a, b, c);
        if (dSide == 0) return On(a, b, d);
        if (aSide == 0) return On(c, d, a);
        return bSide == 0 ? On(c, d, b) : Meeting.Apart;
    }

    private static Meeting On(PointF from, PointF to, PointF point) =>
        point.X >= from.X && point.X <= to.X
        && (from.X != to.X || point.Y >= MathF.Min(from.Y, to.Y) && point.Y <= MathF.Max(from.Y, to.Y))
            ? Meeting.Touch
            : Meeting.Apart;

    private static int Side(PointF a, PointF b, PointF point)
    {
        var turn = (b.X - a.X) * (point.Y - a.Y) - (b.Y - a.Y) * (point.X - a.X);
        return turn > 0 ? 1 : turn < 0 ? -1 : 0;
    }
}

/// <summary>
/// The polygons around a point, through a grid of their bounding boxes; those that contain it come in the order they
/// were given, so "the first one" is the same as in a plain search.
/// </summary>
public sealed class PolygonGrid<T>
{
    /// <summary>Side of a cell, in world units. A map is 16 128 units wide.</summary>
    private const float CellSize = 2048f;

    /// <summary>A polygon over more cells than this is tried everywhere rather than indexed.</summary>
    private const int MaxIndexedCells = 256;

    private readonly (T Item, PolygonF Area)[] _polygons;
    private readonly Dictionary<(int X, int Y), List<int>> _cells = new();
    private readonly List<int> _everywhere = new();

    public PolygonGrid(IEnumerable<(T Item, PolygonF Area)> polygons)
    {
        _polygons = [.. polygons];
        for (var index = 0; index < _polygons.Length; index++)
        {
            var area = _polygons[index].Area;
            if (area.Count == 0) continue;

            var (minX, minY) = CellOf(area.Left, area.Top);
            var (maxX, maxY) = CellOf(area.Right, area.Bottom);
            if ((long)(maxX - minX + 1) * (maxY - minY + 1) > MaxIndexedCells)
            {
                _everywhere.Add(index);
                continue;
            }

            for (var x = minX; x <= maxX; x++)
            {
                for (var y = minY; y <= maxY; y++)
                {
                    if (!_cells.TryGetValue((x, y), out var cell)) _cells[(x, y)] = cell = new List<int>();
                    cell.Add(index);
                }
            }
        }
    }

    public IEnumerable<T> At(float x, float y)
    {
        var local = _cells.GetValueOrDefault(CellOf(x, y));
        int i = 0, j = 0, locals = local?.Count ?? 0;
        while (i < locals || j < _everywhere.Count)
        {
            var index = j >= _everywhere.Count || i < locals && local[i] < _everywhere[j] ? local[i++] : _everywhere[j++];
            var (item, area) = _polygons[index];
            if (area.IsIncluded(x, y)) yield return item;
        }
    }

    private static (int X, int Y) CellOf(float x, float y) =>
        ((int)MathF.Floor(x / CellSize), (int)MathF.Floor(y / CellSize));
}
