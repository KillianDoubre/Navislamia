using Navislamia.Game.Scripting;
using NUnit.Framework;
using NUnit.Framework.Interfaces;
using NUnit.Framework.Internal;

namespace Tests;

/// <summary>
/// Runs the official Lua itself, which this repository does not hold (<see cref="OfficialScripts"/>): skipped in a build
/// that does not have it, such as the one of the CI.
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class)]
public sealed class NeedsOfficialScriptsAttribute : NUnitAttribute, IApplyToTest
{
    public void ApplyToTest(Test test)
    {
        if (OfficialScripts.Missing.Count == 0 || test.RunState == RunState.NotRunnable) return;
        test.RunState = RunState.Ignored;
        test.Properties.Set(PropertyNames.SkipReason, "Built without the official scripts (tools/export_official_scripts.py)");
    }
}
