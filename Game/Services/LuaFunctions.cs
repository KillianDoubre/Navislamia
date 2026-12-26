using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using MoonSharp.Interpreter;

namespace Navislamia.Game.Services;

/// <summary>
/// The official functions, each compiled when a script first names it: a dialogue uses a few of them, and
/// compiling the hundreds of others for it took 58 ms and 32 MiB.
/// </summary>
public sealed partial class LuaFunctions
{
    /// <param name="Others">The other functions the same text defines: a load leaves them as they were.</param>
    private sealed record Source(string Text, string[] Others);

    private readonly Dictionary<string, Source> _sources = new();

    /// <summary>Of two texts defining one name the later one counts, as if they had been run one after the other.</summary>
    public LuaFunctions Add(IEnumerable<string> texts)
    {
        foreach (var text in texts)
        {
            var names = Definition().Matches(text).Select(m => m.Groups[1].Value).Distinct().ToArray();
            foreach (var name in names) _sources[name] = new Source(text, names.Where(n => n != name).ToArray());
        }

        return this;
    }

    /// <summary>A fresh sandbox. What the caller sets in <see cref="Script.Globals"/> wins over an official function.</summary>
    /// <param name="clock">Adds <c>os.date</c> and <c>os.time</c>, nothing else of <c>os</c>.</param>
    public Script Sandbox(bool clock = false)
    {
        var script = new Script(CoreModules.Preset_HardSandbox | (clock ? CoreModules.OS_Time : CoreModules.None));
        var globals = script.Globals;
        globals.MetaTable = new Table(script)
        {
            ["__index"] = DynValue.NewCallback((_, args) =>
            {
                if (args.Count < 2 || args[1].Type != DataType.String || !_sources.TryGetValue(args[1].String, out var source))
                {
                    return DynValue.Nil;
                }

                var before = source.Others.Select(globals.RawGet).ToArray();
                script.DoString(source.Text);
                for (var i = 0; i < before.Length; i++) globals[source.Others[i]] = before[i] ?? DynValue.Nil;
                return globals.RawGet(args[1].String) ?? DynValue.Nil;
            })
        };
        return script;
    }

    [GeneratedRegex(@"^\s*function\s+(\w+)", RegexOptions.Multiline)]
    private static partial Regex Definition();
}
