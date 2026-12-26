using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using MoonSharp.Interpreter;
using Navislamia.Game.Scripting;

namespace Navislamia.Game.Services;

/// <summary>The script of a monster's death.</summary>
/// <param name="Quests">The quests it asks about: with none of them in progress it does nothing. Empty: it always runs.</param>
/// <param name="Items">The items it counts in the killer's bag.</param>
public sealed record MonsterDeathScript(string Script, int[] Quests, int[] Items);

/// <summary>The official functions this build has, loaded into a fresh sandbox for every dialogue action.</summary>
public sealed partial class NpcScriptCatalog
{
    public IReadOnlyDictionary<string, string> Functions { get; }

    /// <summary>Whether this build has the scripts of the event areas (<see cref="OfficialScripts"/>).</summary>
    public bool HasAreas { get; }
    private readonly LuaFunctions _dialogues, _areas, _quests, _deaths;
    private readonly Dictionary<int, MonsterDeathScript> _deathScripts = new();
    private readonly HashSet<string> _questScripts, _light;
    public NpcScriptCatalog()
    {
        // npc_pages.json: the pages of the ordinary NPCs that decide or do something (tools/export_npc_pages.py).
        var functions = OfficialScripts.Functions(OfficialScripts.NpcDialogs);
        foreach (var (name, text) in OfficialScripts.Functions(OfficialScripts.NpcPages)) functions.TryAdd(name, text);
        Functions = functions;
        _dialogues = new LuaFunctions().Add(Functions.Values);
        var areas = OfficialScripts.Functions(OfficialScripts.EventAreas);
        HasAreas = areas.Count > 0;
        _areas = new LuaFunctions().Add(Functions.Values.Concat(areas.Values));
        var quests = OfficialScripts.Functions(OfficialScripts.QuestScripts);
        _quests = new LuaFunctions().Add(Functions.Values.Concat(quests.Values));
        _questScripts = quests.Where(f => !Empty().IsMatch(f.Value)).Select(f => f.Key).ToHashSet();
        // monster_deaths.json: MonsterResource.script_on_dead (tools/export_monster_death_scripts.py).
        using (var stream = OfficialScripts.Open(OfficialScripts.MonsterDeaths))
        {
            var deaths = stream is null ? new MonsterDeaths(new(), new()) : JsonSerializer.Deserialize<MonsterDeaths>(stream);
            _deaths = new LuaFunctions().Add(deaths.Functions.Values);
            foreach (var (script, monsters) in deaths.Scripts)
            {
                var text = deaths.Functions.GetValueOrDefault(script.Split('(')[0].Trim(), string.Empty);
                var death = new MonsterDeathScript(script, Codes(QuestAsked(), text), Codes(ItemAsked(), text));
                foreach (var monster in monsters) _deathScripts[monster] = death;
            }
        }
        _light = Functions.Keys.Where(name => !ReachesBag(name, new HashSet<string>())).ToHashSet();
    }

    private sealed record MonsterDeaths(Dictionary<string, int[]> Scripts, Dictionary<string, string> Functions);

    private static int[] Codes(Regex asked, string text) =>
        asked.Matches(text).Select(m => int.Parse(m.Groups[1].ValueSpan)).Distinct().ToArray();

    /// <summary>Whether running a page may look at what the player carries or at a creature: most pages only read a level or
    /// the progress of a quest, and the whole bag was loaded for each of them.</summary>
    public bool NeedsBag(string function) => !_light.Contains(function);

    private bool ReachesBag(string function, HashSet<string> seen)
    {
        if (!seen.Add(function)) return false;
        var text = Functions[function];
        // A name built at run time could be anything.
        if (BagCall().IsMatch(text) || text.Contains("_G", StringComparison.Ordinal)) return true;
        return Call().Matches(Quoted().Replace(text, "\"\"")).Select(m => m.Groups[1].Value)
            .Any(name => Functions.ContainsKey(name) && ReachesBag(name, seen));
    }

    /// <summary>Whether a quest's start, end or drop script does something: some have an empty body, and one no definition at
    /// all.</summary>
    public bool HandlesQuest(string function) => _questScripts.Contains(function);

    /// <summary>What the death of this monster runs, null for most of them.</summary>
    public MonsterDeathScript DeathOf(int monsterId) => _deathScripts.GetValueOrDefault(monsterId);
    public Script CreateDeath() => _deaths.Sandbox();
    public Script CreateQuest() => _quests.Sandbox(clock: true);
    public bool Handles(string function) => Functions.ContainsKey(function);
    public Script Create(bool eventArea = false) => (eventArea ? _areas : _dialogues).Sandbox();

    [GeneratedRegex(@"get_quest_progress\s*\(\s*(\d+)")]
    private static partial Regex QuestAsked();

    [GeneratedRegex(@"find_item\s*\(\s*(\d+)")]
    private static partial Regex ItemAsked();

    [GeneratedRegex(@"\A\s*function\s+\w+\s*\(\s*\)\s*end\s*\z")]
    private static partial Regex Empty();

    [GeneratedRegex(@"\b\w*(?:item|creature|socket|ethereal|belt)\w*\s*\(", RegexOptions.IgnoreCase)]
    private static partial Regex BagCall();

    [GeneratedRegex(@"\b(\w+)\s*\(")]
    private static partial Regex Call();

    [GeneratedRegex("\"[^\"\\n]*\"|'[^'\\n]*'")]
    private static partial Regex Quoted();
}
