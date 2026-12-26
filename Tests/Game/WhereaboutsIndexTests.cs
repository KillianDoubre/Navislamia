using System;
using System.Linq;
using FluentAssertions;
using Navislamia.Game.Services;

namespace Tests.Game;

[TestFixture]
public class WhereaboutsIndexTests
{
    [Test]
    public void It_never_forgets_one_that_is_in_range_and_ignores_the_far_ones()
    {
        var random = new Random(7);
        var index = new WhereaboutsIndex(540);
        var known = Enumerable.Range(0, 400).ToDictionary(id => (long)id, _ => (X: 0f, Y: 0f));
        float Draw() => random.NextSingle() * 40000 - 20000;
        for (var round = 0; round < 5; round++)
        {
            foreach (var id in known.Keys.ToArray())
            {
                var (ax, ay) = (Draw(), Draw());
                var (bx, by) = (ax + random.NextSingle() * 2000 - 1000, ay + random.NextSingle() * 2000 - 1000);
                index.Set(id, Math.Min(ax, bx), Math.Min(ay, by), Math.Max(ax, bx), Math.Max(ay, by));
                var t = random.NextSingle();
                known[id] = (ax + (bx - ax) * t, ay + (by - ay) * t);
            }

            var (x, y) = (Draw(), Draw());
            foreach (var range in new[] { 0f, 540f, 6000f, 100000f })
            {
                var near = index.Near(x, y, range);
                near.Should().OnlyHaveUniqueItems();
                known
                    .Where(k => CombatRange.Distance(x, y, k.Value.X, k.Value.Y) <= range).Select(k => k.Key).Should().BeSubsetOf(near);
            }
        }

        index.Near(0, 0, 540).Count.Should().BeLessThan(100);
        foreach (var id in known.Keys) index.Remove(id);
        index.Count.Should().Be(0);
        index.Near(0, 0, 100000).Should().BeEmpty();
    }
}
