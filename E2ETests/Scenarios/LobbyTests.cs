namespace Navislamia.E2ETests.Scenarios;

public sealed class LobbyTests : Scenario
{
    [Test]
    public async Task A_new_character_is_created_enters_the_world_and_finds_its_starting_items()
    {
        var player = await EnterAsync();

        player.Handle.Should().NotBe(0);
        player.Hp.Should().BeGreaterThan(0);
        player.Bag.Values.Count(i => i.Worn).Should().Be(3, "armour, weapon and bag are worn at creation");
    }

    [Test]
    public async Task A_wrong_password_is_refused()
    {
        var player = await LobbyAsync();

        (await Player.TryAuthenticateAsync(player.Account, "wrong")).Should().NotBe(0);
        (await Player.TryAuthenticateAsync(player.Account, "e2e")).Should().Be(0);
    }
}
