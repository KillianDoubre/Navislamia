using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Services.Combat;
using Navislamia.Game.Services.Stats;

namespace Navislamia.Game.Services.Belt;

/// <summary>
/// The <c>ItemEffectResource</c> rows of the boss cards, <c>tools/export_belt_equipment.py</c>'s, embedded: item options,
/// and states put on at a hit. The five cards that also grant skills (307010, 307014, 307015, 307021, 307029) do not:
/// nothing models a skill held only while an item is on.
/// </summary>
public static class BeltEquipmentCatalog
{
    private static readonly Lazy<FrozenDictionary<long, Entry>> Data = new(() =>
    {
        using var stream = typeof(BeltEquipmentCatalog).Assembly.GetManifestResourceStream("Navislamia.BeltEquipment.json")
            ?? throw new InvalidOperationException("The embedded belt equipment list is missing");
        return JsonSerializer.Deserialize<Dictionary<string, Card>>(stream)!.ToFrozenDictionary(
            entry => long.Parse(entry.Key, CultureInfo.InvariantCulture), entry => Read(entry.Value));
    });

    public static IReadOnlyList<StatEffect> Effects(long itemResourceId) =>
        Data.Value.TryGetValue(itemResourceId, out var card) ? card.Effects : Array.Empty<StatEffect>();

    public static IReadOnlyList<StateProcTag> Procs(long itemResourceId) =>
        Data.Value.TryGetValue(itemResourceId, out var card) ? card.Procs : Array.Empty<StateProcTag>();

    private static Entry Read(Card card)
    {
        var options = new ItemEffectFields(0, default, null, null, null,
            card.Options.Select(option => (short)option[0]).ToArray(), card.Options.Select(option => option[1]).ToArray(),
            card.Options.Select(option => option[2]).ToArray());
        return new Entry(ItemStatCatalog.BuildEffects(options, card.Options.Length),
            card.Procs.Select(proc => new StateProcTag(0, proc.Effect, proc.Level, proc.Values, FromState: true)).ToArray());
    }

    private sealed record Entry(IReadOnlyList<StatEffect> Effects, IReadOnlyList<StateProcTag> Procs);

    private sealed record Card(decimal[][] Options, Proc[] Procs);

    private sealed record Proc(int Effect, int Level, decimal[] Values);
}
