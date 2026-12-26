using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Services.Interfaces;
using Navislamia.Game.Services.Stats;
using Serilog;

namespace Navislamia.Game.Services.Weight;

/// <summary>
/// Announces that a character's items changed. <see cref="CharacterService"/> publishes after every
/// operation that can change what is carried, and the storage after each move, so the carried weight
/// follows the bag without every service having to maintain it.
/// </summary>
public interface IInventoryChangeFeed
{
    event Action<string> Changed;

    /// <summary>
    /// The bag of a player in the world, read once after its changes: what the weight, the titles and the creature cards
    /// need, so that none of them reads it for itself.
    /// </summary>
    event Action<GameClient, IReadOnlyList<BagItem>> BagRead;

    void Publish(string characterName);

    void PublishBag(GameClient client, IReadOnlyList<BagItem> bag);
}

public sealed class InventoryChangeFeed : IInventoryChangeFeed
{
    public event Action<string> Changed;

    public event Action<GameClient, IReadOnlyList<BagItem>> BagRead;

    public void PublishBag(GameClient client, IReadOnlyList<BagItem> bag) => BagRead?.Invoke(client, bag);

    public void Publish(string characterName)
    {
        if (!string.IsNullOrEmpty(characterName))
        {
            Changed?.Invoke(characterName);
        }
    }
}

/// <summary>Each item resource's <c>weight</c>, and a bag's capacity (its <c>CarryWeight</c> effects).</summary>
public interface IItemWeightCatalog
{
    float WeightOf(int itemResourceId);

    float BagCapacity(int itemResourceId);
}

public sealed class ItemWeightCatalog : IItemWeightCatalog
{
    private readonly FrozenDictionary<int, float> _weights;
    private readonly IItemStatCatalog _effects;

    public ItemWeightCatalog(IItemResourceRepository repository, IItemStatCatalog effects)
    {
        _effects = effects;
        _weights = repository.GetWeightFields()
            .Where(field => field.Weight != 0)
            .ToFrozenDictionary(field => field.Id, field => (float)field.Weight);
        Log.ForContext<ItemWeightCatalog>().Debug("Loaded the weight of {count} item resources", _weights.Count);
    }

    public float WeightOf(int itemResourceId) => _weights.GetValueOrDefault(itemResourceId);

    public float BagCapacity(int itemResourceId) => _effects?.GetEffects(itemResourceId)
        .Where(effect => effect.Target == StatTarget.MaxWeight && !effect.IsPercent)
        .Sum(effect => effect.Value) ?? 0f;
}

public interface ICarriedWeightService
{
    /// <summary>At world entry, from the items already loaded.</summary>
    void Seed(ConnectionInfo info, IEnumerable<ItemEntity> items);

    float WeightOf(int itemResourceId, long count);

    bool CanCarry(ConnectionInfo info, float added);

    bool CanCarry(ConnectionInfo info, int itemResourceId, long count);

    bool CanTakeOffBag(ConnectionInfo info, int bagResourceId);

    /// <summary>Whether the load still fits once the worn bag is replaced by another one.</summary>
    bool CanReplaceBag(ConnectionInfo info, int wornBagId, int newBagId) => true;

    /// <summary>The character's <c>TS_SC_MOVE</c> speed: its stat move speed, its load, divided by 7.</summary>
    byte RealMoveSpeed(ConnectionInfo info);
}

/// <summary>
/// Keeps <see cref="ConnectionInfo.CarriedWeight"/> in step with the bag: seeded at world entry, re-read
/// from the database after every announced change (<see cref="IInventoryChangeFeed"/>), one refresh at a
/// time per session with a rerun when a change arrives during one.
/// </summary>
public sealed class CarriedWeightService : ICarriedWeightService
{
    private readonly ILogger _logger = Log.ForContext<CarriedWeightService>();
    private readonly IItemWeightCatalog _catalog;
    private readonly IStatService _stats;
    private readonly ICharacterService _characters;
    private readonly IPlayerVisibilityService _players;
    private readonly IInventoryChangeFeed _feed;

    public CarriedWeightService(IItemWeightCatalog catalog, IStatService stats, ICharacterService characters,
        IPlayerVisibilityService players, IInventoryChangeFeed feed)
    {
        _catalog = catalog;
        _stats = stats;
        _characters = characters;
        _players = players;
        _feed = feed;
        if (feed is not null)
        {
            feed.Changed += OnChanged;
        }
    }

    public void Seed(ConnectionInfo info, IEnumerable<ItemEntity> items)
    {
        Read(info, items?.Select(BagItem.Of).ToArray() ?? Array.Empty<BagItem>());
    }

    /// <summary>The stat block's maximum; unknown (no stats) means no limit rather than none at all.</summary>
    public float MaxWeight(ConnectionInfo info)
    {
        var total = _stats is null ? null : _stats.Compute(info).Total;
        return total is null ? float.PositiveInfinity : total.MaxWeight;
    }

    public float WeightOf(int itemResourceId, long count) => _catalog.WeightOf(itemResourceId) * count;

    public bool CanCarry(ConnectionInfo info, float added) =>
        WeightRules.Fits(info.CarriedWeight, MaxWeight(info), added);

    public bool CanCarry(ConnectionInfo info, int itemResourceId, long count) =>
        CanCarry(info, WeightOf(itemResourceId, count));

    public bool CanTakeOffBag(ConnectionInfo info, int bagResourceId) =>
        WeightRules.CanTakeOffBag(info.CarriedWeight, MaxWeight(info), _catalog.BagCapacity(bagResourceId));

    public bool CanReplaceBag(ConnectionInfo info, int wornBagId, int newBagId) =>
        WeightRules.CanReplaceBag(info.CarriedWeight, MaxWeight(info), _catalog.BagCapacity(wornBagId),
            _catalog.BagCapacity(newBagId));

    public byte MoveSpeed(ConnectionInfo info, byte speed) =>
        WeightRules.MoveSpeed(speed, info.CarriedWeight, MaxWeight(info));

    public byte RealMoveSpeed(ConnectionInfo info)
    {
        var total = _stats?.Compute(info).Total;
        if (total is null)
        {
            return ConnectionInfo.EchoedMoveSpeed;
        }

        return WeightRules.RealMoveSpeed(total.MoveSpeed, info.CarriedWeight, total.MaxWeight);
    }

    public async Task RefreshAsync(GameClient client)
    {
        try
        {
            await client.ConnectionInfo.WeightRefresh.RunAsync(() => WeighAsync(client));
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not weigh the bag of {clientTag}", client.ClientTag);
        }
    }

    private async Task WeighAsync(GameClient client)
    {
        var info = client.ConnectionInfo;
        var name = info.CharacterName;
        if (string.IsNullOrEmpty(name))
        {
            return;
        }

        var items = await _characters.GetBagAsync(name);
        if (info.CharacterName == name)
        {
            Read(info, items);
            _feed?.PublishBag(client, items);
        }
    }

    /// <summary>What the session keeps of the bag: its weight, and when something in it runs out.</summary>
    private void Read(ConnectionInfo info, BagItem[] items)
    {
        info.CarriedWeight = WeightRules.Carried(items, _catalog.WeightOf);
        info.HasItemClocks = items.Any(item => item.RemainingTime > 0);
        Interlocked.Exchange(ref info.NextItemExpiry, ItemPeriod.Next(items)?.Ticks ?? 0);
    }

    private void OnChanged(string characterName)
    {
        if (_players.Registry.FindByName(characterName) is { } client)
        {
            _ = RefreshAsync(client);
        }
    }
}
