using FluentAssertions;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Game;
using Navislamia.Game.Services.Chat;

namespace Tests.Game;

/// <summary>StructPlayer::ProcGlobalChatProcess, checked against the Epic 7 server (0x1400cd9b0).</summary>
[TestFixture]
public class GlobalChatRulesTests
{
    private static readonly DateTime Noon = new(2026, 5, 4, 12, 0, 0);
    private static readonly ChatSpeaker Speaker = new(50, 3000, 600, 3000, 600);

    private static GlobalChatVerdict Say(GlobalChatHistory history, uint now, string text = "hello",
        ChatType type = ChatType.Global, ChatSpeaker? speaker = null, int minLevel = 0, DateTime? clock = null) =>
        GlobalChatRules.Judge(history, (byte)type, text, speaker ?? Speaker, minLevel, true, now, clock ?? Noon);

    [Test]
    public void One_line_every_three_seconds()
    {
        var history = new GlobalChatHistory();
        Say(history, 1000).Should().Be(new GlobalChatVerdict(true));
        Say(history, 1299, type: ChatType.Yell).Should().Be(new GlobalChatVerdict(false, ChatResult.CoolTime));
        Say(history, 1300).Allowed.Should().BeTrue();
    }

    [Test]
    public void The_penalty_grows_twice_as_fast_for_the_same_words_and_is_paid()
    {
        var history = new GlobalChatHistory();
        Say(history, 1000, "a");
        history.Penalty.Should().Be(2);
        Say(history, 1300, "a");
        history.Penalty.Should().Be(6, "the same words count double");

        // (6 - 4)² / 3 = 1.33 % of the maxima.
        Say(history, 1600, "b", ChatType.Yell).Should()
            .Be(new GlobalChatVerdict(true, ChatResult.DecreaseHpMp, 1, 40, 8));
        history.Penalty.Should().Be(7, "a shout counts for one");

        Say(history, 1900, "c", speaker: Speaker with { Mp = 10 }).Should()
            .Be(new GlobalChatVerdict(false, ChatResult.NeedMoreHpMp, 3));
        history.Penalty.Should().Be(7, "a refused line costs nothing");
    }

    [Test]
    public void It_is_forgotten_a_point_every_thirty_seconds()
    {
        var history = new GlobalChatHistory();
        Say(history, 1000, "a");
        Say(history, 1300, "b");
        Say(history, 1600, "c");
        history.Penalty.Should().Be(6);
        Say(history, 1600 + 3000, "d").Result.Should().Be(ChatResult.DecreaseHpMp);
        history.Penalty.Should().Be(8);
        Say(history, 4600 + 3000 * 4 + 1, "e").Result.Should().BeNull("four points went away");
        history.Penalty.Should().Be(6);
    }

    [Test]
    public void The_advertisements_of_the_day_come_back_at_six()
    {
        var history = new GlobalChatHistory();
        for (var i = 0u; i < 6; i++)
        {
            Say(history, 1000 + i * 300, type: ChatType.Advertisement).Allowed.Should().BeTrue();
        }

        Say(history, 9000, type: ChatType.Advertisement).Should().Be(new GlobalChatVerdict(false, ChatResult.CoolTime));
        Say(history, 9000, type: ChatType.Advertisement, clock: Noon.Date.AddDays(1).AddHours(5.9)).Allowed.Should().BeFalse();
        Say(history, 9000, type: ChatType.Advertisement, clock: Noon.Date.AddDays(1).AddHours(6.1)).Allowed.Should().BeTrue();
        history.Penalty.Should().Be(0, "they cost no penalty");
    }

    [Test]
    public void A_server_may_ask_for_a_level() =>
        Say(new GlobalChatHistory(), 1000, minLevel: 60).Should()
            .Be(new GlobalChatVerdict(false, ChatResult.LevelRestrict, 60));

    [Test]
    public void The_answer_is_seventeen_bytes()
    {
        var frame = GameChatPackets.BuildChatResult(4, 33, 2);
        frame.Should().Equal(17, 0, 0, 0, 24, 0, 41, 4, 33, 2, 0, 0, 0, 0, 0, 0, 0);
    }

    [Test]
    public void The_bytes_of_the_client_go_through_whole()
    {
        var said = GameChatPackets.Text.GetString([0xE9, 0x20, 0xC0]);
        GameChatPackets.BuildChatLocal(1, 0, said)[13..16].Should().Equal(0xE9, 0x20, 0xC0);
        GameChatPackets.BuildChat("Ana", 4, said)[31..34].Should().Equal(0xE9, 0x20, 0xC0);

        var longest = GameChatPackets.BuildChatLocal(1, 0, new string('a', 255));
        longest[11].Should().Be(255);
        longest.Length.Should().Be(13 + 255);
    }
}
