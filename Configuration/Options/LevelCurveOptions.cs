namespace Navislamia.Configuration.Options;

/// <summary>
/// The 7.3 client's own experience curve (<c>DevConsole/level-curve.73.json</c>, <c>tools/export_client_exp.py</c> from
/// <c>db_exp.rdb</c>): index = level, value = the cumulative experience that leaves it. It replaces the 9.4
/// <c>LevelResources</c> curve, which differs from level 173 on. Empty: the database curve is used.
/// </summary>
public class LevelCurveOptions
{
    public long[] Exp { get; set; } = System.Array.Empty<long>();
}
