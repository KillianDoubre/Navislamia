namespace Navislamia.E2ETests.Scenarios;

/// <summary>The gestures of two players who trade or keep a booth, for the honest and the dishonest scenarios.</summary>
public abstract class TradeScenario : Scenario
{
    protected const byte Request = 0, Accept = 1, Begin = 2, Cancel = 3, AddItem = 5, AddGold = 6, Freeze = 7, Confirm = 8, Process = 9, RemoveItem = 10;
    protected const int Token = 601001;

    protected Task<(Player One, Player Two)> TradersAsync(Setup one, Setup two) => SideBySideAsync(one, two, 6700, 7100);

    /// <summary>At the flea market, where the booths stand.</summary>
    protected Task<(Player One, Player Two)> StallholdersAsync(Setup one, Setup two) => SideBySideAsync(one, two, 200900, 72985);

    private async Task<(Player One, Player Two)> SideBySideAsync(Setup one, Setup two, int x, int y)
    {
        x += Interlocked.Increment(ref _spot) % 10 * 60;
        var players = await EnterAsync(one with { At = (x, y) }, two with { At = (x + 20, y) });
        await players[0].UntilAsync(() => players[0].Sees(players[1]) && players[1].Sees(players[0]), "each other");
        return (players[0], players[1]);
    }

    private static int _spot;

    protected static object[] Fields(Player target, byte mode, BagItem? item = null, long count = 0) => item is null
        ? new object[] { target.Handle, mode, new Pad(16), count, new Pad(61) }
        : new object[] { target.Handle, mode, item.Handle, item.Code, item.Uid, count, new Pad(61) };

    protected static async Task OpenAsync(Player one, Player two)
    {
        two.Mark();
        one.Send(280, Fields(two, Request));
        (await two.ExpectAsync(280, f => f.U8(11) == Request, what: "the request")).U32(7).Should().Be(one.Handle);
        two.Send(280, Fields(one, Accept));
        await one.ExpectAsync(280, f => f.U8(11) == Begin, what: "the window");
        await two.ExpectAsync(280, f => f.U8(11) == Begin, what: "the window");
    }

    protected static async Task OfferAsync(Player from, Player to, BagItem item, long count)
    {
        to.Mark();
        from.Send(280, Fields(to, AddItem, item, count));
        // The echo of an offer of their own may still be on its way.
        var shown = await to.ExpectAsync(280, f => f.U32(7) == from.Handle && f.U8(11) == AddItem && f.I32(16) == item.Code, what: "the offer");
        (shown.I32(16), shown.I64(28)).Should().Be((item.Code, count));
    }

    protected static async Task OfferGoldAsync(Player from, Player to, long gold)
    {
        to.Mark();
        from.Send(280, Fields(to, AddGold, null, gold));
        (await to.ExpectAsync(280, f => f.U32(7) == from.Handle && f.U8(11) == AddGold, what: "the gold")).I64(28).Should().Be(gold);
    }

    protected static async Task ConfirmAsync(Player one, Player two)
    {
        foreach (var mode in new[] { Freeze, Confirm })
        {
            // Each side also receives the echo of its own gesture: the frame of the other is what counts.
            Player.MarkAll(one, two);
            one.Send(280, Fields(two, mode));
            await two.ExpectAsync(280, f => f.U32(7) == one.Handle && f.U8(11) == mode, what: $"the mode {mode} of the other");
            one.Mark();
            two.Send(280, Fields(one, mode));
            await one.ExpectAsync(280, f => f.U32(7) == two.Handle && f.U8(11) == mode || f.U8(11) == Process, what: $"the mode {mode} of the other");
        }
    }

    /// <summary>One line of a <c>700</c>: item, count, price.</summary>
    protected static object[] Stall(byte type, params (uint Handle, int Count, long Price)[] lines) =>
        new object[] { new Text("Ma boutique", 49), type, (ushort)lines.Length }
            .Concat(lines.SelectMany(l => new object[] { l.Handle, l.Count, l.Price })).ToArray();

    /// <summary>Opens the booth window of another player; its records of 83 bytes.</summary>
    protected static async Task<byte[][]> LookAsync(Player customer, Player owner)
    {
        customer.Mark();
        customer.Send(702, owner.Handle);
        var window = await customer.ExpectAsync(703, what: "the booth window");
        return Enumerable.Range(0, window.U16(12)).Select(i => window.AsSpan(14 + 83 * i, 83).ToArray()).ToArray();
    }

    protected static byte[] Asking(byte[] record, long count)
    {
        var asked = record.AsSpan(0, 75).ToArray();
        BitConverter.GetBytes(count).CopyTo(asked, 16);
        return asked;
    }
}
