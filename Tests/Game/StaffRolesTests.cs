using System.Linq;
using FluentAssertions;
using Navislamia.Game.Services.GmCommands;
using NUnit.Framework;

namespace Tests.Game;

/// <summary>The staff tiers on the official permission scale (GameRule.h, GameMessage.cpp SCheatCommand::CanRun).</summary>
[TestFixture]
public class StaffRolesTests
{
    [TestCase(0, StaffRole.Player)]
    [TestCase(49, StaffRole.Player)]
    [TestCase(50, StaffRole.Moderator)]
    [TestCase(79, StaffRole.Moderator)]
    [TestCase(80, StaffRole.GameMaster)]
    [TestCase(99, StaffRole.GameMaster)]
    [TestCase(100, StaffRole.Admin)]
    public void A_permission_falls_in_its_tier(int permission, StaffRole role) =>
        StaffRoles.Of(permission).Should().Be(role);

    [TestCase(101)]
    [TestCase(999)]
    [TestCase(-1)]
    public void Out_of_range_is_a_player(int permission) => StaffRoles.Of(permission).Should().Be(StaffRole.Player);

    [Test]
    public void Ranks_compare_by_tier()
    {
        StaffRoles.CanTarget(100, 80).Should().BeTrue();
        StaffRoles.CanTarget(80, 0).Should().BeTrue();
        StaffRoles.CanTarget(80, 80).Should().BeFalse("an equal rank is protected too");
        StaffRoles.CanTarget(50, 100).Should().BeFalse();
        StaffRoles.CanTarget(60, 50).Should().BeFalse("60 is still a moderator");
        StaffRoles.CanTarget(100, 100).Should().BeFalse();
        StaffRoles.CanTarget(999, 0).Should().BeFalse("an invalid permission is a player");
    }

    [TestCase("player", StaffRole.Player)]
    [TestCase("MOD", StaffRole.Moderator)]
    [TestCase("gm", StaffRole.GameMaster)]
    [TestCase("admin", StaffRole.Admin)]
    public void A_role_name_parses(string name, StaffRole role)
    {
        StaffRoles.TryParse(name, out var parsed).Should().BeTrue();
        parsed.Should().Be(role);
    }

    [Test]
    public void An_unknown_role_name_does_not_parse() => StaffRoles.TryParse("owner", out _).Should().BeFalse();

    [Test]
    public void Every_privileged_command_sits_at_its_role()
    {
        string[] Names(StaffRole role) => GmCommandCatalog.All.Where(d => d.MinRole == role).Select(d => d.Name).ToArray();

        Names(StaffRole.Moderator).Should().BeEquivalentTo("notice", "kick", "block_chat", "check_auto_user");
        Names(StaffRole.GameMaster).Should().BeEquivalentTo("warp", "force_warp", "home", "invisible", "rebirth",
            "revive", "petrevive", "resetcd", "heal", "buff", "speed", "immortal", "target", "die", "save", "pk", "doit",
            "set_auto_user");
        Names(StaffRole.Admin).Should().BeEquivalentTo("item", "skillcard", "gold", "chaos", "exp", "jp", "level", "lv", "joblevel",
            "job", "race", "learn", "maxskills", "resetskills", "petlevel", "petevolve", "petresetskills", "tame", "rate",
            "gametime", "backup", "addcash", "setrole", "granttitle", "revoketitle", "event_state", "world_state",
            "event_drop", "event_supply", "dungeon_rate");
    }

    [Test]
    public void Help_lists_what_the_tier_reaches()
    {
        var moderator = GmCommandCatalog.AvailableTo(StaffRoles.Moderator).Select(d => d.Name).ToArray();
        moderator.Should().Contain("kick").And.Contain("help").And.NotContain("warp").And.NotContain("item");
        GmCommandCatalog.AvailableTo(StaffRoles.GameMaster).Select(d => d.Name).Should().Contain("warp")
            .And.NotContain("item");
        GmCommandCatalog.AvailableTo(999).Should().OnlyContain(d => d.MinRole == StaffRole.Player);
    }

    [Test]
    public void The_console_reads_set_role()
    {
        StaffRoles.TryReadSetRole(new[] { "--set-role", "Killian", "admin" }, out var name, out var role).Should().BeTrue();
        name.Should().Be("Killian");
        role.Should().Be(StaffRole.Admin);
    }

    [TestCase("--set-role", "Killian")]
    [TestCase("--set-role", "Killian", "owner")]
    [TestCase("--set-role", "", "gm")]
    [TestCase("--other", "Killian", "gm")]
    public void The_console_refuses_a_malformed_set_role(params string[] args) =>
        StaffRoles.TryReadSetRole(args, out _, out _).Should().BeFalse();

    [Test]
    public void Only_set_role_is_a_console_command()
    {
        StaffRoles.IsSetRole(new[] { "--set-role" }).Should().BeTrue();
        StaffRoles.IsSetRole(new[] { "--environment", "Dev" }).Should().BeFalse();
        StaffRoles.IsSetRole(System.Array.Empty<string>()).Should().BeFalse();
    }
}
