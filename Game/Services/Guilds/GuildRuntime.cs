using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading.Tasks;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Services.Dungeons;

namespace Navislamia.Game.Services.Guilds;

public sealed record GuildSiegeSide(int DungeonId, long? Defender, long Attacker, long? CurrentOwner,
    DungeonDefinition Definition, DateTimeOffset EndsAt)
{
    /// <summary>Whether the guild that held the dungeon when the siege began still holds its core.</summary>
    public bool CoreUntaken => CurrentOwner == Defender;
}

/// <summary>
/// A monster holding a siege post. <see cref="ForOriginalOwner"/> is the side it was posted for (<c>SetDungeonOwnerGuardian</c>
/// against <c>SetDungeonSiegerGuardian</c>); an environmental one follows whoever holds the post.
/// </summary>
public readonly record struct SiegeGuardian(int DungeonId, int Post, bool Environmental, bool ForOriginalOwner);

/// <summary>Combat reads a snapshot; it never takes the guild database gate or depends on WarpService.</summary>
public sealed class GuildRuntime
{
    private readonly ConcurrentDictionary<long, long> _effective = new();
    private readonly ConcurrentDictionary<int, GuildSiegeSide> _sieges = new();
    private readonly ConcurrentDictionary<long, (int Dungeon, bool Core)> _objectives = new();
    private readonly ConcurrentDictionary<(int Dungeon, int Post), bool> _taken = new();
    private readonly ConcurrentDictionary<long, SiegeGuardian> _guardians = new();
    private readonly TimeProvider _time;
    public GuildRuntime(TimeProvider time = null) => _time = time ?? TimeProvider.System;
    public long Effective(long? guild) => guild is > 0 ? _effective.GetValueOrDefault(guild.Value, guild.Value) : 0;
    public void SetGuild(long guild, long effective) => _effective[guild] = effective;
    public void SetSiege(GuildSiegeSide siege) => _sieges[siege.DungeonId] = siege;
    public void RemoveSiege(int dungeon)
    {
        _sieges.TryRemove(dungeon, out _);
        foreach (var item in _objectives) if (item.Value.Dungeon == dungeon) _objectives.TryRemove(item.Key, out _);
        foreach (var post in _taken.Keys) if (post.Dungeon == dungeon) _taken.TryRemove(post, out _);
        foreach (var item in _guardians) if (item.Value.DungeonId == dungeon) _guardians.TryRemove(item.Key, out _);
    }
    public void SetObjective(long instance, int dungeon, bool core) => _objectives[instance] = (dungeon, core);
    public bool IsObjective(long instance) => _objectives.ContainsKey(instance);
    public bool TryObjective(long instance, out int dungeon, out bool core)
    {
        if (_objectives.TryGetValue(instance, out var value)) { dungeon = value.Dungeon; core = value.Core; return true; }
        dungeon = 0; core = false; return false;
    }

    public void SetGuardian(long instance, SiegeGuardian guardian) => _guardians[instance] = guardian;

    /// <summary>A guardian died: the core falls only once its own are gone. An environmental one comes back.</summary>
    public void GuardianDied(long instance)
    {
        if (_guardians.TryGetValue(instance, out var guardian) && !guardian.Environmental) _guardians.TryRemove(instance, out _);
    }

    /// <summary><c>IsDungeonSiegeCoreInvincible</c>: a living guardian of the core protects it.</summary>
    public bool IsCoreGuarded(int dungeon)
    {
        foreach (var guardian in _guardians.Values)
            if (guardian.DungeonId == dungeon && guardian.Post == 0 && !guardian.Environmental) return true;
        return false;
    }

    /// <summary><c>own_by_original_owner</c>: whether the side that held the dungeon at the start holds a post, 0 being the core.</summary>
    public bool OriginalHolds(GuildSiegeSide siege, int post) =>
        post == 0 ? siege.CoreUntaken : !_taken.ContainsKey((siege.DungeonId, post));

    /// <summary>
    /// The activation condition of a post's prop: during the siege of that dungeon, a player of one side, the other
    /// holding the post.
    /// </summary>
    public bool CanTakePost(ConnectionInfo info, int dungeon, int post)
    {
        var siege = Siege(info);
        if (siege is null || siege.DungeonId != dungeon || Array.TrueForAll(siege.Definition.Posts, p => p.Id != post)) return false;
        return Side(info, siege) switch { 1 => OriginalHolds(siege, post), 2 => !OriginalHolds(siege, post), _ => false };
    }

    /// <summary><c>ChangeOwner</c>: the post goes to the other side.</summary>
    public void ChangePost(int dungeon, int post)
    {
        if (!_taken.TryRemove((dungeon, post), out _)) _taken[(dungeon, post)] = true;
    }

    /// <summary>
    /// <c>GetNearestTacticalPosition</c>: where a player of the siege comes back to life — its side's starting point, or a
    /// post its side holds when it is nearer. The holder of the core that fell beside it comes back at the defence point.
    /// </summary>
    public (int X, int Y)? RespawnPoint(ConnectionInfo info)
    {
        var siege = Siege(info);
        var side = siege is null ? 0 : Side(info, siege);
        if (side == 0) return null;
        var definition = siege.Definition;
        var owner = Effective(info.GuildId) == siege.CurrentOwner;
        (int X, int Y) start = owner ? (definition.DefenceX, definition.DefenceY) : (definition.SiegeX, definition.SiegeY);
        double Distance(int x, int y) => Math.Sqrt(Math.Pow(x - (double)info.X, 2) + Math.Pow(y - (double)info.Y, 2));
        var nearest = start;
        var distance = Distance(start.X, start.Y);
        foreach (var post in definition.Posts)
            if (OriginalHolds(siege, post.Id) == (side == 2) && Distance(post.X, post.Y) < distance)
            {
                nearest = (post.X, post.Y);
                distance = Distance(post.X, post.Y);
            }

        return owner && Distance(definition.CoreX, definition.CoreY) < distance ? start : nearest;
    }

    public GuildSiegeSide Siege(int dungeon) => _sieges.GetValueOrDefault(dungeon);
    public GuildSiegeSide Siege(ConnectionInfo info)
    {
        if (info.Layer != 1) return null;
        foreach (var siege in _sieges.Values)
            if (_time.GetUtcNow() <= siege.EndsAt && siege.Definition.CellX == (int)(info.X / 16128)
                && siege.Definition.CellY == (int)(info.Y / 16128)) return siege;
        return null;
    }
    public int Side(ConnectionInfo info, GuildSiegeSide siege)
    {
        var guild = Effective(info.GuildId);
        return guild == siege.Attacker ? 1 : guild > 0 && guild == siege.Defender ? 2 : 0;
    }
    public bool WarEnemy(ConnectionInfo first, ConnectionInfo second)
    {
        var siege = Siege(first);
        return siege is not null && second.Layer == first.Layer
            && siege.Definition.CellX == (int)(second.X / 16128) && siege.Definition.CellY == (int)(second.Y / 16128)
            && Side(first, siege) != 0 && Side(second, siege) != 0 && Side(first, siege) != Side(second, siege);
    }
    public bool CanDamage(GameClient player, long instance)
    {
        if (_guardians.TryGetValue(instance, out var guardian))
        {
            var war = Siege(player.ConnectionInfo);
            if (war is null || war.DungeonId != guardian.DungeonId) return false;
            var original = guardian.Environmental ? OriginalHolds(war, guardian.Post) : guardian.ForOriginalOwner;
            return Side(player.ConnectionInfo, war) == (original ? 1 : 2);
        }
        if (!TryObjective(instance, out var dungeon, out var core)) return true;
        var siege = Siege(player.ConnectionInfo);
        if (siege is null || siege.DungeonId != dungeon || Side(player.ConnectionInfo, siege) == 0) return false;
        var guild = Effective(player.ConnectionInfo.GuildId);
        return core ? guild != siege.CurrentOwner && !IsCoreGuarded(dungeon) : guild == siege.CurrentOwner;
    }
}

/// <summary>The kill relay breaks the combat/warp/dungeon dependency cycle.</summary>
public sealed class GuildCombatEvents
{
    public Func<GameClient, MonsterInstance, long, MonsterKillReward, Task<MonsterKillReward>> Killed { get; set; }
    public Task<MonsterKillReward> OnKilledAsync(GameClient player, MonsterInstance monster, long instance, MonsterKillReward reward) =>
        Killed?.Invoke(player, monster, instance, reward) ?? Task.FromResult(reward);
}
