using System;
using System.Collections.Generic;
using System.IO;

namespace Navislamia.Game.Maps;

/// <summary>
/// The client's extracted map files by name, ignoring case. The code and the <c>.cfg</c> say
/// <c>TerrainSeamlessWorld.cfg</c> and <c>M001_002</c> while the extracted files are lower case
/// (<c>m001_002.nfa</c>): on a case-sensitive file system an exact lookup found no map at all.
/// </summary>
public static class MapFiles
{
    /// <summary>File name to full path; empty when the directory does not exist.</summary>
    public static Dictionary<string, string> Index(string directory)
    {
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!Directory.Exists(directory))
        {
            return files;
        }

        foreach (var path in Directory.EnumerateFiles(directory))
        {
            files.TryAdd(Path.GetFileName(path), path);
        }

        return files;
    }
}
