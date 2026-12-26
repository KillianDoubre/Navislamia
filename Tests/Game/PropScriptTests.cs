using FluentAssertions;
using Navislamia.Game.Services.Props;
using NUnit.Framework;

namespace Tests.Game;

[TestFixture]
public class PropScriptTests
{
    [Test]
    public void common_warp_gate_carries_its_destination()
    {
        var action = PropScript.Parse("common_warp_gate(105093, 137583)");

        action.Kind.Should().Be(PropActionKind.CommonWarpGate);
        action.X.Should().Be(105093);
        action.Y.Should().Be(137583);
    }

    [Test]
    public void common_warp_gate_tolerates_the_spacing_used_in_the_data()
    {
        PropScript.Parse("common_warp_gate(97636 , 29721)")
            .Should().Be(PropAction.Warp(97636, 29721));
    }

    [Test]
    public void RunTeleport_skips_its_cost_argument()
    {
        var action = PropScript.Parse("RunTeleport( 0 , 219233 , 14804 )");

        action.Kind.Should().Be(PropActionKind.RunTeleport);
        action.X.Should().Be(219233);
        action.Y.Should().Be(14804);
    }

    [Test]
    public void enter_and_exit_dungeon_carry_the_dungeon_id()
    {
        PropScript.Parse("enter_dungeon(123000)").Should()
            .Be(new PropAction(PropActionKind.EnterDungeon, 0, 0, 123000));
        PropScript.Parse("exit_dungeon(123000)").Should()
            .Be(new PropAction(PropActionKind.ExitDungeon, 0, 0, 123000));
    }

    [TestCase("warp_gate(60101)")]
    [TestCase("if gv(\"layer\") == 0 then supply_event_item() end")]
    [TestCase("supply_event_item()")]
    [TestCase("1")]
    [TestCase("")]
    [TestCase(null)]
    public void an_unsupported_script_resolves_to_nothing(string? script)
    {
        PropScript.Parse(script).Should().Be(PropAction.None);
    }

    [Test]
    public void the_altar_the_stone_the_posts_and_the_secret_exits_resolve()
    {
        PropScript.Parse("show_donation_prop()").Kind.Should().Be(PropActionKind.DonationAltar);
        PropScript.Parse("show_dungeon_stone(123000)").Should().Be(new PropAction(PropActionKind.DungeonStone, 0, 0, 123000));
        PropScript.Parse("warp_to_stored_position()").Kind.Should().Be(PropActionKind.StoredPosition);
        PropScript.Parse("casting_tactical_position( 130000, 3 )").Should()
            .Be(new PropAction(PropActionKind.TacticalPosition, 3, 0, 130000));
    }

    [Test]
    public void a_gate_guarded_by_the_open_world_layer_keeps_its_guard()
    {
        PropScript.Parse("if gv(\"layer\") == 0 then common_warp_gate(88817, 119671) end").Should()
            .Be(PropAction.Warp(88817, 119671) with { OpenWorldOnly = true });
        PropScript.Parse("common_warp_gate(88817, 119671)").OpenWorldOnly.Should().BeFalse();
    }

    [TestCase("common_warp_gate(105093")]
    [TestCase("common_warp_gate(105093)")]
    [TestCase("common_warp_gate(a, b)")]
    [TestCase("enter_dungeon()")]
    public void a_malformed_script_resolves_to_nothing(string script)
    {
        PropScript.Parse(script).Should().Be(PropAction.None);
    }

    [Test]
    public void open_market_carries_the_market_name()
    {
        var action = PropScript.Parse("open_market(deva_weapon)");

        action.Kind.Should().Be(PropActionKind.OpenMarket);
        action.Name.Should().Be("deva_weapon");
        action.Should().Be(PropAction.Market("deva_weapon"));
    }

    [TestCase("open_market( 'flat_sum_deva_equip' )")]
    [TestCase("open_market(\"flat_sum_deva_equip\")")]
    public void open_market_reads_the_quoted_name_of_the_server_scripts(string script)
    {
        // tools/export_market_catalog.py writes the trigger exactly as the server Lua calls it.
        PropScript.Parse(script).Should().Be(PropAction.Market("flat_sum_deva_equip"));
    }

    [Test]
    public void open_market_is_read_without_its_closing_parenthesis()
    {
        // Every merchant entry of the Epic 7.3 dialog catalogue is the truncated "open_market(": the
        // name was concatenated in the client's Lua and was not captured at generation.
        var action = PropScript.Parse("open_market(");

        action.Kind.Should().Be(PropActionKind.OpenMarket);
        action.Name.Should().BeEmpty();
    }

    [TestCase("open_market()")]
    [TestCase("open_market( )")]
    public void open_market_is_read_with_an_empty_argument(string script)
    {
        var action = PropScript.Parse(script);

        action.Kind.Should().Be(PropActionKind.OpenMarket);
        action.Name.Should().BeEmpty("the market service refuses an unnamed market instead of guessing");
    }

    [Test]
    public void open_market_tolerates_the_spacing_used_in_the_data()
    {
        PropScript.Parse(" open_market( deva_weapon ) ").Should().Be(PropAction.Market("deva_weapon"));
    }

    [Test]
    public void another_kind_carries_no_market_name()
    {
        PropScript.Parse("common_warp_gate(105093, 137583)").Name.Should().BeNull();
    }
}
