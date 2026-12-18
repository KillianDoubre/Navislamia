using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Text.Json;

namespace Navislamia.Game.Services.Stats;

/// <summary>
/// One record of the Epic 7.3 client's <c>db_tenacity.rdb</c> (<c>STenacityDB.cpp</c>, <c>StateInfoEx</c>):
/// the name/tooltip string codes and the exact sprite key (<see cref="IconFileName"/>) the client renders for a state.
/// </summary>
public readonly record struct ClientStateIcon(int StateId, int NameId, int TooltipId, int IconId, string IconFileName);

/// <summary>
/// Embedded state-to-icon mapping extracted from the Epic 7.3 client's own <c>db_tenacity.rdb</c>
/// (1,643 states via <c>tools/export_client_state_icons.py</c>). Any state absent from this catalog (such as
/// Epic 9.4 state 41102536) returns <c>"NotFound"</c> in <c>STenacityDB::GetIconName</c> and renders invisibly.
/// </summary>
public static class ClientStateIconCatalog
{
    private sealed class Entry
    {
        public int StateId { get; set; }
        public int NameId { get; set; }
        public int TooltipId { get; set; }
        public int IconId { get; set; }
        public string IconFileName { get; set; } = string.Empty;
    }

    private static readonly Lazy<FrozenDictionary<int, ClientStateIcon>> Icons = new(Load);

    public static int Count => Icons.Value.Count;

    public static bool HasIcon(int stateId) =>
        Icons.Value.TryGetValue(stateId, out var entry) && !string.IsNullOrWhiteSpace(entry.IconFileName);

    public static bool TryGet(int stateId, out ClientStateIcon icon) =>
        Icons.Value.TryGetValue(stateId, out icon);

    private static FrozenDictionary<int, ClientStateIcon> Load()
    {
        using var stream = typeof(ClientStateIconCatalog).Assembly
            .GetManifestResourceStream("Navislamia.ClientStateIcons.73.json")
            ?? throw new InvalidOperationException("The embedded client 7.3 state icon table is missing.");
        var entries = JsonSerializer.Deserialize<List<Entry>>(stream, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        }) ?? new List<Entry>();

        var map = new Dictionary<int, ClientStateIcon>(entries.Count);
        foreach (var entry in entries)
        {
            map[entry.StateId] = new ClientStateIcon(entry.StateId, entry.NameId, entry.TooltipId,
                entry.IconId, entry.IconFileName ?? string.Empty);
        }

        return map.ToFrozenDictionary();
    }
}
