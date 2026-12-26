using Microsoft.Extensions.Options;
using Navislamia.Configuration.Options;
using Navislamia.Game.Maps;
using Navislamia.Game.Network.Clients;

namespace Navislamia.Game.Services;

public interface IPkFieldService
{
    bool IsPkField(ConnectionInfo info);

    /// <summary>The <c>WorldLocation.location_type</c> of where the player stands, 0 when it is not known.</summary>
    short LocationType(ConnectionInfo info) => 0;

    /// <summary>Whether a booth may stand where the player is.</summary>
    bool AllowsBooth(ConnectionInfo info) => true;
}

public sealed class PkFieldService : IPkFieldService
{
    private readonly IMapService maps;
    private readonly IWorldLocationService locations;
    private readonly IOptionsMonitor<GameRuleOptions> rules;
    public PkFieldService(IMapService maps, IWorldLocationService locations, IOptionsMonitor<GameRuleOptions> rules)
    {
        this.maps = maps;
        this.locations = locations;
        this.rules = rules;
    }
    public static bool AllowsPk(int id, short type) => id != 110900
        && type is not (1 or 3 or 5 or 7 or 8 or 9 or 10 or 11 or 15 or 16);

    /// <summary>
    /// <c>StructPlayer::IsBoothOpenable</c>: the flea market (<c>LOCATION_MARICAT_MARKET</c>). The Hidden Village
    /// (<c>LOCATION_ID_SECROUTE_1</c>, <c>_2</c> and <c>_AUCTION</c>) is this server's addition.
    /// </summary>
    public static bool AllowsBooth(int id, short type) => type == 10 || id is 130100 or 130101 or 130107;

    public short LocationType(ConnectionInfo info) => Location(info).Type;

    public bool AllowsBooth(ConnectionInfo info)
    {
        var (id, type) = Location(info);
        return AllowsBooth(id, type);
    }

    private (int Id, short Type) Location(ConnectionInfo info)
    {
        var (x, y) = Buffs.SkillCastRangeRules.PlayerPosition(info, ServerClock.Now);
        var id = maps.GetLocationId(x, y);
        return id != 0 && locations.TryGet(id, out var location) ? (id, location.LocationType) : (0, (short)0);
    }

    public bool IsPkField(ConnectionInfo info)
    {
        if (rules.CurrentValue.PkFieldsEverywhere) return true;
        var (id, type) = Location(info);
        // Missing terrain/data must not turn a town into a combat field.
        return id != 0 && AllowsPk(id, type);
    }
}
