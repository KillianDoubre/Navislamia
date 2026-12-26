using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Navislamia.Configuration.Options;
using Navislamia.Game.Scripting;

namespace Tests.Game;

/// <summary>Every trigger of the shipped catalogue, run once through the real Lua: none may fail, and each cast names a slot its monster has.</summary>
[TestFixture]
public class MonsterTriggerCatalogTests
{
    private const uint Monster = 0x40000001, Target = 7;

    [Test]
    [NeedsOfficialScripts]
    public void Every_trigger_of_every_monster_runs_and_casts_a_spell_it_has()
    {
        var catalog = Catalog();
        var scripts = new ScriptService(NullLogger<ScriptService>.Instance);
        var failed = new List<string>();
        var silent = new List<string>();
        var ran = 0;
        foreach (var (link, triggers) in catalog.Triggers)
        {
            var slots = catalog.Links.GetValueOrDefault(link)?.Count ?? 0;
            for (var i = 0; i < triggers.Count; i++)
            {
                var name = $"{link}/{i}";
                var acted = false;
                var done = scripts.RunMonsterTrigger(triggers[i].Function, new MonsterScriptContext
                {
                    MonsterHandle = Monster, TargetHandle = Target, MonsterId = link, TriggerIndex = i, X = 100, Y = 200,
                    CastSkill = (slot, target, _, _) =>
                    {
                        acted = true;
                        if (slot < 0 || slot >= slots) failed.Add($"{name}: slot {slot} of {slots}");
                        if (target is not (Monster or Target or 0)) failed.Add($"{name}: target {target}");
                        return true;
                    },
                    AddState = (_, _, _, _) => acted = true,
                    RespawnNearMonster = (id, count) => { acted = true; if (id <= 0 || count <= 0) failed.Add($"{name}: calls {count} of {id}"); },
                    SetAutoUser = (_, _) => { acted = true; return 1; }
                });
                ran++;
                if (!done) failed.Add($"{name}: {triggers[i].Function} failed");
                else if (!acted) silent.Add(name);
            }
        }

        // The official script itself names a slot these four do not have.
        string.Join("; ", failed).Should().Be("91/5: slot 5 of 5; 254/1: slot 1 of 1; 950/4: slot 4 of 4; 950/5: slot 5 of 4");
        silent.Should().HaveCountLessThanOrEqualTo(65, "the monsters its script does not know, or knows under another id than their link");
        ran.Should().BeGreaterThan(700);
    }

    private static MonsterSkillOptions Catalog()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "Navislamia.sln"))) folder = folder.Parent;
        using var document = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder!.FullName, "DevConsole", "monster-skills.73.json")));
        return document.RootElement.GetProperty("MonsterSkillCatalog").Deserialize<MonsterSkillOptions>();
    }
}
