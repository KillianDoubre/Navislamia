using System;
using System.Linq;
using System.Threading.Tasks;
using FakeItEasy;
using FluentAssertions;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Creatures;

namespace Tests.Game;

/// <summary>A summon's skills when the database fails or two requests cross.</summary>
public partial class SummonSkillTests
{
    private static GameActionPackets.LearnSkillRequest Learn(byte level) => new(0x50000001, Bite, level);

    [Test]
    public async Task A_skill_the_database_refuses_costs_no_jp()
    {
        var h = new Harness(jp: 10);
        A.CallTo(() => h.Characters.SaveSummonSkillAsync(A<string>._, A<long>._, A<int>._, A<byte>._, A<int>._)).Returns(false);
        (await h.Service.TryLearnSkillAsync(h.Client, Learn(1))).Should().BeTrue();
        h.Result().Should().Be(((ushort)402, (ushort)ResultCode.DBError));

        A.CallTo(() => h.Characters.SaveSummonSkillAsync(A<string>._, A<long>._, A<int>._, A<byte>._, A<int>._))
            .Throws(new InvalidOperationException("base"));
        h.Sent.Clear();
        (await h.Service.TryLearnSkillAsync(h.Client, Learn(1))).Should().BeTrue();
        h.Result().Should().Be(((ushort)402, (ushort)ResultCode.DBError));

        h.Card.Jp.Should().Be(10);
        h.Card.Skills.Should().BeEmpty();
        h.Info.SkillLearnLock.CurrentCount.Should().Be(1);
    }

    [Test]
    public async Task A_skill_learned_during_a_reset_starts_from_nothing()
    {
        var h = new Harness(jp: 10);
        h.Card.Skills[Bite] = 1;
        var saving = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        A.CallTo(() => h.Characters.ResetSummonSkillsAsync("Ana", 9, A<int>._)).Returns(saving.Task);

        var reset = h.Service.ResetSummonSkillsAsync(h.Client, h.Card);
        var learn = h.Service.TryLearnSkillAsync(h.Client, Learn(2));
        await Task.Delay(50);
        learn.IsCompleted.Should().BeFalse();
        saving.SetResult(true);
        (await reset).Status.Should().Be(SummonSkillResetStatus.Reset);
        await learn;

        h.Card.Skills.Should().BeEmpty("level 2 does not follow level 0, and its first level was paid back");
        A.CallTo(() => h.Characters.SaveSummonSkillAsync(A<string>._, A<long>._, A<int>._, A<byte>._, A<int>._))
            .MustNotHaveHappened();
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task A_reset_the_database_refuses_keeps_the_skills(bool throws)
    {
        var h = new Harness(jp: 3);
        var call = A.CallTo(() => h.Characters.ResetSummonSkillsAsync("Ana", 9, A<int>._));
        if (throws) call.Throws(new InvalidOperationException("base")); else call.Returns(false);
        (await h.Service.ResetSummonSkillsAsync(h.Client, h.Card)).Status.Should().Be(SummonSkillResetStatus.AlreadyEmpty);

        h.Card.Skills[Bite] = 1;
        (await h.Service.ResetSummonSkillsAsync(h.Client, h.Card)).Status.Should().Be(SummonSkillResetStatus.NotSaved);
        h.Card.Skills.Should().ContainKey(Bite);
        h.Card.Jp.Should().Be(3);
        h.Info.SkillLearnLock.CurrentCount.Should().Be(1);
    }

    [Test]
    public async Task What_is_not_a_creature_is_neither_raised_nor_evolved_nor_reset()
    {
        var h = new Harness();
        var empty = new CreatureCard { ItemId = 61, Code = 540014, Amount = 1 };
        h.Service.RaiseSummonLevel(h.Client, null, 5).Status.Should().Be(SummonLevelStatus.Unavailable);
        h.Service.RaiseSummonLevel(h.Client, empty, 5).Status.Should().Be(SummonLevelStatus.Unavailable);
        h.Service.EvolveSummon(h.Client, empty).Status.Should().Be(SummonEvolveStatus.Unavailable);
        (await h.Service.ResetSummonSkillsAsync(h.Client, empty)).Status.Should().Be(SummonSkillResetStatus.Unavailable);

        h.Service.RaiseSummonLevel(h.Client, h.Card, 10).Status.Should().Be(SummonLevelStatus.AlreadyAtOrAbove);
        h.Service.RaiseSummonLevel(h.Client, h.Card, 61).Status.Should().Be(SummonLevelStatus.ExceedsFormMax);
        h.Service.RaiseSummonLevel(h.Client, h.Card, 20).Status.Should().Be(SummonLevelStatus.NoExpCurve, "this catalogue has no curve");
        h.Service.EvolveSummon(h.Client, h.Card).Status.Should().Be(SummonEvolveStatus.FinalForm);
        h.Card.Level.Should().Be(10);
        h.Sent.Should().BeEmpty();
    }
}
