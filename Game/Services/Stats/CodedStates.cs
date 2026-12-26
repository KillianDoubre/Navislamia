using System.Collections.Generic;

namespace Navislamia.Game.Services.Stats;

/// <summary>
/// The stats of the states whose values are not <c>(mask, base, per level)</c> triplets: the control states
/// (<c>EF_MEZZ</c>), the transformations, the changes of form, the drains that stop the regeneration, and the states the
/// official code names one by one (<c>EF_MISC</c>, <c>CalculateStat.cpp:2895-3070</c>).
/// </summary>
internal static class CodedStates
{
    public const int Misc = 0, StealWithRegenStop = 40, Mezz = 82, Transformation = 104, ChangingForm = 114;

    public static readonly int[] EffectTypes = { Misc, StealWithRegenStop, Mezz, Transformation, ChangingForm };

    private const int Nightmare = 13601, StoneCurse = 6012, StoneCurseMortal = 6019, Frozen = 6009, TotalFrozen = 314113;
    private const int Hide = 6016, TraceOfFugitive = 201084, LightningCongestion = 163420, HuntingCreatureCard = 2051;

    /// <summary>The squall of arrows: an attack speed that only counts with the weapon class of its <c>value_0</c>.</summary>
    public const int ArrowSquall = 12678;

    public static IReadOnlyList<StateEffectTemplate> Templates(int stateId, int effectType, decimal[] values)
    {
        var result = new Builder(values);
        switch (effectType)
        {
            case StealWithRegenStop:
                result.StopRegeneration(result.Value(12) != 0m, result.Value(13) != 0m);
                break;
            case Mezz:
                result.Add(StatTarget.MaxHp, 6, false, -1).Add(StatTarget.MaxHp, 8, true, -1);
                result.Add(StatTarget.MaxMp, 10, false, -1).Add(StatTarget.MaxMp, 12, true, -1);
                break;
            case Transformation:
                result.Second(6).Second(9);
                break;
            case ChangingForm:
                result.Add(StatTarget.FixedMoveSpeed, 0, false);
                result.Add(StatTarget.MaxHp, 4, true).Add(StatTarget.MaxMp, 6, true);
                break;
            case Misc:
                OfCode(stateId, result);
                break;
        }

        return result.Templates;
    }

    private static void OfCode(int stateId, Builder result)
    {
        switch (stateId)
        {
            case Nightmare:
                result.Add(StatTarget.MagicDefence, 0, false);
                break;
            case StoneCurse or StoneCurseMortal:
                result.StopRegeneration(true, true);
                result.Add(StatTarget.Defence, 0, true).Add(StatTarget.MagicDefence, 2, true);
                break;
            case Frozen or TotalFrozen:
                result.Add(StatTarget.Defence, 0, true).Add(StatTarget.MagicDefence, 2, true);
                break;
            case Hide or TraceOfFugitive:
                result.Add(StatTarget.MoveSpeed, 0, true);
                break;
            case LightningCongestion:
                result.Add(StatTarget.AttackPointRight, 0, true).Add(StatTarget.AttackSpeed, 2, true);
                break;
            case HuntingCreatureCard:
                result.Add(StatTarget.CreatureCardChance, 0, false);
                break;
            case ArrowSquall:
                result.Add(StatTarget.AttackSpeed, 2, true);
                break;
        }
    }

    private sealed class Builder(decimal[] values)
    {
        public List<StateEffectTemplate> Templates { get; } = new();

        public decimal Value(int index) => index < values.Length ? values[index] : 0m;

        public Builder Add(StatTarget target, int at, bool percent, int sign = 1)
        {
            if (Value(at) != 0m || Value(at + 1) != 0m)
            {
                Templates.Add(new StateEffectTemplate(target, sign * (float)Value(at), sign * (float)Value(at + 1), percent));
            }

            return this;
        }

        /// <summary><c>incParameter2</c>: a triplet over the second mask.</summary>
        public Builder Second(int at)
        {
            Templates.AddRange(ParameterBitset.Templates(Value(at), second: true, Value(at + 1), Value(at + 2), amplify: false));
            return this;
        }

        public void StopRegeneration(bool hp, bool mp)
        {
            if (hp) Templates.Add(new StateEffectTemplate(StatTarget.HpRegenStop, 1f, 0f, false));
            if (mp) Templates.Add(new StateEffectTemplate(StatTarget.MpRegenStop, 1f, 0f, false));
        }
    }
}
