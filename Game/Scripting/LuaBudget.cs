using System;
using System.Threading;
using MoonSharp.Interpreter;

namespace Navislamia.Game.Scripting;

/// <summary>
/// Runs a function of a script under an instruction budget: the scripts are the server's own, but one that never ends would
/// hold whatever waits for it, monsters and quests included.
/// </summary>
public sealed class LuaBudget(Script script, long instructions = LuaBudget.Instructions)
{
    public const long Instructions = 100_000;
    private const int MaxArguments = 8;

    // Only a coroutine is counted, and each one reserves megabytes of stacks: this one lives on and calls what it is given.
    private const string Runner = "local yield = ... return function(f, a, b, c, d, e, g, h, i) " +
                                  "while true do f, a, b, c, d, e, g, h, i = yield(f(a, b, c, d, e, g, h, i)) end end";

    private Coroutine _idle;

    public DynValue Run(string chunk) => Call(script.LoadString(chunk));

    public DynValue Call(DynValue function, params object[] arguments)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(arguments.Length, MaxArguments);
        // A function of the server is not Lua code: it has no instructions to count.
        if (function.Type == DataType.ClrFunction) return script.Call(function, arguments);

        // A script may call the server, which runs another one: that one gets its own coroutine.
        var runner = Interlocked.Exchange(ref _idle, null) ?? NewRunner();
        var result = runner.Resume([function, .. arguments]);
        // One that failed or went over is not used again.
        if (runner.State != CoroutineState.Suspended) throw new InvalidOperationException($"The script went over its budget of {instructions} instructions");
        _idle = runner;
        return result;
    }

    private Coroutine NewRunner()
    {
        var yield = DynValue.NewCallback((_, arguments) => DynValue.NewYieldReq(arguments.GetArray()));
        var coroutine = script.CreateCoroutine(script.Call(script.LoadString(Runner), yield)).Coroutine;
        coroutine.AutoYieldCounter = instructions;
        return coroutine;
    }
}
