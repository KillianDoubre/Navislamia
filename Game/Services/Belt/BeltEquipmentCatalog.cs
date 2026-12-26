using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Combat;
using Navislamia.Game.Services.Stats;

namespace Navislamia.Game.Services.Belt;

/// <summary>
/// The <c>ItemEffectResource</c> rows of the boss cards, <c>tools/export_belt_equipment.py</c>'s, embedded: item options,
/// states put on at a hit, and skills granted while the card is active on the belt (<c>effect_type = 3, effect_id = 203</c>).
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

    public static IReadOnlyList<AddedSkillEntry> Skills(long itemResourceId) =>
        Data.Value.TryGetValue(itemResourceId, out var card) ? card.Skills : Array.Empty<AddedSkillEntry>();

    private static Entry Read(Card card)
    {
        var options = new ItemEffectFields(0, default, null, null, null,
            card.Options.Select(option => (short)option[0]).ToArray(), card.Options.Select(option => option[1]).ToArray(),
            card.Options.Select(option => option[2]).ToArray());
        var skills = card.Skills is { Length: > 0 }
            ? card.Skills.Where(skill => skill.SkillId > 0 && skill.Level > 0)
                .Select(skill => new AddedSkillEntry(skill.SkillId, (sbyte)Math.Min(sbyte.MaxValue, skill.Level),
                    skill.RestrictedToType)).ToArray()
            : Array.Empty<AddedSkillEntry>();
        return new Entry(ItemStatCatalog.BuildEffects(options, card.Options.Length),
            card.Procs.Select(proc => new StateProcTag(0, proc.Effect, proc.Level, proc.Values, FromState: true)).ToArray(),
            skills);
    }

    private sealed record Entry(IReadOnlyList<StatEffect> Effects, IReadOnlyList<StateProcTag> Procs,
        IReadOnlyList<AddedSkillEntry> Skills);

    private sealed record Card(decimal[][] Options, Proc[] Procs, Skill[] Skills = null);

    private sealed record Proc(int Effect, int Level, decimal[] Values);

    private sealed record Skill(int SkillId, int Level, bool RestrictedToType);
}
