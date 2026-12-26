using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Enums;

namespace Navislamia.Game.Services.Combat;

/// <summary>
/// Whoever enters the world or is warped cannot be struck, its creatures neither, until its first act or for 20 s
/// (official <c>SetInvincible</c> with <c>m_nWarpEndTime</c>, <c>INVINCIBLE_DURATION</c>): the client is still loading
/// the place while the monsters around already see the character.
/// </summary>
public static class ArrivalProtection
{
    /// <summary><c>INVINCIBLE_DURATION</c>: 20 seconds.</summary>
    public const uint DurationTicks = 2000;

    public static bool Covers(ConnectionInfo info, uint now) =>
        info.ArrivedAt is { } arrived && unchecked(now - arrived) <= DurationTicks;

    /// <summary>
    /// The end of <c>onReadEvent</c> (Epic 7 server, <c>0x14013fba8</c>): any request ends it but those the client
    /// sends by itself, and the ones that say nothing of an intent to play. A chat line ends it by its own way.
    /// </summary>
    public static bool Survives(ushort request, uint target) => (GamePackets)request switch
    {
        GamePackets.TM_CS_QUERY or GamePackets.TM_CS_REGION_UPDATE or GamePackets.TM_CS_UPDATE
            or GamePackets.TM_TIMESYNC or GamePackets.TM_CS_SET_PROPERTY or GamePackets.TM_CS_GET_WEATHER_INFO
            or GamePackets.TM_CS_GET_BOOTHS_NAME or GamePackets.TM_CS_GAME_TIME or GamePackets.TM_CS_CHANGE_LOCATION
            or GamePackets.TM_CS_CHAT_REQUEST or GamePackets.TM_CS_DIALOG or GamePackets.TM_CS_RESURRECTION
            or GamePackets.TM_CS_CANCEL_ACTION or GamePackets.TM_CS_MONSTER_RECOGNIZE => true,
        GamePackets.TM_CS_TARGETING => target == 0,
        _ => false
    };
}
