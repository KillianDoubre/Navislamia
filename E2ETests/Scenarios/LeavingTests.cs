namespace Navislamia.E2ETests.Scenarios;

/// <summary>Coming into the world and going out of it, with somebody around who means harm.</summary>
public sealed class LeavingTests : Scenario
{
    private const uint PkOn = 1u << 11;

    /// <summary>The suite's <c>GameRules:LogoutDelaySeconds</c>.</summary>
    private const int Delay = 3;

    private static async Task TurnPkOnAsync(Player player)
    {
        await player.CommandAsync("/pk");
        await player.UntilAsync(() => (player.Status & PkOn) != 0, "the PK mode");
    }

    private static int WaitOf(byte[] result) => result.I32(11);

    [Test]
    public async Task A_player_in_pk_mode_waits_before_it_leaves()
    {
        var player = await EnterAsync(new Setup { Admin = true, At = Places.Field() });
        foreach (ushort request in new ushort[] { 25, 26 })
        {
            (await player.AskAsync(request)).Should().Be(ResultCode.Success, "nothing holds a peaceful player");
        }

        await TurnPkOnAsync(player);
        player.Send(26);
        var refusal = await player.ExpectAsync(0, f => f.U16(7) == 26);
        ((ResultCode)refusal.U16(9), WaitOf(refusal)).Should().Be((ResultCode.CoolTime, Delay));

        // The client counts down, then asks for the lobby: too early, it is not answered.
        (await player.AskAsync(25)).Should().Be(ResultCode.CoolTime);
        player.Send(23);
        await player.ExpectNothingAsync(0, f => f.U16(7) == 23);
        await Task.Delay(TimeSpan.FromSeconds(Delay));
        (await player.AskAsync(23)).Should().Be(ResultCode.Success);
        (await player.CharacterListAsync()).Should().Contain(c => c.Name == player.Name);
    }

    [Test]
    public async Task Pulling_the_plug_in_pk_mode_leaves_the_character_to_its_enemies()
    {
        var (x, y) = Places.Field();
        var players = await EnterAsync(new Setup { Admin = true, At = (x, y) }, new Setup { Admin = true, At = (x + 10, y) });
        var (coward, hunter) = (players[0], players[1]);
        await hunter.UntilAsync(() => hunter.Sees(coward), "the rival");
        await TurnPkOnAsync(coward);
        await TurnPkOnAsync(hunter);

        await coward.DisconnectAsync();
        hunter.Sees(coward).Should().BeTrue("it still stands there");
        await hunter.AttackAsync(coward.Handle);
        await hunter.ExpectSwingAsync(hunter.Handle, coward.Handle);
        await hunter.UntilAsync(() => !hunter.Sees(coward), "its departure", TimeSpan.FromSeconds(Delay + 2));

        // Coming back at once waits for the old session to end.
        await hunter.CommandAsync("/pk");
        await coward.ConnectAsync();
        await coward.EnterWorldAsync();
        await hunter.UntilAsync(() => hunter.Sees(coward), "its return");
    }

    [Test]
    public async Task Who_has_just_arrived_cannot_be_struck_until_it_acts()
    {
        var (x, y) = Places.Field();
        var players = await EnterAsync(new Setup { Admin = true, At = (x, y) }, new Setup { At = (x + 10, y), Idle = true });
        var (hunter, prey) = (players[0], players[1]);
        await hunter.UntilAsync(() => hunter.Sees(prey), "the prey");
        await TurnPkOnAsync(hunter);

        await hunter.AttackAsync(prey.Handle);
        await hunter.ExpectNothingAsync(101, f => f.U32(7) == hunter.Handle && f.U8(21) > 0, what: "a swing at who is still loading");

        prey.Act();
        // The two speak on two connections: the hunter's request must not be read before the prey's.
        await prey.SettleAsync();
        await hunter.AttackAsync(prey.Handle);
        await hunter.ExpectSwingAsync(hunter.Handle, prey.Handle);
    }
}
