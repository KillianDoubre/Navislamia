using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Navislamia.Game.DataAccess.Entities.Enums;
using Navislamia.Game.Network.Clients;

namespace Navislamia.Game.Services.Channels;

/// <summary>
/// A channel area from <c>ChannelResource</c> merged with its <c>ChannelUserLimitResource</c> limits
/// (<c>proper_user</c> and <c>max_channel_num</c>). Coordinates are normalized so inverted rectangles match too.
/// </summary>
public sealed record ChannelDefinition(
    int Id,
    float MinX,
    float MinY,
    float MaxX,
    float MaxY,
    ChannelType Type,
    int ProperUser,
    int MaxChannelNum)
{
    public bool Contains(float x, float y) => x >= MinX && x <= MaxX && y >= MinY && y <= MaxY;
}

/// <summary>
/// Official <c>ChannelManager</c>: tracks occupancy of <see cref="ChannelType.UserLimit"/> areas (Trainee Island 1000,
/// the eight Deathmatch arenas 120501–120504 / 120601–120604, and the other user-limited zones) and assigns overflow
/// layers when a layer reaches <c>proper_user</c>.
/// </summary>
public interface IChannelManager
{
    IReadOnlyList<ChannelDefinition> Channels { get; }

    int GetChannelId(float x, float y);

    ChannelType GetChannelType(int channelId);

    /// <summary>Lowest layer below <c>proper_user</c>, or the least-populated layer when all are full; 0 outside user-limited channels.</summary>
    byte GetProperLayer(float x, float y);

    int GetPlayerCount(int channelId, byte layer);

    /// <summary>
    /// <c>GetMaxChannelNo</c>: the channels of a user-limited area are numbered from 1; 1 for anything else. The official server
    /// registers one more than <c>max_channel_num</c> (its loop tests <c>&gt;</c>), which no menu should offer.
    /// </summary>
    int GetMaxChannelNumber(int channelId);

    /// <summary><c>GetLayerOfChannel</c>: here the first channel is the area's own layer 0. 0 for a channel that does not exist.</summary>
    byte GetLayerOfChannel(int channelId, int number);

    /// <summary>Resolves the layer for login at (<paramref name="x"/>, <paramref name="y"/>).</summary>
    byte PlaceAtLogin(float x, float y, byte layer);

    /// <summary>Resolves the target layer when warping from the client's current position to (<paramref name="targetX"/>, <paramref name="targetY"/>).</summary>
    byte ResolveWarpLayer(GameClient client, float targetX, float targetY, byte requestedLayer);

    /// <summary>Registers or updates a player's channel/layer membership (cloning monsters on overflow layers as needed).</summary>
    void Enter(GameClient client, float x, float y, byte layer);

    /// <summary>Removes a player from its tracked channel/layer (releasing overflow-layer monsters when empty).</summary>
    void Leave(GameClient client);
}

public sealed class ChannelManager : IChannelManager
{
    private readonly System.Threading.Lock _gate = new();
    private readonly ChannelDefinition[] _channels;
    private readonly FrozenDictionary<int, ChannelDefinition> _byId;
    private readonly Dictionary<(int ChannelId, byte Layer), HashSet<GameClient>> _members = new();
    private readonly Dictionary<GameClient, (int ChannelId, byte Layer)> _membership = new();
    private readonly MonsterWorldState _monsters;

    public ChannelManager(MonsterWorldState monsters = null) : this(LoadEmbedded(), monsters) { }

    public ChannelManager(IEnumerable<ChannelDefinition> definitions, MonsterWorldState monsters = null)
    {
        _monsters = monsters;
        _channels = definitions.ToArray();
        _byId = _channels.ToFrozenDictionary(c => c.Id);
    }

    public IReadOnlyList<ChannelDefinition> Channels => _channels;

    public static IReadOnlyList<ChannelDefinition> LoadEmbedded()
    {
        using var stream = typeof(ChannelManager).Assembly
            .GetManifestResourceStream("Navislamia.ChannelResources.json")
            ?? throw new InvalidOperationException("The embedded channel resource list is missing");
        var rows = JsonSerializer.Deserialize<Row[]>(stream) ?? Array.Empty<Row>();
        return rows.Select(r => new ChannelDefinition(
            r.Id,
            Math.Min(r.Left, r.Right),
            Math.Min(r.Top, r.Bottom),
            Math.Max(r.Left, r.Right),
            Math.Max(r.Top, r.Bottom),
            (ChannelType)r.Type,
            Math.Max(0, r.ProperUser),
            Math.Max(1, r.MaxChannelNum))).ToArray();
    }

    public int GetChannelId(float x, float y)
    {
        foreach (var channel in _channels)
        {
            if (channel.Contains(x, y))
            {
                return channel.Id;
            }
        }

        return 0;
    }

    public ChannelType GetChannelType(int channelId) =>
        _byId.TryGetValue(channelId, out var channel) ? channel.Type : default;

    public byte GetProperLayer(float x, float y)
    {
        var id = GetChannelId(x, y);
        return id == 0 ? (byte)0 : GetProperLayer(id);
    }

    public byte GetProperLayer(int channelId)
    {
        if (!_byId.TryGetValue(channelId, out var channel)
            || channel.Type != ChannelType.UserLimit
            || channel.MaxChannelNum <= 1)
        {
            return 0;
        }

        var max = Math.Min(channel.MaxChannelNum, byte.MaxValue);
        lock (_gate)
        {
            byte bestLayer = 0;
            var bestCount = int.MaxValue;
            for (var i = 0; i < max; i++)
            {
                var layer = (byte)i;
                var count = _members.TryGetValue((channelId, layer), out var set) ? set.Count : 0;
                if (channel.ProperUser > 0 && count < channel.ProperUser)
                {
                    return layer;
                }

                if (count < bestCount)
                {
                    bestCount = count;
                    bestLayer = layer;
                }
            }

            return bestLayer;
        }
    }

    public int GetPlayerCount(int channelId, byte layer)
    {
        lock (_gate)
        {
            return _members.TryGetValue((channelId, layer), out var set) ? set.Count : 0;
        }
    }

    public int GetMaxChannelNumber(int channelId) =>
        _byId.TryGetValue(channelId, out var channel) && channel.Type == ChannelType.UserLimit
            ? Math.Min(channel.MaxChannelNum, byte.MaxValue) : 1;

    public byte GetLayerOfChannel(int channelId, int number) =>
        number >= 1 && number <= GetMaxChannelNumber(channelId) ? (byte)(number - 1) : (byte)0;

    public byte PlaceAtLogin(float x, float y, byte layer)
    {
        var channelId = GetChannelId(x, y);
        if (channelId != 0 && GetChannelType(channelId) == ChannelType.UserLimit)
        {
            return GetProperLayer(channelId);
        }

        return layer;
    }

    public byte ResolveWarpLayer(GameClient client, float targetX, float targetY, byte requestedLayer)
    {
        var info = client.ConnectionInfo;
        var currentChannelId = GetChannelId(info.X, info.Y);
        var targetChannelId = GetChannelId(targetX, targetY);

        if (targetChannelId != 0 && _byId.TryGetValue(targetChannelId, out var target)
            && target.Type == ChannelType.UserLimit)
        {
            if (currentChannelId == targetChannelId && requestedLayer < target.MaxChannelNum)
            {
                return requestedLayer;
            }

            if (requestedLayer > 0 && requestedLayer < target.MaxChannelNum)
            {
                return requestedLayer;
            }

            return GetProperLayer(targetChannelId);
        }

        // Leaving a user-limited channel for open world resets the channel's overflow layer back to 0.
        if (targetChannelId == 0 && currentChannelId != 0
            && GetChannelType(currentChannelId) == ChannelType.UserLimit
            && requestedLayer == info.Layer)
        {
            return 0;
        }

        return requestedLayer;
    }

    public void Enter(GameClient client, float x, float y, byte layer)
    {
        if (client is null) return;
        var channelId = GetChannelId(x, y);
        ChannelDefinition channel = null;
        if (channelId != 0 && _byId.TryGetValue(channelId, out var found) && found.Type == ChannelType.UserLimit)
        {
            channel = found;
        }

        ChannelDefinition openedOverflow = null;
        byte openedLayer = 0;
        (int ChannelId, byte Layer)? emptiedOverflow = null;

        lock (_gate)
        {
            if (_membership.TryGetValue(client, out var prev))
            {
                if (channel is not null && prev.ChannelId == channel.Id && prev.Layer == layer)
                {
                    return;
                }

                emptiedOverflow = RemoveLocked(client, prev);
            }

            if (channel is not null)
            {
                var key = (channel.Id, layer);
                if (!_members.TryGetValue(key, out var set))
                {
                    set = new HashSet<GameClient>();
                    _members[key] = set;
                }

                var wasEmpty = set.Count == 0;
                set.Add(client);
                _membership[client] = key;
                if (wasEmpty && layer > 0)
                {
                    openedOverflow = channel;
                    openedLayer = layer;
                }
            }
        }

        if (emptiedOverflow is { } emptied)
        {
            _monsters?.RemoveChannelLayer(emptied.ChannelId, emptied.Layer);
        }

        if (openedOverflow is not null)
        {
            _monsters?.EnsureChannelLayer(openedOverflow.Id, openedLayer,
                openedOverflow.MinX, openedOverflow.MinY, openedOverflow.MaxX, openedOverflow.MaxY);
        }
    }

    public void Leave(GameClient client)
    {
        if (client is null) return;
        (int ChannelId, byte Layer)? emptiedOverflow = null;

        lock (_gate)
        {
            if (_membership.TryGetValue(client, out var prev))
            {
                emptiedOverflow = RemoveLocked(client, prev);
            }
        }

        if (emptiedOverflow is { } emptied)
        {
            _monsters?.RemoveChannelLayer(emptied.ChannelId, emptied.Layer);
        }
    }

    private (int ChannelId, byte Layer)? RemoveLocked(GameClient client, (int ChannelId, byte Layer) key)
    {
        _membership.Remove(client);
        if (!_members.TryGetValue(key, out var set))
        {
            return null;
        }

        set.Remove(client);
        if (set.Count != 0)
        {
            return null;
        }

        _members.Remove(key);
        return key.Layer > 0 ? key : null;
    }

    private sealed record Row(int Id, float Left, float Top, float Right, float Bottom, int Type, int ProperUser, int MaxChannelNum);
}
