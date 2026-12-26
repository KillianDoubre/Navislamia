using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace Navislamia.Game.Scripting;

/// <summary>
/// The functions taken from the official Lua, embedded at build time from <c>Scripting/Scripts</c>. They are never
/// committed: whoever holds the official sources writes them with <c>tools/export_official_scripts.py</c>. The server
/// builds and runs without them; what they decide (NPC pages, guild dialogues, quest, event area and monster scripts) is
/// then missing.
/// </summary>
public static class OfficialScripts
{
    public const string NpcDialogs = "Navislamia.NpcDialogs.json", NpcPages = "Navislamia.NpcPages.json",
        GuildDialogs = "Navislamia.GuildDialogs.json", QuestScripts = "Navislamia.QuestScripts.json",
        EventAreas = "Navislamia.EventAreaFunctions.json", MonsterDeaths = "Navislamia.MonsterDeaths.json",
        MonsterTriggers = "Navislamia.MonsterTriggers.lua";

    /// <summary>Those this build does not have.</summary>
    public static IReadOnlyList<string> Missing { get; } =
        new[] { NpcDialogs, NpcPages, GuildDialogs, QuestScripts, EventAreas, MonsterDeaths, MonsterTriggers }
            .Except(typeof(OfficialScripts).Assembly.GetManifestResourceNames()).ToArray();

    /// <summary>Null when this build does not have it.</summary>
    public static Stream Open(string resource) => typeof(OfficialScripts).Assembly.GetManifestResourceStream(resource);

    /// <summary>The functions of a resource by their name; none when this build does not have it.</summary>
    public static Dictionary<string, string> Functions(string resource)
    {
        using var stream = Open(resource);
        return stream is null ? new() : JsonSerializer.Deserialize<Dictionary<string, string>>(stream);
    }
}
