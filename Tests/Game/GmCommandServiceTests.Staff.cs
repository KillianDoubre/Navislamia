using System.Collections.Generic;
using FakeItEasy;
using FluentAssertions;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Services.GmCommands;

namespace Tests.Game;

/// <summary>A staff command never acts on a player of the caller's tier or above.</summary>
public partial class GmCommandServiceTests
{
    private static GameClient Peer(string name, int permission) => PeerWithConnection(name, permission).Client;

    private static (GameClient Client, StorageTestHarness.FrameConnection Connection) PeerWithConnection(string name,
        int permission)
    {
        var (peer, connection) = NewClient(permission);
        var info = StorageTestHarness.Session(peer);
        info.CharacterName = name;
        info.CharacterHandle = CharacterHandle + 1;
        return (peer, connection);
    }

    [Test]
    public async Task A_moderator_cannot_kick_a_game_master()
    {
        var (moderator, connection) = NewClient(StaffRoles.Moderator);
        await _service.HandleAsync(moderator, "/kick Boss", new[] { Peer("Boss", StaffRoles.GameMaster) });
        Replies(connection).Single().Text.Should().Be("Player not found.");
    }

    [Test]
    public async Task A_game_master_kicks_a_moderator()
    {
        var (gm, connection) = NewClient(StaffRoles.GameMaster);
        await _service.HandleAsync(gm, "/kick Helper", new[] { Peer("Helper", StaffRoles.Moderator) });
        Replies(connection).Should().BeEmpty();
    }

    [Test]
    public async Task An_equal_rank_is_protected_as_if_absent()
    {
        var (moderator, connection) = NewClient(60);
        await _service.HandleAsync(moderator, "/block_chat Other 10", new[] { Peer("Other", StaffRoles.Moderator) });
        await _service.HandleAsync(moderator, "/check_auto_user Other", new[] { Peer("Other", StaffRoles.Moderator) });
        Replies(connection).Select(r => r.Text).Should().Equal("Player not found.", "Player not found.");
        A.CallTo(() => _characters.SaveChatBlockTimeAsync(A<string>._, A<int>._)).MustNotHaveHappened();
    }

    [Test]
    public async Task Force_warp_never_moves_to_or_moves_a_higher_rank()
    {
        var (gm, connection) = NewClient(StaffRoles.GameMaster);
        var admin = Peer("Admin", StaffRoles.Admin);
        await _service.HandleAsync(gm, "/force_warp Admin", new[] { admin });
        await _service.HandleAsync(gm, "/force_warp 300 400 Admin", new[] { admin });
        Fake.GetCalls(_warp).Should().BeEmpty();
        Replies(connection).Select(r => r.Text).Should().Equal("Player not found.", "Player not found.");
    }

    [Test]
    public async Task A_command_may_name_its_own_caller()
    {
        var (gm, connection) = NewClient(StaffRoles.GameMaster);
        await _service.HandleAsync(gm, "/force_warp 300 400 Tester", Array.Empty<GameClient>());
        A.CallTo(() => _warp.Warp(gm, 300, 400)).MustHaveHappenedOnceExactly();
        Replies(connection).Should().BeEmpty();
    }

    [Test]
    public async Task Setrole_grants_an_online_player_and_tells_them()
    {
        var (admin, connection) = NewClient(StaffRoles.Admin);
        var (helper, helperConnection) = PeerWithConnection("Helper", 0);
        A.CallTo(() => _characters.SavePermissionAsync("Helper", StaffRoles.Moderator)).Returns(true);

        await _service.HandleAsync(admin, "/setrole helper mod", new[] { helper });

        StorageTestHarness.Session(helper).CharacterPermission.Should().Be(StaffRoles.Moderator);
        Replies(connection).Single().Text.Should().Be("Helper is now MOD.");
        Replies(helperConnection).Single().Text.Should().Be("Your role is now MOD.");
        helperConnection.Sent.Should().Contain(p => Id(p) == 507, "the permission property")
            .And.Contain(p => Id(p) == 500, "the status");
    }

    [TestCase("player")]
    [TestCase("mod")]
    public async Task A_lost_role_takes_its_powers_with_it(string role)
    {
        var (admin, _) = NewClient(StaffRoles.Admin);
        var (helper, helperConnection) = PeerWithConnection("Helper", StaffRoles.GameMaster);
        A.CallTo(() => _characters.SavePermissionAsync("Helper", A<int>._)).Returns(true);
        A.CallTo(() => _stats.Compute(A<ConnectionInfo>._)).Returns(new Navislamia.Game.Services.Stats.CharacterStatResult(
            new Navislamia.Game.Services.Stats.StatBlock(), new Navislamia.Game.Services.Stats.StatBlock()));
        foreach (var command in new[] { "/immortal on", "/speed 1785", "/invisible 1" })
            await _service.HandleAsync(helper, command, new[] { helper });
        var info = StorageTestHarness.Session(helper);
        (info.IsImmortal, info.MoveSpeedOverride, info.IsInvisible).Should().Be((true, 1785, true));
        helperConnection.Sent.Clear();

        await _service.HandleAsync(admin, $"/setrole Helper {role}", new[] { helper });

        (info.IsImmortal, info.MoveSpeedOverride, info.IsInvisible).Should().Be((false, null, false));
        helperConnection.Sent.Should().Contain(p => Id(p) == 1000, "the stats, with the ordinary speed")
            .And.Contain(p => Id(p) == 500, "the status, visible again");
    }

    [Test]
    public async Task A_role_taken_from_the_console_ends_at_once()
    {
        var (admin, connection) = NewClient(StaffRoles.Admin);
        var (player, playerConnection) = PeerWithConnection("Helper", 0);
        var stored = StaffRoles.Admin;
        A.CallTo(() => _characters.GetPermissionsAsync(A<IReadOnlyCollection<string>>.That.Matches(names => names.Single() == "Tester")))
            .ReturnsLazily(() => new Dictionary<string, int> { ["Tester"] = stored });
        A.CallTo(() => _characters.RefreshPermissionAsync("Tester", A<Action<int>>._))
            .Invokes((string _, Action<int> apply) => apply(stored));
        await _service.HandleAsync(admin, "/immortal on", new[] { admin });
        connection.Sent.Clear();

        await _service.RefreshRolesAsync(new[] { admin, player });
        connection.Sent.Should().BeEmpty("the role is the same");
        A.CallTo(() => _characters.RefreshPermissionAsync(A<string>._, A<Action<int>>._)).MustNotHaveHappened();
        stored = 0;
        await _service.RefreshRolesAsync(new[] { admin, player });
        await _service.RefreshRolesAsync(new[] { admin, player });

        var info = StorageTestHarness.Session(admin);
        (info.CharacterPermission, info.IsImmortal).Should().Be((0, false));
        Replies(connection).Select(r => r.Text).Should().Equal("Your role is now player.");
        playerConnection.Sent.Should().BeEmpty();
        A.CallTo(() => _characters.RefreshPermissionAsync("Helper", A<Action<int>>._)).MustNotHaveHappened();
    }

    [Test]
    public async Task A_role_read_for_a_character_that_left_is_not_applied()
    {
        var (admin, _) = NewClient(StaffRoles.Admin);
        var info = StorageTestHarness.Session(admin);
        A.CallTo(() => _characters.GetPermissionsAsync(A<IReadOnlyCollection<string>>._))
            .Returns(new Dictionary<string, int> { ["Tester"] = 0 });
        A.CallTo(() => _characters.RefreshPermissionAsync("Tester", A<Action<int>>._)).Invokes((string _, Action<int> apply) =>
        {
            info.CharacterHandle++;
            apply(0);
        });

        await _service.RefreshRolesAsync(new[] { admin });

        info.CharacterPermission.Should().Be(StaffRoles.Admin);
    }

    [Test]
    public async Task Setrole_writes_an_offline_character()
    {
        var (admin, connection) = NewClient(StaffRoles.Admin);
        A.CallTo(() => _characters.GetPermissionAsync("Ghost")).Returns(0);
        A.CallTo(() => _characters.SavePermissionAsync("Ghost", StaffRoles.GameMaster)).Returns(true);

        await _service.HandleAsync(admin, "/setrole Ghost gm", Array.Empty<GameClient>());

        A.CallTo(() => _characters.SavePermissionAsync("Ghost", StaffRoles.GameMaster)).MustHaveHappenedOnceExactly();
        Replies(connection).Single().Text.Should().Be("Ghost is now GM.");
    }

    [TestCase("/setrole Ghost gm", null, "Player not found.")]
    [TestCase("/setrole Ghost gm", 100, "Player not found.")]
    [TestCase("/setrole Tester gm", 100, "You cannot change your own role.")]
    [TestCase("/setrole Ghost admin", 0, "The ADMIN role is granted from the server console only.")]
    [TestCase("/setrole Ghost owner", 0, "Usage: /setrole <name> <player|mod|gm|admin>")]
    [TestCase("/setrole Ghost", 0, "Usage: /setrole <name> <player|mod|gm|admin>")]
    public async Task Setrole_refuses(string command, int? stored, string answer)
    {
        var (admin, connection) = NewClient(StaffRoles.Admin);
        A.CallTo(() => _characters.GetPermissionAsync("Ghost")).Returns(stored);

        await _service.HandleAsync(admin, command, Array.Empty<GameClient>());

        Replies(connection).Single().Text.Should().Be(answer);
        A.CallTo(() => _characters.SavePermissionAsync(A<string>._, A<int>._)).MustNotHaveHappened();
    }

    [Test]
    public async Task Setrole_cannot_touch_an_online_admin()
    {
        var (admin, connection) = NewClient(StaffRoles.Admin);
        await _service.HandleAsync(admin, "/setrole Other player", new[] { Peer("Other", StaffRoles.Admin) });
        Replies(connection).Single().Text.Should().Be("Player not found.");
        A.CallTo(() => _characters.SavePermissionAsync(A<string>._, A<int>._)).MustNotHaveHappened();
    }

    [Test]
    public async Task A_failed_save_leaves_the_session_alone()
    {
        var (admin, connection) = NewClient(StaffRoles.Admin);
        var helper = Peer("Helper", StaffRoles.Moderator);
        A.CallTo(() => _characters.SavePermissionAsync("Helper", 0)).Returns(false);

        await _service.HandleAsync(admin, "/setrole Helper player", new[] { helper });

        StorageTestHarness.Session(helper).CharacterPermission.Should().Be(StaffRoles.Moderator);
        Replies(connection).Single().Text.Should().Be("Role save failed.");
    }
}
