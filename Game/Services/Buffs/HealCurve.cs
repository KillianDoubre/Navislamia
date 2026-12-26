namespace Navislamia.Game.Services.Buffs;

/// <summary>
/// The heal formula, <c>StructSkill.cpp</c>'s <c>HEALING_SKILL_FUNCTOR</c>.
/// </summary>
/// <remarks>
/// <c>heal = magicPoint * (var0 + var1 * lvl) + var2 + var3 * lvl + enhance * var6
///        + targetMaxHp * (var4 + var5 * lvl + enhance * var7)</c>
/// <para>
/// The two enhance terms are folded into <c>var2</c> and <c>var4</c> by <see cref="SkillEnhancement"/>. NGemity writes the
/// last one <c>var7 * lvl</c>, which heals up to 5 % of the maximum too much at each cast.
/// </para>
/// </remarks>
public static class HealCurve
{
    public static int Amount(decimal[] vars, int skillLevel, float magicPoint, float targetMaxHp)
    {
        if (vars is null || vars.Length < 8)
        {
            return 0;
        }

        var perMagicPoint = Var(vars, 0) + Var(vars, 1) * skillLevel;
        var flat = Var(vars, 2) + Var(vars, 3) * skillLevel;
        var perMaxHp = Var(vars, 4) + Var(vars, 5) * skillLevel;

        var heal = magicPoint * perMagicPoint + flat + targetMaxHp * perMaxHp;
        return heal <= 0f ? 0 : (int)heal;
    }

    private static float Var(decimal[] vars, int index)
    {
        return (float)vars[index];
    }
}
