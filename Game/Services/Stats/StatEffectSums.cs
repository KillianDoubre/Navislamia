using System;
using System.Collections.Generic;

namespace Navislamia.Game.Services.Stats;

/// <summary>
/// The flat bonuses and the amplifiers of every source, summed per stat: the official <c>m_StatAmplifier</c> and
/// <c>m_AttributeAmplifier</c> add up, they never multiply each other.
/// </summary>
internal sealed class StatEffectSums
{
    private static readonly int Count = Enum.GetValues<StatTarget>().Length;

    private static readonly StatTarget[] All = Enum.GetValues<StatTarget>();

    private readonly float[] _flat = new float[Count];
    private readonly float[] _amplifiers = new float[Count];

    public StatEffectSums Add(IReadOnlyList<StatEffect> effects)
    {
        if (effects is null)
        {
            return this;
        }

        foreach (var effect in effects)
        {
            (effect.IsPercent ? _amplifiers : _flat)[(int)effect.Target] += effect.Value;
        }

        return this;
    }

    public float Amplifier(StatTarget target) => _amplifiers[(int)target];

    /// <summary>The seven stats: every flat bonus, then the summed amplifier.</summary>
    public void ApplyParameters(StatBlock block) => Apply(block, ParameterBitset.IsParameter);

    /// <summary>The attributes but max HP and MP, whose amplifier comes last (<see cref="ApplyVitalAmplifiers"/>).</summary>
    public void ApplyAttributes(StatBlock block)
    {
        block.MaxHp += _flat[(int)StatTarget.MaxHp];
        block.MaxMp += _flat[(int)StatTarget.MaxMp];
        Apply(block, target => !ParameterBitset.IsParameter(target) && target is not (StatTarget.MaxHp or StatTarget.MaxMp));
    }

    public void ApplyVitalAmplifiers(StatBlock block)
    {
        block.Amplify(StatTarget.MaxHp, Amplifier(StatTarget.MaxHp));
        block.Amplify(StatTarget.MaxMp, Amplifier(StatTarget.MaxMp));
    }

    private void Apply(StatBlock block, Func<StatTarget, bool> covers)
    {
        foreach (var target in All)
        {
            if (target == StatTarget.None || !covers(target))
            {
                continue;
            }

            var flat = _flat[(int)target];
            var amplifier = _amplifiers[(int)target];
            if (flat != 0f)
            {
                block.Add(target, flat);
            }

            if (amplifier != 0f)
            {
                block.Amplify(target, amplifier);
            }
        }
    }
}
