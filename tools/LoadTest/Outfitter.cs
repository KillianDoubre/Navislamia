using System.Diagnostics;
using Npgsql;

namespace Navislamia.LoadTest;

/// <summary>
/// Dresses the test characters before the run: each logs in, takes its job, skills, equipment and consumables
/// (<see cref="Kit"/>) with the GM commands a tester would type, and logs out. The database is only written for the
/// permission, given to the prefix's own characters and taken back at the end. The stages then start from the same
/// characters every time, and the server's code is warm.
/// </summary>
public static class Outfitter
{
    private const int AtOnce = 32;

    public static async Task<bool> RunAsync(LoadOptions options, CharacterTemplates templates, CancellationToken stop)
    {
        var count = options.Stages.Max();
        var clock = Stopwatch.StartNew();
        var metrics = new RunMetrics();
        try
        {
            // The permission is written on the characters: those that are missing are created first.
            var missing = Enumerable.Range(1, count).Except(await ExistingAsync(options)).ToList();
            await ForEachAsync(missing, index => new Bot(index, options, templates, metrics).CreateAsync(stop), stop);
            if (options.Bag > 0) options.Bags = await BagFiller.RunAsync(options, stop);
            await HuntingGrounds.GrantAsync(options);
            try
            {
                await ForEachAsync(Enumerable.Range(1, count), index => new Bot(index, options, templates, metrics).OutfitAsync(stop), stop);
                // The exit saves are asynchronous, and what follows writes the same rows.
                await Task.Delay(TimeSpan.FromSeconds(5), stop);
            }
            finally
            {
                await HuntingGrounds.RevokeAsync(options);
            }
        }
        catch (NpgsqlException exception)
        {
            Console.WriteLine($"Outfit: Telecaster unreachable ({exception.Message}), no spell nor gesture in this run.");
            return false;
        }

        Console.WriteLine($"Outfit: {count - metrics.Problems.Values.Sum()} / {count} characters ready in {clock.Elapsed.TotalSeconds:0} s" +
                          (metrics.Problems.IsEmpty ? "." : $"; {string.Join(", ", metrics.Problems.Select(p => $"{p.Key} × {p.Value}"))}."));
        return true;
    }

    private static Task ForEachAsync(IEnumerable<int> indexes, Func<int, Task> run, CancellationToken stop) =>
        Parallel.ForEachAsync(indexes, new ParallelOptions { MaxDegreeOfParallelism = AtOnce, CancellationToken = stop },
            async (index, _) => await run(index));

    public static async Task<HashSet<int>> ExistingAsync(LoadOptions options)
    {
        var found = new HashSet<int>();
        await using var connection = new NpgsqlConnection(options.TelecasterDatabase);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            """SELECT "AccountName" FROM "Characters" WHERE "AccountName" LIKE @prefix AND "DeletedOn" IS NULL""", connection);
        command.Parameters.AddWithValue("prefix", options.Prefix + "___");
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
            if (int.TryParse(reader.GetString(0).AsSpan(options.Prefix.Length), out var index)) found.Add(index);
        return found;
    }
}

public sealed partial class Bot
{
    /// <summary>Creates the character of the account, without entering the world.</summary>
    public Task CreateAsync(CancellationToken stop) => VisitAsync(async () => await PickCharacterAsync(stop), stop);

    /// <summary>Enters the world, becomes its <see cref="Kit"/>, and leaves. Needs the GM permission.</summary>
    public Task OutfitAsync(CancellationToken stop) => VisitAsync(async () =>
    {
        var (name, race) = await PickCharacterAsync(stop);
        await EnterWorldAsync(name, race, stop);

        await CommandAsync("/heal", stop);
        await CommandAsync($"/level {Kit.Level}", stop);
        await CommandAsync($"/job {_kit.Job}", stop);
        await CommandAsync($"/joblevel {Kit.JobLevel}", stop);
        await CommandAsync("/maxskills", stop);

        // The loot of the last run goes, the consumables it used come back.
        foreach (var batch in _bag.Values.Where(i => i.Wear < 0 && !IsOwn(i.Code)).ToList().Chunk(20))
        {
            _game!.Send(Frames.EraseFrame(batch.Select(i => (i.Handle, i.Count)).ToList()));
            await _game.WaitForAsync(Frames.EraseResult, LoginTimeout, stop, other: Handle);
        }

        foreach (var (code, count) in _kit.Items)
        {
            var held = _bag.Values.Where(i => i.Code == code).Sum(i => i.Count);
            if (held < count) await CommandAsync($"/item {code} {count - held}", stop);
        }

        await WearAsync(Kit.WeaponSlot, _kit.Weapon, stop);
        await WearAsync(Kit.SpareWeaponSlot, Kit.Dagger, stop);
        await WearAsync(Kit.ArmorSlot, _kit.Armors[0], stop);
    }, stop);

    private async Task VisitAsync(Func<Task> visit, CancellationToken stop)
    {
        try
        {
            var (ip, port, key) = await AuthenticateAsync(stop);
            _game = new PacketLink(ip, port, _options.GameKey, _metrics);
            await IdentifyAsync(key, stop);
            await visit();
            await Task.Delay(100, stop);
        }
        catch (Exception exception) when (exception is BotFailure or TimeoutException or IOException or System.Net.Sockets.SocketException)
        {
            _metrics.Problem(exception.Message);
        }
        finally
        {
            _game?.Dispose();
        }
    }

    /// <summary>A GM command and its answer on the system line; every other frame is read as in the world.</summary>
    private async Task CommandAsync(string command, CancellationToken stop)
    {
        _game!.Send(Frames.ChatFrame(command));
        await _game.WaitForAsync(Frames.Chat, LoginTimeout, stop, f => Frames.ChatOf(f).Sender == "@SYSTEM", Handle);
    }

    private async Task WearAsync(short slot, int code, CancellationToken stop)
    {
        var worn = _bag.Values.FirstOrDefault(i => i.Wear == slot);
        if (worn.Code == code) return;
        if (_bag.Values.FirstOrDefault(i => i.Code == code) is not { Handle: > 0 } item) throw new BotFailure($"outfit: no item {code}");

        // The last run may have stopped on the spare set: what sits in the wrong place comes off first.
        if (worn.Handle != 0) await WearAnswerAsync(Frames.PutOffFrame(slot), stop);
        if (item.Wear >= 0) await WearAnswerAsync(Frames.PutOffFrame(item.Wear), stop);
        var refused = await WearAnswerAsync(Frames.PutOnFrame(slot, item.Handle), stop);
        if (refused != 0) throw new BotFailure($"outfit: {_kit.Name} cannot wear {code} (code {refused})");
    }

    private async Task<ushort> WearAnswerAsync(byte[] frame, CancellationToken stop)
    {
        _game!.Send(frame);
        return Frames.ResultOf(await _game.WaitForAsync(Frames.Result, LoginTimeout, stop,
            f => Frames.ResultOf(f).Request == Frames.Id(frame), Handle)).Code;
    }
}
