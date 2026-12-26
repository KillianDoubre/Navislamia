using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Navislamia.Game.Services;

namespace Tests.Game;

[TestFixture]
public class LearnedSkillsTests
{
    [Test]
    public async Task Skills_are_read_while_others_are_learned()
    {
        var skills = new LearnedSkills();
        var done = false;
        var reader = Task.Run(() =>
        {
            while (!Volatile.Read(ref done))
            {
                skills.Sum(s => s.Value).Should().BeGreaterThanOrEqualTo(0);
                skills.ToArray().Select(s => s.Key).Should().OnlyHaveUniqueItems();
            }
        });

        await Task.WhenAll(Enumerable.Range(0, 2).Select(t => Task.Run(() =>
        {
            for (var i = 0; i < 1000; i++) skills[t * 1000 + i] = 1;
        })));
        Volatile.Write(ref done, true);
        await reader;

        skills.Should().HaveCount(2000);
    }

    [Test]
    public void A_merge_raises_and_a_replacement_forgets()
    {
        var skills = new LearnedSkills { [1] = 1, [2] = 1 };

        skills.Merge(new Dictionary<int, byte> { [2] = 3, [4] = 1 });
        skills.Should().BeEquivalentTo(new Dictionary<int, byte> { [1] = 1, [2] = 3, [4] = 1 });

        skills.Replace(new Dictionary<int, byte> { [9] = 2 });
        skills.Keys.Should().Equal(9);
    }
}
