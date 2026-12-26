namespace Navislamia.E2ETests.Scenarios;

/// <summary>Portals and dungeon gates: a field prop is used by casting its skill on it.</summary>
public sealed class DungeonTests : Scenario
{
    private const int UseProp = 6904, Portal = 50750, DungeonGate = 120791, DungeonExit = 120792, VulcanusGate = 126022, Key = 1000401;

    [Test]
    public async Task A_portal_takes_the_player_to_the_other_side()
    {
        var player = await EnterAsync(new Setup { At = (89029, 121340) });

        await UseAsync(player, Portal);
        var warp = await player.ExpectAsync(12, what: "the other side");

        warp.F32(7).Should().BeApproximately(105093, 20);
        warp.F32(11).Should().BeApproximately(137583, 20);
    }

    [Test]
    public async Task A_dungeon_refuses_a_beginner_and_lets_a_veteran_in_and_out()
    {
        var players = await EnterAsync(new Setup { At = (145962, 135580) }, new Setup { Admin = true, At = (145970, 135580) });
        await players[1].CommandAsync("/level 170");

        await UseAsync(players[0], DungeonGate);
        await players[0].ExpectNothingAsync(12, what: "the dungeon");

        await UseAsync(players[1], DungeonGate);
        await players[1].ExpectAsync(12, what: "the dungeon");
        await players[1].SettleAsync();
        players[1].X.Should().BeInRange(193630, 209609);
        players[1].Y.Should().BeInRange(113027, 129041);

        await players[1].WarpAsync(206080, 120640);
        await UseAsync(players[1], DungeonExit);
        var exit = await players[1].ExpectAsync(12, what: "the way out");
        exit.F32(7).Should().BeApproximately(145962, 600);
    }

    /// <summary>The monsters around the gate kill a level 1 before it has typed anything.</summary>
    private static readonly Action<CharacterEntity> AbleAtTheGate = c => c.Lv = 100;

    [Test]
    [Tests.NeedsOfficialScripts]
    public async Task Vulcanus_opens_for_twenty_keys()
    {
        var player = await EnterAsync(new Setup { Admin = true, At = (132432, 156125), Character = AbleAtTheGate, Items = new[] { (Key, 19L) } });
        await player.CommandAsync("/immortal");

        await UseAsync(player, VulcanusGate);
        await player.LineAsync("@SCRIPT", "@9810");
        player.Received(3003).Should().BeEmpty("19 keys open nothing");

        await player.CommandAsync($"/item {Key} 1");
        await player.UntilAsync(() => player.CountOf(Key) == 20, "the last key");
        await UseAsync(player, VulcanusGate);
        await ConfirmAsync(player);
        await player.ExpectAsync(12, what: "Vulcanus");
        await player.SettleAsync();

        player.CountOf(Key).Should().Be(0);
        player.Layer.Should().BeGreaterThan((byte)0, "a room of its own");
        player.Monsters.Should().NotBeEmpty();
    }

    [Test]
    [Tests.NeedsOfficialScripts]
    public async Task Vulcanus_is_cleared_floor_by_floor_down_to_its_boss()
    {
        var player = await EnterAsync(new Setup { Admin = true, At = (132432, 156125), Character = AbleAtTheGate,
            Items = new[] { (Key, 20L), (Key + 1, 10L), (Key + 2, 5L), (Key + 3, 1L) } });
        await player.CommandAsync("/immortal");
        await UseAsync(player, VulcanusGate);
        await ConfirmAsync(player);
        await player.ExpectAsync(12, what: "Vulcanus");
        var room = player.Layer;

        var gates = new[] { 126024, 126025, 126026, 126027 };
        for (var floor = 1; floor <= 4; floor++)
        {
            await player.SettleAsync();
            await player.UntilAsync(() => player.Monsters.Any(m => !player.IsDead(m.Handle)), $"the monsters of the floor {floor}");
            var (gold, exp) = (player.Gold, player.Exp);
            while (player.Monsters.FirstOrDefault(m => !player.IsDead(m.Handle)) is { } monster) await player.SlayAsync(monster);
            await player.UntilAsync(() => player.Gold > gold && player.Exp > exp, $"the reward of the floor {floor}");
            await player.UntilAsync(() => player.World.Values.Any(o => o.Kind == Seen.PropKind && Player.ResourceOf(o) == gates[floor - 1]),
                $"the gate of the floor {floor}");
            await player.WalkToAsync(player.World.Values.First(o => o.Kind == Seen.PropKind && Player.ResourceOf(o) == gates[floor - 1]), 30);
            await UseAsync(player, gates[floor - 1]);
            if (floor == 4) break;

            var window = Dialog.Read(await player.ExpectAsync(3000, what: "the floor window"));
            window.Type.Should().Be(10);
            player.Mark();
            player.Choose(window.Menu.Single(m => m.Trigger.EndsWith($",{floor + 1})")).Trigger);
            await player.ExpectAsync(12, what: $"the floor {floor + 1}");
            player.Layer.Should().Be(room, "the same instance");
            await player.UntilAsync(() => player.CountOf(Key + floor) == 0, "the keys of the floor");
        }

        await ConfirmAsync(player);
        await player.ExpectAsync(12, what: "the way out");
        await player.SettleAsync();
        player.Layer.Should().NotBe(room);
        await player.UntilAsync(() => player.EverythingLines("@SYSTEM").Any(l => l.Contains("Slayer of Vulcanus")), "the title of the one who did it");
    }

    /// <summary>The OK of the entry window: its callback comes back as a dialog trigger.</summary>
    internal static async Task ConfirmAsync(Player player)
    {
        var window = await player.ExpectAsync(3003, what: "the entry window");
        await player.SettleAsync();
        player.Received(3003).Should().ContainSingle();
        var name = window.Ascii(13, window.U16(7));
        var argument = window.Ascii(13 + window.U16(7), window.U16(9));
        var trigger = window.Ascii(13 + window.U16(7) + window.U16(9), window.U16(11));
        // The client completes the callback itself: the raid's takes nothing, the others the dungeon they were opened for.
        player.Choose(name switch
        {
            "dungeon_raid_confirm_window" => trigger + "()",
            "secret_dungeon_confirm_window" or "instance_dungeon_confirm_window" or "instance_dungeon_confirm_window2" => $"{trigger}({argument})",
            _ => trigger
        });
    }

    internal static async Task UseAsync(Player player, int prop)
    {
        await player.UntilAsync(() => player.World.Values.Any(o => o.Kind == Seen.PropKind && Player.ResourceOf(o) == prop), $"the prop {prop}");
        player.Mark();
        player.Cast(UseProp, player.World.Values.First(o => o.Kind == Seen.PropKind && Player.ResourceOf(o) == prop).Handle);
    }
}
