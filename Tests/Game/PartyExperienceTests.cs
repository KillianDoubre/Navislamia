using System;
using System.Collections.Generic;
using FluentAssertions;
using Navislamia.Game.DataAccess.Entities.Arcadia;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.Services;
using NUnit.Framework;

namespace Tests.Game;

[TestFixture]
public class PartyExperienceTests
{
    [Test]
    public void A_member_alone_near_the_corpse_takes_the_whole_amount()
    {
        PartyExperience.Of(1000, 100, new[] { 20 }, 8).For(0, 20, 1, new Random(1)).Should().Be((1000L, 100L));
    }

    [Test]
    public void The_amount_grows_with_the_members_and_is_split_by_level()
    {
        // 1000 x (1 + 2 x 2 x 2 %) = 1080, 30/40 and 10/40; the gap of 20 costs the low member int(1.5) x 10 %.
        var party = PartyExperience.Of(1000, 0, new[] { 30, 10 }, 20);
        party.Weight(0).Should().BeApproximately(0.75, 1e-9);
        party.Weight(1).Should().BeApproximately(0.225, 1e-9);
        party.For(0, 30, 1, new Random(1)).Exp.Should().Be(810);
        party.For(1, 30, 1, new Random(1)).Exp.Should().Be(243);
    }

    [TestCase(0, 2, 2, 1.0)]
    [TestCase(6, 2, 2, 1.0)]
    [TestCase(7, 2, 2, 1.0)]     // online + 5: 1 - 0^1.1 x 0.02
    [TestCase(17, 2, 2, 0.7482)] // 1 - 10^1.1 x 0.02
    [TestCase(41, 2, 2, 0.0325, TestName = "The last gap that still gives something")]
    [TestCase(42, 2, 2, 0.0)]
    [TestCase(47, 1, 8, 0.0, TestName = "Few members near a large party never give a negative amount")]
    [TestCase(17, 2, 13, 1.0, TestName = "Members far from the corpse still widen the gap allowed")]
    public void The_level_gap_of_the_party_lowers_the_amount(int gap, int near, int online, double expected)
    {
        PartyExperience.GapFactor(gap, near, online).Should().BeApproximately(expected, 0.001);
    }

    [Test]
    public void A_party_too_far_apart_keeps_one_point_of_experience_and_no_jp()
    {
        var party = PartyExperience.Of(100_000, 5_000, new[] { 150, 20 }, 2);
        party.For(0, 150, 3, new Random(1)).Should().Be((3L, 0L));
        party.For(1, 150, 3, new Random(1)).Should().Be((3L, 0L));
    }

    [Test]
    public void A_small_share_of_jp_is_rounded_at_random_instead_of_lost()
    {
        var party = PartyExperience.Of(0, 3, new[] { 10, 10, 10, 10 }, 4);
        var random = new Random(7);
        var total = 0L;
        for (var i = 0; i < 4_000; i++) total += party.For(0, 10, 1, random).Jp;
        total.Should().BeInRange(2_800, 3_200, "3 JP x 1.32 is 3, three quarters of a point each");
    }

    [Test]
    public void Needed_items_are_those_of_the_collection_quests_still_in_progress()
    {
        var resources = new Dictionary<int, QuestResourceEntity>
        {
            [1] = new() { Id = 1, Type = 103, Value1 = 11, Value2 = 5, Value11 = 16, Value12 = 1 },
            [2] = new() { Id = 2, Type = 106, Value1 = 21, Value2 = 5, Value7 = 1003 },
            [3] = new() { Id = 3, Type = 102, Value1 = 31, Value2 = 5 },
            [4] = new() { Id = 4, Type = 107, Value1 = 41, Value2 = 5 }
        };
        QuestRules.NeededItems(new[]
        {
            new CharacterQuestEntity { Code = 1, Progress = QuestRules.InProgress },
            new CharacterQuestEntity { Code = 2, Progress = QuestRules.InProgress },
            new CharacterQuestEntity { Code = 3, Progress = QuestRules.InProgress },
            new CharacterQuestEntity { Code = 4, Progress = QuestRules.Finishable }
        }, resources).Should().BeEquivalentTo(new[] { 11, 16, 21 });
    }
}
