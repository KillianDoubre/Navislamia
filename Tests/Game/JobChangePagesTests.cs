using System;
using System.Linq;
using System.Threading.Tasks;
using FakeItEasy;
using FluentAssertions;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Services.Jobs;
using Harness = Tests.Game.JobChangeTests.Harness;

namespace Tests.Game;

/// <summary>What the job NPCs say to those who are not where they should be yet, and the tutorial's own path.</summary>
[TestFixture]
public class JobChangePagesTests
{
    private const int JobNpc = 1004;

    private static async Task<JobChangeStep> Ask(Harness h, int npc, string function, string trigger = "") =>
        await h.Service.SelectAsync(h.Client, npc, function, trigger);

    private static void Quest(Harness h, int code, int progress) =>
        A.CallTo(() => h.Quests.GetQuestProgressAsync(h.Client, code)).Returns(progress);

    [Test]
    public async Task Hector_is_reached_from_the_master_npc()
    {
        var h = new Harness();
        (await Ask(h, JobChangeRules.MasterNpcId, JobChangeRules.GotoHector)).Should().Be(JobChangeStep.Nothing);
        A.CallTo(h.Warp).Where(call => call.Method.Name == "Warp"
                && (float)Convert.ToSingle(call.Arguments[1]) == JobChangeRules.HectorX
                && (float)Convert.ToSingle(call.Arguments[2]) == JobChangeRules.HectorY)
            .MustHaveHappenedOnceExactly();
    }

    [Test]
    public async Task The_master_npc_tells_each_one_where_they_stand()
    {
        var none = new Harness(level: 40, jobLevel: 30);
        var page = await Ask(none, JobChangeRules.MasterNpcId, JobChangeRules.MasterContact);
        page.Page.Text.Should().StartWith("@91002426", "a base job is told who comes here");
        page.WithQuests.Should().BeFalse();

        var second = new Harness(job: 210, level: 120, jobLevel: 40);
        second.Info.PreviousJobs = second.Info.PreviousJobs.Concat(new[] { (200, 10), (201, 45) }).ToArray();
        page = await Ask(second, JobChangeRules.MasterNpcId, JobChangeRules.MasterContact);
        page.Page.Text.Should().BeOneOf("@91002406", "@91002407");
        page.Page.Menu.Should().Contain(m => m.Trigger == JobChangeRules.GotoHector + "()");
        page.Page.Menu.Should().NotContain(m => m.Trigger.StartsWith(JobChangeRules.CheckCommon));

        var untried = new Harness(job: 210, level: 150, jobLevel: 50);
        untried.Info.PreviousJobs = untried.Info.PreviousJobs.Concat(new[] { (200, 10), (201, 45) }).ToArray();
        Quest(untried, JobChangeRules.MasterClassQuest, 1);
        page = await Ask(untried, JobChangeRules.MasterNpcId, JobChangeRules.MasterContact);
        page.Page.Text.Should().Be("@91002486");
        page.Page.Menu.Should().NotContain(m => m.Trigger.StartsWith(JobChangeRules.CheckCommon));

        var master = new Harness(job: 220, level: 150, jobLevel: 1);
        master.Info.PreviousJobs = master.Info.PreviousJobs.Concat(new[] { (200, 10), (201, 45), (210, 50) }).ToArray();
        page = await Ask(master, JobChangeRules.MasterNpcId, JobChangeRules.MasterContact);
        page.Page.Text.Should().Be("@91002408");
        page.Page.Menu.Should().Contain(m => m.Trigger == "tp_point_2()", "its talents");
    }

    [Test]
    public async Task A_job_npc_sends_a_second_job_to_hector_and_refuses_an_unready_first_one()
    {
        var second = new Harness(job: 210, level: 150, jobLevel: 50);
        second.Info.PreviousJobs = second.Info.PreviousJobs.Concat(new[] { (200, 10), (201, 45) }).ToArray();
        var page = await Ask(second, JobNpc, JobChangeRules.ChangeJob);
        page.Page.Text.Should().Be("@91002563");
        page.Page.Menu.Should().ContainSingle();

        var first = new Harness(job: 201, level: 49, jobLevel: 39);
        first.Info.PreviousJobs = first.Info.PreviousJobs.Append((200, 10)).ToArray();
        page = await Ask(first, JobNpc, JobChangeRules.ChangeJob);
        page.Page.Menu.Should().ContainSingle().Which.Trigger.Should().BeEmpty("nothing to choose yet");
    }

    [Test]
    public async Task The_tutorial_npc_words_every_step()
    {
        async Task<JobChangeStep> Contact(Harness h) => await Ask(h, JobChangeRules.TutorialNpcId, JobChangeRules.TutorialChangeJob);

        var early = new Harness(jobLevel: 5);
        Quest(early, JobChangeRules.TutorialQuest62, 0);
        var page = await Contact(early);
        page.Page.Text.Should().Be("@90301911");
        page.WithQuests.Should().BeFalse("its quests come at 10/10");

        var ready = new Harness();
        Quest(ready, JobChangeRules.TutorialQuest62, 0);
        page = await Contact(ready);
        page.Page.Text.Should().Be("@90301903");
        page.WithQuests.Should().BeTrue();

        early = new Harness(jobLevel: 5);
        Quest(early, JobChangeRules.TutorialQuest62, 1);
        (await Contact(early)).Page.Text.Should().Be("@90301902");

        ready = new Harness();
        Quest(ready, JobChangeRules.TutorialQuest62, 1);
        Quest(ready, JobChangeRules.TutorialQuest58, -1);
        (await Contact(ready)).Page.Text.Should().Be("@90301922");
        Quest(ready, JobChangeRules.TutorialQuest58, 255);
        (await Contact(ready)).Page.Text.Should().Be("@90301910");

        var changed = new Harness(job: 201);
        changed.Info.PreviousJobs = changed.Info.PreviousJobs.Append((200, 10)).ToArray();
        Quest(changed, JobChangeRules.TutorialQuest62, 255);
        Quest(changed, JobChangeRules.TutorialQuest63, 255);
        page = await Contact(changed);
        page.Page.Text.Should().Be("@90301910");
        page.Page.Menu.Should().ContainSingle("a character with a job has nothing more to choose here");
    }

    [Test]
    public async Task The_tutorial_leads_from_the_choice_to_the_job()
    {
        var h = new Harness();
        var menu = await Ask(h, JobChangeRules.TutorialNpcId, JobChangeRules.TutorialMenu);
        menu.Page.Text.Should().Be("@90301906");
        var choice = menu.Page.Menu.First(m => m.Trigger.StartsWith(JobChangeRules.TutorialCheck));

        var check = await Ask(h, JobChangeRules.TutorialNpcId, JobChangeRules.TutorialCheck, choice.Trigger);
        check.Page.Menu.Should().HaveCount(2).And.Contain(m => m.Trigger == JobChangeRules.TutorialMenu + "()");
        check.CommitJob.Should().Be(0, "asking is not changing");

        var done = await Ask(h, JobChangeRules.TutorialNpcId, JobChangeRules.Tutorial, check.Page.Menu[0].Trigger);
        done.CommitJob.Should().Be(201);
        done.Tutorial.Should().BeTrue();

        (await Ask(h, JobNpc, JobChangeRules.TutorialMenu)).Should().Be(JobChangeStep.Nothing, "only at the tutorial NPC");
        (await Ask(h, JobNpc, JobChangeRules.Tutorial, check.Page.Menu[0].Trigger)).Should().Be(JobChangeStep.Nothing);
    }

    [Test]
    public async Task A_change_that_is_not_saved_changes_nothing()
    {
        var h = new Harness();
        A.CallTo(() => h.Characters.ChangeJobAsync(A<string>._, A<int>._, A<System.Collections.Generic.IReadOnlyList<(int, int)>>._, A<int>._))
            .Returns(Task.FromResult<int?>(null));
        (await h.Service.CommitAsync(h.Client, JobNpc, 201, false)).Should().BeFalse();
        h.Info.CharacterJob.Should().Be(200);

        A.CallTo(() => h.Characters.ChangeJobAsync(A<string>._, A<int>._, A<System.Collections.Generic.IReadOnlyList<(int, int)>>._, A<int>._))
            .ThrowsAsync(new InvalidOperationException("down"));
        (await h.Service.CommitAsync(h.Client, JobNpc, 201, false)).Should().BeFalse();
        h.Info.CharacterJob.Should().Be(200);
        h.Info.PreviousJobs.Should().BeEmpty();
        h.Sent.Should().NotContain(p => BitConverter.ToUInt16(p, 4) == (ushort)GamePackets.TM_SC_STAT_INFO);
    }
}
