using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets.Enums;

namespace Navislamia.Game.Network.Packets.Game;

/// <summary>
/// The single place that composes the whole <c>status</c> mask of an actor, by nature of actor,
/// for the two frames that carry it: the creature information of <c>TM_SC_ENTER</c> (3, offset 26)
/// and <c>TM_SC_STATUS_CHANGE</c> (500, offset 11).
///
/// The field is an instant-snapshot of every flag the actor carries, never a delta — NGemity
/// recomputes it in <c>Messages::GetStatusCode</c> on every broadcast
/// (<c>Chihiro/src/Network/Messages.cpp:557-620</c>) and each of NavisLamia's send sites used to
/// pass a bare bit or a literal <c>0</c>. Routing every site through here is what keeps a second
/// flag from silently clearing the first.
/// </summary>
public static class ActorStatus
{
    /// <summary>
    /// A player's mask. <paramref name="pkModeOn"/> is <c>TCS_FlagPkOn</c> (<see
    /// cref="CreatureStatus.PlayerPkOn"/>); <paramref name="sitting"/>, <paramref name="battleMode"/> and
    /// <paramref name="walking"/> are the three states the GM commands <c>/sitdown</c>, <c>/battle</c> and
    /// <c>/walk</c> toggle. <paramref name="boothType"/> is the open booth's type — 1 sells (<see
    /// cref="CreatureStatus.PlayerSellBooth"/>), 2 buys (<see cref="CreatureStatus.PlayerBuyBooth"/>), 0
    /// none. Bloody and demoniac states start at 100 and 1000 immoral points. Every flag is passed on every
    /// send: the mask is a snapshot — prefer <see cref="ForPlayer(ConnectionInfo)"/>, which reads them all.
    /// </summary>
    public static uint ForPlayer(bool pkModeOn, bool sitting = false, bool battleMode = false,
        bool walking = false, byte boothType = 0, decimal immoralPoint = 0m)
    {
        var status = boothType switch
        {
            1 => CreatureStatus.PlayerSellBooth,
            2 => CreatureStatus.PlayerBuyBooth,
            _ => 0u
        };

        if (pkModeOn)
        {
            status |= CreatureStatus.PlayerPkOn;
        }

        if (sitting)
        {
            status |= CreatureStatus.PlayerSitdown;
        }

        if (battleMode)
        {
            status |= CreatureStatus.BattleMode;
        }

        if (walking)
        {
            status |= CreatureStatus.PlayerWalking;
        }

        if (immoralPoint >= Navislamia.Game.Services.MoralityRules.BloodyLimit) status |= CreatureStatus.PlayerBloody;
        if (immoralPoint >= Navislamia.Game.Services.MoralityRules.DemoniacLimit) status |= CreatureStatus.PlayerDemoniac;

        return status;
    }

    /// <summary>
    /// A player's whole mask, read from its session: every state the mask carries, in one place. A game master and
    /// up wears <see cref="CreatureStatus.PlayerGm"/>, as the official <c>GetStatusCode</c> sets <c>FLAG_GM</c> for a
    /// permission of 100 (<c>GameMessage.cpp:1821</c>).
    /// </summary>
    public static uint ForPlayer(ConnectionInfo info) =>
        ForPlayer(info.PkMode, info.IsSitting, info.IsBattleMode, info.IsWalking, info.BoothType, info.ImmoralPoint)
        | (info.IsInvisible ? CreatureStatus.Invisible : 0u)
        | (info.IsCompeting ? CreatureStatus.PlayerCompeting : 0u)
        | (Navislamia.Game.Services.GmCommands.StaffRoles.Of(info.CharacterPermission)
            >= Navislamia.Game.Services.GmCommands.StaffRole.GameMaster ? CreatureStatus.PlayerGm : 0u);

    /// <summary>
    /// A monster's mask. <paramref name="dead"/> is the corpse flag; the corpse outlives the death
    /// and its <c>TM_SC_LEAVE</c> is deferred by the combat tick.
    /// </summary>
    public static uint ForMonster(bool dead = false) => dead ? CreatureStatus.MonsterDead : 0u;

    /// <summary>
    /// An NPC's mask, as one player sees it: the quest mark over its head (<see cref="Navislamia.Game.Services.QuestMarkRules"/>),
    /// the only NPC flag this client reads.
    /// </summary>
    public static uint ForNpc(uint questMark = 0) => questMark;

    /// <summary>
    /// A summon's mask: the official <c>GetStatusCode</c> gives a summon the battle stance only
    /// (<c>FLAG_BATTLE_MODE</c>, set by <c>/battle</c>); NGemity sends <c>UNIT_FIELD_STATUS</c>, which nothing
    /// sets.1, offset 26.
    /// </summary>
    public static uint ForSummon(bool battleMode = false) => battleMode ? CreatureStatus.BattleMode : 0u;

    /// <summary>
    /// A familier's (pet's) mask: like <see cref="ForSummon"/>, no pet flag is established for Epic 7.3 —
    /// the <c>creatureInfo.status</c> of <c>TM_SC_ENTER</c> (3, offset 26) is written from this mask and no
    /// reference sets a bit for a pet.
    /// </summary>
    public static uint ForPet() => 0u;
}
