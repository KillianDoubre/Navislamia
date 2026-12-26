using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace Navislamia.Game.Maps;

/// <summary>
/// The layout of the world, the client's <c>TerrainSeamlessWorld.cfg</c>: which map file stands on which tile. The map
/// files give their points in attribute units, an eighth of a tile: world = tile index × <see cref="MapLength"/> +
/// value × <see cref="AttributeLength"/>.
/// </summary>
public sealed record SeamlessWorld(float MapLength, float AttributeLength, IReadOnlyList<SeamlessWorld.Tile> Tiles)
{
    /// <param name="WorldId">The location of the whole tile, where no polygon says otherwise; -1 for none.</param>
    public readonly record struct Tile(int X, int Y, string Name, int WorldId);

    /// <summary>Null when the directory (see <see cref="MapFiles.Index"/>) holds no usable layout.</summary>
    public static SeamlessWorld Load(IReadOnlyDictionary<string, string> files)
    {
        if (!files.TryGetValue("TerrainSeamlessWorld.cfg", out var cfg)) return null;

        float tileLength = 0;
        int tilesPerSegment = 0, segmentsPerMap = 0;
        var tiles = new List<Tile>();
        foreach (var raw in File.ReadAllLines(cfg))
        {
            var line = raw.Trim();
            var equals = line.IndexOf('=');
            if (line.StartsWith(';') || equals < 0) continue;

            var value = line[(equals + 1)..].Trim();
            switch (line[..equals].Trim().ToUpperInvariant())
            {
                case "TILE_LENGTH":
                    tileLength = float.Parse(value, CultureInfo.InvariantCulture);
                    break;
                case "TILECOUNT_PER_SEGMENT":
                    tilesPerSegment = int.Parse(value, CultureInfo.InvariantCulture);
                    break;
                case "SEGMENTCOUNT_PER_MAP":
                    segmentsPerMap = int.Parse(value, CultureInfo.InvariantCulture);
                    break;
                case "MAPFILE": // x, y, layer, name, location
                    var parts = value.Split(',');
                    if (parts.Length >= 4 && int.TryParse(parts[0], out var x) && int.TryParse(parts[1], out var y))
                    {
                        tiles.Add(new Tile(x, y, parts[3].Trim(),
                            parts.Length > 4 && int.TryParse(parts[4], out var worldId) ? worldId : -1));
                    }

                    break;
            }
        }

        var mapLength = tileLength * tilesPerSegment * segmentsPerMap;
        return mapLength > 0
            ? new SeamlessWorld(mapLength, tileLength / 8f, [.. tiles.OrderBy(tile => tile.Y).ThenBy(tile => tile.X)])
            : null;
    }
}
