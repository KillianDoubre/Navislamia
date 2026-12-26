namespace Navislamia.E2ETests.Infrastructure;

/// <summary>
/// Base of the scenarios: they run in parallel, each on accounts of its own, and leave the world at the end. A scenario
/// fails when the server logged an exception while it ran only through <c>ServerLogTests</c>, which runs last.
/// </summary>
[Parallelizable(ParallelScope.All)]
[FixtureLifeCycle(LifeCycle.InstancePerTestCase)]
public abstract class Scenario
{
    private readonly List<Player> _players = new();

    protected async Task<Player> EnterAsync(Setup? setup = null)
    {
        var player = await Player.EnterAsync(setup);
        lock (_players) _players.Add(player);
        return player;
    }

    protected async Task<Player[]> EnterAsync(params Setup[] setups) =>
        await Task.WhenAll(setups.Select(s => EnterAsync(s)));

    protected async Task<Player> LobbyAsync()
    {
        var player = await Player.LobbyAsync();
        lock (_players) _players.Add(player);
        return player;
    }

    protected void Keep(Player player)
    {
        lock (_players) _players.Add(player);
    }

    [TearDown]
    public async Task LeaveAsync()
    {
        foreach (var player in _players) await player.DisposeAsync();
    }
}
