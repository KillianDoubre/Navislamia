using System.Diagnostics.Tracing;
using Microsoft.Diagnostics.NETCore.Client;
using Microsoft.EntityFrameworkCore;

namespace Navislamia.E2ETests.Scenarios;

/// <summary>Runs after every other scenario (NUnit keeps the fixtures that refuse parallelism for the end).</summary>
[NonParallelizable, Order(int.MaxValue)]
public sealed class ServerLogTests
{
    /// <summary>The players online when the server stops are saved like those who leave (the database first, then a new life).</summary>
    [Test, Order(1)]
    public async Task A_server_that_stops_saves_the_players_online()
    {
        await using var player = await Player.EnterAsync(new Setup { Admin = true, At = Places.DevaTown });
        await player.CommandAsync("/gold 1234567");
        await player.CommandAsync("/exp 5000");
        await player.UntilAsync(() => player.Gold >= 1234567, "the gold");
        var (gold, name) = (player.Gold, player.Name);

        (await GameWorld.StopGameAsync()).Should().Be(0);

        await using (var db = GameWorld.Telecaster())
        {
            var saved = await db.Characters.SingleAsync(c => c.CharacterName == name);
            saved.Gold.Should().Be(gold);
            saved.Exp.Should().BeGreaterThan(0);
        }

        await GameWorld.StartGameAsync();
        await player.ReconnectAsync();
        player.Gold.Should().Be(gold);
    }

    [Test, Order(2)]
    public async Task The_servers_stand_and_logged_no_error()
    {
        GameWorld.ServerIsUp.Should().BeTrue();
        foreach (var server in GameWorld.ServerIds) await CollectAsync(server);
        Errors(GameWorld.ServerLog).Should().BeEmpty();
        Errors(Path.Combine(GameWorld.Folder, "auth-server.log")).Should().BeEmpty();
    }

    /// <summary>
    /// A handler that failed without being awaited is only known, and logged by <c>ForgottenTasks</c>, when the garbage
    /// collector finds its task: an event session asking for a heap collection makes it look now.
    /// </summary>
    private static async Task CollectAsync(int server)
    {
        const long collect = 0x800000;
        for (var pass = 0; pass < 2; pass++)
        {
            using var session = new DiagnosticsClient(server).StartEventPipeSession(
                new EventPipeProvider("Microsoft-Windows-DotNETRuntime", EventLevel.Informational, collect), requestRundown: false);
            var reading = session.EventStream.CopyToAsync(Stream.Null);
            await Task.Delay(1000);
            await session.StopAsync(default);
            await reading;
        }
    }

    private static string[] Errors(string log)
    {
        using var stream = new FileStream(log, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().Split('\n').Where(l => l.Contains(" ERR") || l.Contains(" FTL") || l.Contains("Exception"))
            .Take(20).ToArray();
    }
}
