using FluentAssertions;
using Navislamia.Game.Services;
using NUnit.Framework;

namespace Tests.Game;

[TestFixture]
public class CombatRangeTests
{
    [Test]
    public void a_small_monster_reaches_about_two_player_body_radii()
    {
        // attack_range 0.6, size 1, scale 1: weapon 0.072 + (12 + 12)/2 = ~12.07.
        // 0.6 m x 12 = 7.2 units of weapon + (12 + 12) / 2 of bodies.
        CombatRange.MeleeReach(0.6f, 1f, 1f).Should().BeApproximately(19.2f, 0.1f);
    }

    [Test]
    public void a_bigger_monster_reaches_farther()
    {
        // size 6, scale 2: unit size 6*12*2 = 144, reach ~ 0.072 + (144 + 12)/2 = ~78.
        CombatRange.MeleeReach(0.6f, 6f, 2f).Should().BeApproximately(85.2f, 0.2f);
    }

    [Test]
    public void a_sizeless_monster_never_resolves_below_the_player_body()
    {
        CombatRange.MeleeReach(0f, 0f, 0f).Should().Be(CombatRange.PlayerUnitSize);
    }
}
