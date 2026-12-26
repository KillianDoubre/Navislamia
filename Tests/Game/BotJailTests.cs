using FakeItEasy;
using FluentAssertions;
using Microsoft.Extensions.Options;
using Navislamia.Configuration.Options;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Services;
using Navislamia.Game.Services.AntiBot;
using Navislamia.Game.Services.GmCommands;
using Navislamia.Game.Services.Interfaces;
using Navislamia.Game.Services.ReturnPoints;

namespace Tests.Game;

/// <summary>The accounts flagged as bots and the Abyss they are sent to.</summary>
[TestFixture]
public class BotJailTests
{
    private sealed class Always : Random
    {
        public override int Next(int maxValue) => 0;
        public override int Next(int minValue, int maxValue) => minValue;
    }

    private readonly GameRuleOptions _rules = new();
    private ICharacterService _characters = null!;
    private ISkillCastService _casts = null!;
    private IWarpService _warp = null!;
    private PlayerRegistry _registry = null!;
    private BotJailService _jail = null!;

    [SetUp]
    public void SetUp()
    {
        _rules.UseAutoJail = true;
        _characters = A.Fake<ICharacterService>();
        A.CallTo(() => _characters.SetAutoUsedAsync(A<string>._, A<string>._, A<bool>._)).Returns(true);
        _casts = A.Fake<ISkillCastService>();
        _warp = A.Fake<IWarpService>();
        _registry = new PlayerRegistry();
        var players = A.Fake<IPlayerVisibilityService>();
        A.CallTo(() => players.Registry).Returns(_registry);
        var options = A.Fake<IOptionsMonitor<GameRuleOptions>>();
        A.CallTo(() => options.CurrentValue).Returns(_rules);
        _jail = new BotJailService(_characters, _casts, _warp, players, options, new Always());
    }

    private GameClient Enter(uint handle, bool flagged, int permission = 0)
    {
        var client = StorageTestHarness.NewGameClient(new StorageTestHarness.FrameConnection(Array.Empty<byte>()));
        var info = StorageTestHarness.Session(client);
        (info.CharacterHandle, info.CharacterName, info.AccountName) = (handle, "P" + handle, "account" + handle);
        (info.AutoUsed, info.CharacterPermission, info.CharacterHp) = (flagged, permission, 100);
        (info.X, info.Y) = (7405, 6340);
        _registry.Register(handle, client);
        return client;
    }

    [TestCase(186987f, 160009f, true)] [TestCase(177408f, 145152f, true)] [TestCase(177407f, 145152f, false)]
    [TestCase(193536f, 160009f, false)] [TestCase(7405f, 6340f, false)]
    public void The_abyss_is_one_map_tile(float x, float y, bool inside) => BotJailRules.IsInAbyss(x, y).Should().Be(inside);

    [TestCase(0, 15, false)] [TestCase(2, 27, false)] [TestCase(9, 69, false)] [TestCase(10, 75, true)] [TestCase(2, 33, true)]
    [TestCase(300, 27, true)] [TestCase(0, 14, true)]
    public void A_mix_the_client_cannot_send_is_forged(int count, int length, bool forged)
    {
        var frame = new byte[length];
        frame[13] = (byte)count;
        if (length > 14) frame[14] = (byte)(count >> 8);
        BotJailRules.IsForgedMix(frame).Should().Be(forged);
    }

    [Test]
    public void A_forged_request_flags_the_account_and_puts_the_state()
    {
        var client = Enter(1, false);
        _jail.Convict(client, "forged").Should().BeTrue();
        StorageTestHarness.Session(client).AutoUsed.Should().BeTrue();
        A.CallTo(() => _characters.SetAutoUsedAsync("account1", "P1", true)).MustHaveHappenedOnceExactly();
        A.CallTo(() => _casts.ApplyState(client, 5997, 12, 864_000_000u)).MustHaveHappenedOnceExactly();

        _rules.UseAutoJail = false;
        var other = Enter(2, false);
        _jail.Convict(other, "forged").Should().BeFalse();
        StorageTestHarness.Session(other).AutoUsed.Should().BeFalse();
    }

    [Test]
    public void Only_flagged_players_out_of_the_abyss_are_sent_there_and_their_return_point_with_them()
    {
        var (bot, player, staff, jailed, dead) =
            (Enter(1, true), Enter(2, false), Enter(3, true, StaffRoles.Moderator), Enter(4, true), Enter(5, true));
        StorageTestHarness.StandAt(jailed, 186987, 160009);
        StorageTestHarness.Session(dead).CharacterHp = 0;

        _jail.Tick();

        A.CallTo(() => _warp.Warp(bot, 186987f, 160009f, 0)).MustHaveHappenedOnceExactly();
        foreach (var other in new[] { player, staff, jailed, dead })
            A.CallTo(() => _warp.Warp(other, A<float>._, A<float>._, A<byte>._)).MustNotHaveHappened();
        var info = StorageTestHarness.Session(bot);
        (info.RespawnX, info.RespawnY).Should().Be((186987, 160009));
        A.CallTo(() => _characters.SaveReturnPointAsync("P1", new ReturnPoint(186987, 160009))).MustHaveHappenedOnceExactly();

        _rules.UseAutoJail = false;
        _jail.Tick();
        A.CallTo(() => _warp.Warp(bot, A<float>._, A<float>._, A<byte>._)).MustHaveHappenedOnceExactly();
    }

    [Test]
    public async Task The_staff_flags_and_clears_a_player_in_game_or_not()
    {
        var client = Enter(1, false);
        (await _jail.SetAsync("account1", "P1", true)).Should().BeTrue();
        A.CallTo(() => _casts.ApplyState(client, 5997, 11, 86_400_000u)).MustHaveHappenedOnceExactly();
        (await _jail.SetAsync("account1", "P1", false)).Should().BeTrue();
        StorageTestHarness.Session(client).AutoUsed.Should().BeFalse();
        A.CallTo(() => _casts.RemoveState(client, 5997)).MustHaveHappenedOnceExactly();

        A.CallTo(() => _characters.SetAutoUsedAsync("gone", "Gone", true)).Returns(false);
        (await _jail.SetAsync("gone", "Gone", true)).Should().BeFalse();
    }
}
