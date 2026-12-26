using System;
using Navislamia.Game.DataAccess.Entities.Enums;

namespace Navislamia.Game.DataAccess.Entities.Telecaster;

public class ItemEntity : Entity
{
    public long? CharacterId { get; set; }
    public virtual CharacterEntity Character { get; set; }
    
    // relation not possible since you can't create a realation cross multiple contexts
    // (TelecasterContext => AuthContext)
    public int? AccountId { get; set; } 
    
    public int? EquippedBySummonId { get; set; }
    public virtual SummonEntity Summon { get; set; }
    
    public int? AuctionId { get; set; } 
    public virtual AuctionEntity Auction { get; set; }
    public virtual AuctionEntity RelatedAuction { get; set; }
    
    public int? StorageId { get; set; }  // relation required
    public virtual ItemStorageEntity ItemStorage { get; set; }
    
    public int Idx { get; set; } // probably for sorting e.g. Item place in warehouse rename to slot/uiSlot?
    public long ItemResourceId { get; set; } 
    public long Amount { get; set; }
    public uint Level { get; set; }
    public uint Enhance { get; set; }
    public int EtherealDurability { get; set; }
    public int[] RandomOptionTypes { get; set; } = Array.Empty<int>();
    public int[] RandomOptionVars { get; set; } = Array.Empty<int>();
    public decimal[] RandomOptionValues { get; set; } = Array.Empty<decimal>();
    public int Endurance { get; set; }
    public ItemFlag Flag { get; set; }
    public ItemGenerateSource GenerateBySource { get; set; }
    public ItemWearType WearInfo { get; set; }
    public long[] SocketItemIds { get; set; }
    /// <summary>The seconds an item that only runs out in the game has left (<see cref="Services.ItemPeriod"/>), 0 for any other.</summary>
    public int RemainingTime { get; set; }
    /// <summary>When the item runs out, null when it never does or while its in-game clock is paused.</summary>
    public DateTime? ExpiresAt { get; set; }
    /// <summary>The item whose look this one takes (<c>MIX_CHANGE_APPEARANCE_CODE</c>), 0 for its own.</summary>
    public int AppearanceCode { get; set; }
    public ElementalType ElementalEffectType { get; set; }
    public DateTime? ElementalEffectExpireTime { get; set; }
    public int ElementalEffectAttackPoint { get; set; }
    public int ElementalEffectMagicPoint { get; set; }
    
    public virtual PetEntity PetItem { get; set; }
    public virtual ItemStorageEntity RelatedItemStorage { get; set; }
}
