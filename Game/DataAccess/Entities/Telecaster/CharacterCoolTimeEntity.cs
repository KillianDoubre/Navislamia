namespace Navislamia.Game.DataAccess.Entities.Telecaster;

public enum CoolTimeKind
{
    Skill = 0,
    ItemGroup = 1,

    /// <summary>One point of energy and the time it has left before it fades.</summary>
    Energy = 2
}

/// <summary>
/// A cool time still running when the character left, in ticks: the time spent offline is not counted. Card 0 is the player,
/// other cards identify their summons.
/// </summary>
public class CharacterCoolTimeEntity
{
    public long Id { get; set; }
    public long CharacterId { get; set; }
    public long SummonCardId { get; set; }
    public CoolTimeKind Kind { get; set; }

    /// <summary>The skill, or the item's <c>cool_time_group</c>, or the rank of the point of energy.</summary>
    public int Code { get; set; }
    public long RemainingTicks { get; set; }
    public long TotalTicks { get; set; }
}
