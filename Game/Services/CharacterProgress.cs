namespace Navislamia.Game.Services;

/// <summary>What a session writes back to its character. A null leaves the stored value alone.</summary>
public readonly record struct CharacterProgress(int Level, int JobLevel, long Exp, long Jp, long Gold, int Chaos, float X,
    float Y, bool PkMode, PvpProgress? Pvp = null, int? Stamina = null, Huntaholic.HuntaholicProgress? Huntaholic = null);
