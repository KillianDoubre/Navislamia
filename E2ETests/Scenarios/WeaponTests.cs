namespace Navislamia.E2ETests.Scenarios;

/// <summary>The weapons that do more than one plain blow: the bow and its arrows, two swords at once.</summary>
public sealed class WeaponTests : Scenario
{
    private const int Bow = 108101, Arrow = 100001;
    private const byte Aiming = 1;

    [Test]
    public async Task A_bow_shoots_from_afar_as_long_as_it_has_arrows()
    {
        var player = await EnterAsync(new Setup { Admin = true, At = Places.Quiet(), Items = new[] { (Bow, 1L), (Arrow, 3L) } });
        await player.CommandAsync("/level 60");
        await player.CommandAsync("/immortal");
        var (x, y) = Places.ToughGround();
        await player.WarpAsync(x, y);
        var bow = player.Item(Bow);
        (await player.EquipAsync(bow, 0)).Should().Be(ResultCode.Success);

        var monster = player.NearestMonster();
        await player.WalkToAsync(monster, within: 60);
        await player.AttackAsync(monster.Handle);
        (await player.ExpectAsync(102, what: "no arrow, no shot")).I32(15).Should().Be(32);

        (await player.EquipAsync(player.Item(Arrow), 1)).Should().Be(ResultCode.Success);
        for (var tries = 0; tries < 6 && player.CountOf(Arrow) == 3; tries++)
        {
            await player.WalkToAsync(player.World.GetValueOrDefault(monster.Handle, monster), within: 60);
            await player.AttackAsync(monster.Handle);
            await Task.Delay(1500);
        }

        // Each shot spends its arrow; the last one ends the attack without a word.
        await player.UntilAsync(() => player.CountOf(Arrow) == 0, "three shots", TimeSpan.FromSeconds(15));
        var shots = player.Everything(101).Where(f => f.U32(7) == player.Handle && f.U8(21) > 0).ToArray();
        shots.Should().HaveCount(3);
        // The bow rests for a fifth of its turn after the shot, which takes a fifth of what is left: 0.16 then 0.2.
        shots.Should().OnlyContain(f => Math.Abs(f.U16(17) / (float)f.U16(15) - 2.25f) < 0.1f);
        player.Mark();
        await player.ExpectNothingAsync(101, f => f.U32(7) == player.Handle && f.U8(21) > 0, TimeSpan.FromSeconds(2.5), "a shot without an arrow");
        (await Saved.OfAsync(player)).InBag(Arrow).Should().Be(0);
    }

    [Test]
    [Tests.NeedsOfficialScripts]
    public async Task Riches_open_their_titles_and_the_title_pays()
    {
        const int millionaire = 69;
        var player = await EnterAsync(new Setup { Admin = true, At = (7132, 7013), Character = c => c.Chaos = 10 });
        await player.CommandAsync($"/granttitle {player.Name} 68");
        await player.CommandAsync("/gold 100000000");

        // Counted at the next kill or the next entry.
        await player.ReconnectAsync();
        await player.UntilAsync(() => player.EverythingLines("@SYSTEM").Any(l => l.Contains("Millionaire")), "the title of a hundred million");
        await player.CommandAsync($"/title {millionaire}");

        // The lak traders give 25 rupees more to a millionaire.
        await player.TalkAsync(1015);
        var page = await player.ChooseForPageAsync("ChipExchange_lak_to_RP()");
        player.Choose(page.Menu.First(m => m.Trigger.StartsWith("ChipExchange_RP_num(10,")).Trigger);
        await player.UntilAsync(() => player.Properties["chaos"] == 0 && player.Gold == 100_002_750, "275 rupees each");

        await player.ReconnectAsync();
        player.Mark();
        await player.CommandAsync("/titles");
        await player.SettleAsync();
        player.EverythingLines("@SYSTEM").Should().Contain(l => l.Contains("Millionaire"));
    }
}
