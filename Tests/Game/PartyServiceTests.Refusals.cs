using System.Linq;
using FakeItEasy;
using FluentAssertions;
using NUnit.Framework;

namespace Tests.Game;

/// <summary>What the chat commands of a party refuse: everything a client can write by hand.</summary>
public partial class PartyServiceTests
{
    [Test]
    public void A_name_too_long_banned_or_taken_founds_nothing()
    {
        var ana = Player(1, "Ana"); var bo = Player(2, "Bo");
        A.CallTo(() => _bannedWords.IsBannedWord("Rude")).Returns(true);

        _parties.TryHandleCommand(ana, "/pcreate");
        _parties.TryHandleCommand(ana, "/pcreate " + new string('a', 200));
        Lines(ana).Should().BeEmpty();
        _parties.TryHandleCommand(ana, "/pcreate Rude");
        Lines(ana).Should().Equal("INVALID_PARTY_NAME");
        Info(ana).PartyId.Should().BeNull();

        _parties.TryHandleCommand(ana, "/pcreate Wolves");
        _parties.TryHandleCommand(bo, "/pcreate wolves");
        Lines(bo).Should().Equal("ALREADY_EXIST");
        Clear(ana);
        _parties.TryHandleCommand(ana, "/pcreate Bears");
        Lines(ana).Should().Equal("ERROR_ALREADY_PARTY_MEMBER");
    }

    [Test]
    public void Nobody_joins_without_the_invitation()
    {
        var ana = Player(1, "Ana"); var bo = Player(2, "Bo"); var cy = Player(3, "Cy");
        _parties.TryHandleCommand(ana, "/pcreate Wolves");
        Join(ana, bo);
        Clear(ana, bo, cy);

        _parties.TryHandleCommand(cy, "/pjoin");
        Lines(cy).Should().BeEmpty();
        foreach (var (command, answer) in new[]
                 {
                     ("/pjoin 99 1", "ERROR_INVALID_PARTY"), ("/pjoin wolves 1", "ERROR_INVALID_PARTY"),
                     ("/pjoin 1", "HAS_NO_AUTHORITY"), ("/pjoin 1 -1", "HAS_NO_AUTHORITY"), ("/pjoin 1 x", "HAS_NO_AUTHORITY")
                 })
        {
            Clear(cy);
            _parties.TryHandleCommand(cy, command);
            Lines(cy).Should().Equal(new[] { answer }, "of {0}", command);
        }

        _parties.TryHandleCommand(bo, "/pjoin 1 1");
        Lines(bo).Should().Equal("ERROR_YOU_CAN_JOIN_ONLY_ONE_PARTY");
        Lines(ana).Should().BeEmpty("nothing changed for the party");
        Info(cy).PartyId.Should().BeNull();
    }

    [Test]
    public void Only_the_leader_commands_and_only_over_its_own_party()
    {
        var ana = Player(1, "Ana"); var bo = Player(2, "Bo"); var cy = Player(3, "Cy");
        _parties.TryHandleCommand(ana, "/pcreate Wolves");
        Join(ana, bo);
        _parties.TryHandleCommand(cy, "/pcreate Bears");
        Clear(ana, bo, cy);

        foreach (var command in new[] { "/pkick Ana", "/ppromote Bo", "/pdestroy", "/pshare linear", "/pinvite Cy" })
            _parties.TryHandleCommand(bo, command);
        // The leader neither kicks itself, a stranger, nor hands the party to one, nor invites the member of another party.
        foreach (var command in new[]
                 {
                     "/pkick", "/pkick Ana", "/pkick Cy", "/ppromote", "/ppromote Cy", "/ppromote Nobody", "/pshare",
                     "/pshare everything", "/pinvite", "/pinvite Nobody"
                 })
            _parties.TryHandleCommand(ana, command);

        new[] { ana, bo, cy }.SelectMany(Lines).Should().BeEmpty();
        _parties.TryHandleCommand(ana, "/pinvite Cy");
        Lines(ana).Should().Equal("ERROR_TARGET_ANOTHER");
        _parties.DungeonParty(ana)!.Leader.Should().Be(1);
        (Info(bo).PartyId, Info(cy).PartyId).Should().Be((1, 2));
    }

    [Test]
    public void A_line_of_the_party_reaches_its_members_alone()
    {
        var ana = Player(1, "Ana"); var bo = Player(2, "Bo"); var cy = Player(3, "Cy");
        _parties.TryHandleCommand(ana, "/pcreate Wolves");
        Join(ana, bo);
        Clear(ana, bo, cy);

        _parties.TrySendPartyLine(cy, "X|").Should().BeFalse();
        _parties.TrySendPartyLine(bo, "X|").Should().BeTrue();
        _parties.OnJobChanged(cy);
        _parties.OnNameChanged(cy);

        Lines(ana).Should().Equal("X|"); Lines(bo).Should().Equal("X|"); Lines(cy).Should().BeEmpty();
        Clear(ana, bo);
        Info(bo).CharacterJob = 210;
        _parties.OnJobChanged(bo);
        Lines(ana).Should().ContainSingle().Which.Should().StartWith("MINFO|2|Bo|").And.Contain("|210|");
    }
}
