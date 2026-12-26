using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using FakeItEasy;
using FluentAssertions;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services;
using Navislamia.Game.Services.Jobs;
using Navislamia.Game.Services.Rates;

namespace Tests.Game;

/// <summary>What a client may send while its skills are being taken back or its job changed.</summary>
public partial class JobResetTests
{
    private static SkillService Learning(Harness h)
    {
        var rates = A.Fake<IRateService>();
        A.CallTo(() => rates.SkillJpCost).Returns(1f);
        A.CallTo(() => h.Characters.SaveLearnedSkillAsync(A<string>._, A<int>._, A<byte>._, A<long>._)).Returns(true);
        return new SkillService(Catalog(), h.Characters, h.Stats, rates);
    }

    [Test]
    public async Task A_skill_learned_during_a_reset_starts_from_the_reset_skills()
    {
        var h = new Harness();
        h.Info.CharacterJp = 3_000;
        var saving = new TaskCompletionSource<SkillResetCommit>(TaskCreationOptions.RunContinuationsAsynchronously);
        A.CallTo(() => h.Characters.ApplySkillResetAsync("Ana", A<SkillResetWrite>._)).Returns(saving.Task);
        var learning = Learning(h);

        var reset = h.Service.SelectAsync(h.Client, DevaJobNpc, SkillResetRules.JpReset, "jp_skill_reset_check(npc_id)");
        // The next level of a skill whose first two are being paid back.
        var learn = learning.LearnAsync(h.Client, new GameActionPackets.LearnSkillRequest(7, MasterSkill, 3));
        await Task.Delay(50);
        learn.IsCompleted.Should().BeFalse("it waits for the reset");
        h.Info.CharacterJp.Should().Be(1_000, "the JP come back once the reset is saved");
        saving.SetResult(new SkillResetCommit(true));
        await reset;
        await learn;

        h.Info.LearnedSkills.Should().NotContainKey(MasterSkill, "level 3 does not follow level 0");
        A.CallTo(() => h.Characters.SaveLearnedSkillAsync(A<string>._, MasterSkill, A<byte>._, A<long>._))
            .MustNotHaveHappened();
    }

    [Test]
    public async Task A_reset_the_database_refuses_gives_the_price_back_and_nothing_else()
    {
        var h = new Harness();
        h.Info.CharacterJp = 3_000;
        A.CallTo(() => h.Characters.ApplySkillResetAsync("Ana", A<SkillResetWrite>._)).Throws(new InvalidOperationException("base"));

        await h.Service.SelectAsync(h.Client, DevaJobNpc, SkillResetRules.GoldReset, "gold_skill_reset_check(npc_id)");
        h.Info.CharacterGold.Should().Be(6_000_000);
        h.Info.CharacterJp.Should().Be(3_000);
        await h.Service.SelectAsync(h.Client, DevaJobNpc, SkillResetRules.JpReset, "jp_skill_reset_check(npc_id)");
        h.Info.CharacterJp.Should().Be(3_000);
        h.Info.LearnedSkills.Should().HaveCount(3);
        h.Info.CharacterJobLevel.Should().Be(5);
        h.Info.JobChangeInProgress.Should().Be(0);
        h.Info.SkillLearnLock.CurrentCount.Should().Be(1);
    }

    [Test]
    public async Task The_exit_save_waits_for_a_reset_and_none_starts_after_it()
    {
        var h = new Harness();
        var saving = new TaskCompletionSource<SkillResetCommit>(TaskCreationOptions.RunContinuationsAsynchronously);
        A.CallTo(() => h.Characters.ApplySkillResetAsync("Ana", A<SkillResetWrite>._)).Returns(saving.Task);

        var reset = h.Service.SelectAsync(h.Client, DevaJobNpc, SkillResetRules.SetRace, "NPC_JobChange_set_race(5)");
        var leaving = h.Info.LeaveAsync();
        leaving.IsCompleted.Should().BeFalse("the job level saved must be the one of the new job");
        saving.SetResult(new SkillResetCommit(true));
        await reset;
        await leaving;
        h.Info.CharacterRace.Should().Be(5);

        (await h.Service.SelectAsync(h.Client, DevaJobNpc, SkillResetRules.SetRace, "NPC_JobChange_set_race(4)"))
            .Page.Should().BeNull();
        h.Info.CharacterRace.Should().Be(5);
    }
}
