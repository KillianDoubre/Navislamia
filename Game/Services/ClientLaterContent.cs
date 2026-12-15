using System;
using System.Collections.Frozen;
using System.Linq;
using System.Text.Json;

namespace Navislamia.Game.Services;

/// <summary>
/// What the 7.3 client cannot play, read from the client itself by tools/export_client_later_content.py: the quests
/// whose title it marks as a later epic (the Cubric Labyrinth, 3600-3609, version 7.4), the NPCs that stand only for
/// them, and the instance dungeons whose map tile is not in its archive (Cubric, 30000, on m006_001). They are not
/// offered, placed or entered (docs/plan-contenu-73.md, lot 2). The data stays in Arcadia.
/// </summary>
public static class ClientLaterContent
{
    private sealed class File
    {
        public int[] Quests { get; set; } = Array.Empty<int>();
        public long[] Npcs { get; set; } = Array.Empty<long>();
        public int[] Instances { get; set; } = Array.Empty<int>();
    }

    private static readonly Lazy<File> Content = new(() =>
    {
        using var stream = typeof(ClientLaterContent).Assembly.GetManifestResourceStream("Navislamia.ClientLaterContent.json")
            ?? throw new InvalidOperationException("The embedded client later content is missing");
        return JsonSerializer.Deserialize<File>(stream)!;
    });

    private static readonly Lazy<FrozenSet<int>> LazyQuests = new(() => Content.Value.Quests.ToFrozenSet());
    private static readonly Lazy<FrozenSet<long>> LazyNpcs = new(() => Content.Value.Npcs.ToFrozenSet());
    private static readonly Lazy<FrozenSet<int>> LazyInstances = new(() => Content.Value.Instances.ToFrozenSet());

    public static FrozenSet<int> Quests => LazyQuests.Value;
    public static FrozenSet<long> Npcs => LazyNpcs.Value;
    public static FrozenSet<int> Instances => LazyInstances.Value;
}
