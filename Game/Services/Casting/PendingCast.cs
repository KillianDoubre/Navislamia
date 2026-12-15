using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Packets.Game;

namespace Navislamia.Game.Services.Casting;

/// <summary>
/// A cast between its <c>ST_Casting</c> and its fire: the effect lands at <see cref="FireTick"/>, which a hit
/// can push back, and the cast can be cancelled until then (docs/packet-specs/socle-lancer-competences.md §5).
/// Guarded by <c>ConnectionInfo.CastLock</c>.
/// </summary>
public sealed class PendingCast
{
    public PendingCast(GameActionPackets.SkillRequest request, CastableBuffFields fields, byte skillLevel,
        long targetInstanceId, uint startTick, uint fireTick)
    {
        Request = request;
        Fields = fields;
        SkillLevel = skillLevel;
        TargetInstanceId = targetInstanceId;
        StartTick = startTick;
        FireTick = fireTick;
    }

    public GameActionPackets.SkillRequest Request { get; }
    public CastableBuffFields Fields { get; }
    public byte SkillLevel { get; }
    public long TargetInstanceId { get; }
    public uint StartTick { get; }
    public uint FireTick { get; set; }
    public Navislamia.Game.Network.Clients.GameClient PlayerTarget { get; init; }

    /// <summary>The item that cast the spell (<c>CastSkill( ..., pItem-&gt;GetHandle() )</c>), null for a learned one.</summary>
    public ItemCast Item { get; init; }

    /// <summary>A learned spell's price in items (<c>EF_ADD_STATE_BY_USING_ITEM</c>), erased when it fires; else null.</summary>
    public ItemCost Cost { get; init; }
}

/// <summary>
/// A spell an item casts (<c>ITEM_EFFECT_INSTANT::SKILL</c>, <c>StructCreature::onItemUseEffect</c>): its level, the item,
/// and what the item use does when the spell fires (a return feather is spent and leaves its back feather then).
/// </summary>
public sealed record ItemCast(byte SkillLevel, uint ItemHandle, System.Action<Navislamia.Game.Network.Clients.GameClient> OnFire);

/// <summary>The items a learned spell costs (<c>var0</c>, <c>var(level)</c>), judged on the bag before the cast began.</summary>
public sealed record ItemCost(int ItemCode, long Count);
