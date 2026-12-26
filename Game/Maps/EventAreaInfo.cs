namespace Navislamia.Game.Maps;

/// <summary>
/// One polygon of an event area (<c>.nfe</c>). What the area does is <c>EventAreaResource</c>'s, not the file's.
/// </summary>
public sealed class EventAreaInfo(int id, PointF[] points)
{
    public int Id { get; } = id;
    public PolygonF Area { get; } = new(points);
}
