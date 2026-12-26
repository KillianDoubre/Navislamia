using System;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Navislamia.Game.Services.Maintenance;

/// <summary>
/// What the database refused to take at the last save of a character, in a file of <c>rescue/</c> beside the server's data:
/// the session that held it is gone, and somebody has to write it back by hand. A server that stops before the database
/// answered writes it too: compare it with the row, whose save may have ended after all.
/// </summary>
public static class RescueFile
{
    public const string Folder = "rescue";

    /// <summary>Writes <paramref name="state"/> and answers the path of its file.</summary>
    public static string Write(string character, string what, object state, string root = null)
    {
        var folder = Path.Combine(root ?? Directory.GetCurrentDirectory(), Folder);
        Directory.CreateDirectory(folder);
        var name = string.Concat((character ?? "").Select(letter => char.IsLetterOrDigit(letter) ? letter : '_'));
        var path = Path.Combine(folder, $"{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}-{name}-{what}.json");
        File.WriteAllText(path, JsonSerializer.Serialize(state, state.GetType(), new JsonSerializerOptions { WriteIndented = true }));
        return path;
    }
}
