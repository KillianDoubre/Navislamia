using FluentAssertions;
using Navislamia.Game.Services;
using NUnit.Framework;

namespace Tests.Game;

/// <summary>The content the 7.3 client cannot play, read from its own tables (docs/plan-contenu-73.md, lot 2).</summary>
[TestFixture]
public class ClientLaterContentTests
{
    [Test]
    public void The_cubric_labyrinth_is_left_out_quests_npcs_and_instance()
    {
        ClientLaterContent.Quests.Should().BeEquivalentTo(new[] { 3600, 3601, 3602, 3603, 3604, 3605, 3606, 3607, 3608, 3609 });
        ClientLaterContent.Npcs.Should().BeEquivalentTo(new long[] { 11690, 11691, 11698, 11699, 11700 });
        ClientLaterContent.Instances.Should().Equal(30000);
    }
}
