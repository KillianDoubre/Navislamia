using System;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Navislamia.Game.Scripting;

namespace Tests.Game;

[TestFixture]
public class ScriptBudgetTests
{
    private static ScriptService Scripts() => new(NullLogger<ScriptService>.Instance);

    [Test]
    public async Task A_script_that_never_ends_is_stopped_and_the_next_one_runs()
    {
        var scripts = Scripts();
        scripts.RunString("function forever() while true do end end").Should().Be(1);
        await Task.Run(() =>
        {
            scripts.RunString("forever()").Should().Be(0);
            scripts.CallGlobalFunction("forever").Should().BeNull();
            scripts.RunMonsterTrigger("forever", new MonsterScriptContext()).Should().BeFalse();
            scripts.RunQuestScript("forever()", new QuestScriptContext()).Should().Be(0);
        }).WaitAsync(TimeSpan.FromSeconds(30));
        for (var i = 0; i < 3; i++) scripts.RunString($"function answer() return {i} end").Should().Be(1);
        scripts.CallGlobalFunction("answer").Should().Be("2");
        scripts.CallGlobalFunction("answer").Should().Be("2", "a coroutine that ended serves again");
    }

    [Test]
    public void A_script_reaches_neither_the_files_nor_the_system()
    {
        var scripts = Scripts();
        scripts.RunString("function reach() return io ~= nil or dofile ~= nil or os ~= nil or load ~= nil end").Should().Be(1);
        scripts.CallGlobalFunction("reach").Should().Be("0");
    }
}
