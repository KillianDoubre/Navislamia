using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Navislamia.Configuration.Options;

namespace Navislamia.Game.Services;

/// <summary>
/// The monsters that stand for a seasonal event only: the <c>halloween_on == 1</c> groups of the official
/// <c>monster_respawn.lua</c>, nearly all of them in Halloween Wonderland (<c>tools/export_event_spawns.py</c>, embedded). The
/// script reads the setting when the server starts, and so does this one: an event opened or closed since then places or
/// removes its monsters at the next start.
/// </summary>
public static class EventMonsterSpawns
{
    private sealed class EventArea : MonsterSpawnArea
    {
        public string Event { get; set; }
    }

    private static readonly Lazy<EventArea[]> All = new(() =>
    {
        using var stream = typeof(EventMonsterSpawns).Assembly.GetManifestResourceStream("Navislamia.EventMonsterSpawns.json")
            ?? throw new InvalidDataException("The embedded event monster list is missing");
        return JsonSerializer.Deserialize<EventArea[]>(stream)!;
    });

    /// <summary>The areas of the events open on the day of <paramref name="localNow"/>.</summary>
    public static IReadOnlyList<MonsterSpawnArea> Open(IReadOnlyList<GameEventWindow> windows, DateTime localNow) =>
        All.Value.Where(area => NpcEvents.IsOpen(area.Event, windows, localNow)).ToList<MonsterSpawnArea>();
}
