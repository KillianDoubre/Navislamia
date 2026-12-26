using Navislamia.Game.Network.Packets;

namespace Navislamia.Game.Services;

/// <summary>
/// What a skill card judgement decided. The reference answers every refusal with its own
/// <see cref="ResultCode"/> and success with nothing but the <c>TM_SC_SKILLCARD_INFO</c> echo, so the
/// outcome has to survive the call to the database gate.
/// </summary>
public enum SkillCardBindOutcome
{
    Success,
    NotFound,
    NotActable,
    AccessDenied
}

/// <summary>
/// The verdict of one skill card judgement: the outcome, the code the client is answered with and the
/// value the reference echoes back (the item or the target handle, depending on the refusal — NGemity
/// <c>WorldSession.cpp:1706-1717</c>).
/// </summary>
public readonly record struct SkillCardBindResult(SkillCardBindOutcome Outcome, ushort ResponseCode, int Value)
{
    /// <summary>The loose pile the freed card took in, gone from the bag, and what the card's own row counts now.</summary>
    public long JoinedId { get; init; }
    public long Amount { get; init; }

    public static SkillCardBindResult Success { get; } =
        new(SkillCardBindOutcome.Success, (ushort)ResultCode.Success, 0);

    public bool Succeeded => Outcome == SkillCardBindOutcome.Success;

    public static SkillCardBindResult Refuse(SkillCardBindOutcome outcome, ResultCode code, int value)
    {
        return new SkillCardBindResult(outcome, (ushort)code, value);
    }
}

/// <summary>
/// What a <c>TM_CS_BIND_SKILLCARD</c> (284) write decided: the outcome, and the character and item it read
/// (the item carries the written bearer socket on success, and is <c>null</c> when the handle resolved to
/// nothing).
/// </summary>
public readonly record struct SkillCardBindAttempt(
    SkillCardBindOutcome Outcome,
    Navislamia.Game.DataAccess.Entities.Telecaster.CharacterEntity Character,
    Navislamia.Game.DataAccess.Entities.Telecaster.ItemEntity Item)
{
    /// <summary>The pile the bound card came out of, now a row of its own: only one card of a pile is bound.</summary>
    public Navislamia.Game.DataAccess.Entities.Telecaster.ItemEntity Rest { get; init; }
}
