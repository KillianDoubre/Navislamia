namespace Navislamia.Game.Services.Stats;

/// <summary>Whose stats a parameter based effect adds up, and who gets the result.</summary>
public enum ParamSource
{
    /// <summary><c>EF_INC_PARAM_BASED_PARAM</c> (32301): the owner's own stats, to itself.</summary>
    Self,

    /// <summary><c>EF_INC_SUMMON_PARAM_BASED_PARAM</c> (32302): the master's stats, to its summons.</summary>
    Master,

    /// <summary><c>EF_INC_SUMMON_PARAM_BASED_SUMMON_PARAM</c> (32303): the main summon's stats, to the summons.</summary>
    Summon,

    /// <summary><c>EF_INC_PARAM_BASED_SUMMON_PARAM</c> (32304): the main summon's stats, to its master.</summary>
    MainSummon
}

/// <summary>
/// One half of a parameter based passive at a given level (<c>StructCreature::calcParamBasedStat</c> and
/// <c>calcParamBasedAttribute</c>): the stats of <paramref name="SourceA"/> and <paramref name="SourceB"/> are added up,
/// then <paramref name="RatioA"/> of the sum goes to each target of the first mask and <paramref name="RatioB"/> to each
/// of the second. A stat target reads the stat sources only.
/// </summary>
public readonly record struct ParamBasedEffect(ParamSource Source, uint SourceA, uint SourceB, uint TargetA, float RatioA,
    uint TargetB, float RatioB)
{
    /// <summary>What the sources are worth in <paramref name="block"/>; <paramref name="parametersOnly"/> for a stat target.</summary>
    public float Sum(StatBlock block, bool parametersOnly)
    {
        var sum = 0f;
        foreach (var target in ParameterBitset.Decode(SourceA))
        {
            if (!parametersOnly || ParameterBitset.IsParameter(target))
            {
                sum += block.Get(target);
            }
        }

        if (!parametersOnly)
        {
            foreach (var target in ParameterBitset.DecodeSecond(SourceB))
            {
                sum += block.Get(target);
            }
        }

        return sum;
    }
}
