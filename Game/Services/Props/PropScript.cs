using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace Navislamia.Game.Services.Props;

public enum PropActionKind
{
    None,
    CommonWarpGate,
    EnterDungeon,
    ExitDungeon,
    RunTeleport,
    OpenMarket,

    /// <summary><c>huntaholic_lobby_menu()</c> (ETC_huntaholicprop.lua): the HuntaHolic lobby window.</summary>
    HuntaholicLobby,
    EnterInstanceDungeon,
    EnterSecretDungeon,
    EnterOwnedSecretDungeon,
    BeginDungeonRaid,
    EnterSiegeDungeon,
    ExitInstanceDungeon,

    /// <summary><c>RunTeleport_Begin_TO_City(cost, x, y)</c> (NPC_TeleportTown.lua): paid, arrival within 100.</summary>
    RunTeleportBeginToCity,

    /// <summary><c>RunTeleport_City_To_Camp(cost, x, y)</c>: paid, and the camp becomes the return point.</summary>
    RunTeleportCityToCamp,

    /// <summary>
    /// <c>enter_other_indun(dungeon, current, next, current_count, next_count)</c>, a Vulcanus floor gate: the window
    /// offering another room of the floor or the next floor. <see cref="PropAction.X"/> is the current floor, <see
    /// cref="PropAction.Y"/> the next one, <see cref="PropAction.Type"/> and <see cref="PropAction.Cost"/> their key
    /// counts.
    /// </summary>
    EnterOtherInstanceDungeon,

    /// <summary><c>warp_indun(dungeon, floor)</c>: the window's choice; <see cref="PropAction.X"/> is the floor.</summary>
    WarpInstanceFloor,

    /// <summary><c>show_donation_prop()</c>: the donation window of a town's altar.</summary>
    DonationAltar,

    /// <summary><c>show_dungeon_stone(dungeon)</c>: the raid registrations of a dungeon.</summary>
    DungeonStone,

    /// <summary><c>warp_to_stored_position()</c>, the way out of a secret dungeon: the return point.</summary>
    StoredPosition,

    /// <summary><c>casting_tactical_position(dungeon, post)</c>: a siege post, in <see cref="PropAction.X"/>.</summary>
    TacticalPosition
}

/// <summary>
/// A prop script or dialog trigger resolved to what it does. Like NPC dialog triggers, the source
/// expression is looked up rather than executed as Lua. <see cref="Name"/> carries the argument of
/// <see cref="PropActionKind.OpenMarket"/> and is null for every other kind.
/// </summary>
public readonly record struct PropAction(PropActionKind Kind, int X, int Y, int DungeonId, string Name = null, int Type = -1,
    long Cost = 0)
{
    /// <summary><c>if gv("layer") == 0 then … end</c>: the prop only acts in the open world, not in a raid's or a siege's.</summary>
    public bool OpenWorldOnly { get; init; }

    public static readonly PropAction None = new(PropActionKind.None, 0, 0, 0);

    public static PropAction Warp(int x, int y) => new(PropActionKind.CommonWarpGate, x, y, 0);

    /// <summary>
    /// An <c>open_market</c> merchant trigger. The name may be empty: most triggers of the Epic 7.3
    /// dialog catalogue are the truncated form <c>open_market(</c>, whose argument was concatenated in
    /// the client's Lua and never captured.
    /// </summary>
    public static PropAction Market(string name) =>
        new(PropActionKind.OpenMarket, 0, 0, 0, name ?? string.Empty);
}

/// <summary>
/// Parses the supported prop scripts and teleport dialog triggers. Anything else resolves to
/// <see cref="PropAction.None"/>, the same "unsupported resolves to nothing" rule the passive and
/// buff effect catalogs already follow.
/// </summary>
public static class PropScript
{
    private static readonly Regex OpenWorldGuard = new(@"^\s*if\s+gv\(""layer""\)\s*==\s*0\s+then\s+(.*?)\s+end\s*$",
        RegexOptions.CultureInvariant);

    public static PropAction Parse(string script)
    {
        if (string.IsNullOrWhiteSpace(script))
            return PropAction.None;

        if (OpenWorldGuard.Match(script) is { Success: true } guarded)
            return Parse(guarded.Groups[1].Value) is { Kind: not PropActionKind.None } action ? action with { OpenWorldOnly = true } : PropAction.None;

        var open = script.IndexOf('(');
        if (open <= 0)
            return PropAction.None;

        var name = script[..open].Trim();

        // The merchant entry of an NPC dialog carries the trigger as the client's Lua built it. The Epic
        // 7.3 catalogue kept the truncated prefix "open_market(" until tools/export_market_catalog.py named
        // the merchant dialogs from the Epic 7 server scripts; the ones it could not name keep it. The
        // trigger is therefore read with or without its closing parenthesis, and what sits between the
        // parentheses is the market name, quoted or not — empty in the truncated form, which the market
        // service then refuses rather than guessing.
        if (name == "open_market")
            return PropAction.Market(ReadMarketName(script, open));

        var close = script.LastIndexOf(')');
        if (close < open || !string.IsNullOrWhiteSpace(script[(close + 1)..]))
            return PropAction.None;

        var arguments = Split(script[(open + 1)..close]);

        return name switch
        {
            "warp_to_instance_dungeon" or "enter_instance_dungeon" when arguments.Length is 1 or 2 && TryInt(arguments[0], out var id)
                && (arguments.Length == 1 || TryInt(arguments[1], out _))
                => new PropAction(PropActionKind.EnterInstanceDungeon, 0, 0, id,
                    Type: arguments.Length == 2 ? int.Parse(arguments[1], CultureInfo.InvariantCulture) : -1),
            "warp_to_secret_dungeon" or "enter_secret_dungeon" when arguments.Length == 1 && TryInt(arguments[0], out var id)
                => new PropAction(PropActionKind.EnterSecretDungeon, 0, 0, id),
            "enter_to_secret_dungeon" when arguments.Length == 1 && TryInt(arguments[0], out var prop)
                && Dungeons.DungeonRules.SecretForPortal(prop) is var secret && secret != 0
                => new PropAction(PropActionKind.EnterSecretDungeon, 0, 0, secret),
            "scf_teleport_to_owned_secret_dungeon" when arguments.Length == 0
                => new PropAction(PropActionKind.EnterOwnedSecretDungeon, 0, 0, 0),
            "begin_dungeon_raid" when arguments.Length == 1 && TryInt(arguments[0], out var id)
                => new PropAction(PropActionKind.BeginDungeonRaid, 0, 0, id),
            "warp_to_siege_dungeon" when arguments.Length == 1 && TryInt(arguments[0], out var id)
                => new PropAction(PropActionKind.EnterSiegeDungeon, 0, 0, id),
            // The exit gates of an instance pass their own prop id (exit_instance_dungeon(126027)); the NPC's form has none.
            "exit_indun" when arguments.Length == 1 && TryInt(arguments[0], out var exitId)
                => new PropAction(PropActionKind.ExitInstanceDungeon, 0, 0, exitId),
            "exit_instance_dungeon" or "leave_instance_dungeon" when arguments.Length == 0
                || arguments.Length == 1 && TryInt(arguments[0], out _)
                => new PropAction(PropActionKind.ExitInstanceDungeon, 0, 0, 0),
            "common_warp_gate" when arguments.Length == 2 &&
                                    TryInt(arguments[0], out var x) && TryInt(arguments[1], out var y)
                => new PropAction(PropActionKind.CommonWarpGate, x, y, 0),

            // The three teleports of NPC_TeleportTown.lua take (cost, x, y); the cost is charged in gold.
            "RunTeleport" when TryTeleport(arguments, out var cost, out var x, out var y)
                => new PropAction(PropActionKind.RunTeleport, x, y, 0, Cost: cost),
            "RunTeleport_Begin_TO_City" when TryTeleport(arguments, out var cost, out var x, out var y)
                => new PropAction(PropActionKind.RunTeleportBeginToCity, x, y, 0, Cost: cost),
            "RunTeleport_City_To_Camp" when TryTeleport(arguments, out var cost, out var x, out var y)
                => new PropAction(PropActionKind.RunTeleportCityToCamp, x, y, 0, Cost: cost),

            "enter_other_indun" when arguments.Length == 5 && TryInt(arguments[0], out var id)
                && TryInt(arguments[1], out var current) && TryInt(arguments[2], out var next)
                && TryInt(arguments[3], out var currentCount) && TryInt(arguments[4], out var nextCount)
                => new PropAction(PropActionKind.EnterOtherInstanceDungeon, current, next, id, Type: currentCount,
                    Cost: nextCount),
            "warp_indun" when arguments.Length == 2 && TryInt(arguments[0], out var id) && TryInt(arguments[1], out var floor)
                => new PropAction(PropActionKind.WarpInstanceFloor, floor, 0, id),

            "enter_dungeon" when arguments.Length == 1 && TryInt(arguments[0], out var id)
                => new PropAction(PropActionKind.EnterDungeon, 0, 0, id),

            "exit_dungeon" when arguments.Length == 1 && TryInt(arguments[0], out var id)
                => new PropAction(PropActionKind.ExitDungeon, 0, 0, id),

            "show_donation_prop" when arguments.Length == 0 => new PropAction(PropActionKind.DonationAltar, 0, 0, 0),
            "show_dungeon_stone" when arguments.Length == 1 && TryInt(arguments[0], out var id)
                => new PropAction(PropActionKind.DungeonStone, 0, 0, id),
            "warp_to_stored_position" when arguments.Length == 0 => new PropAction(PropActionKind.StoredPosition, 0, 0, 0),
            "casting_tactical_position" when arguments.Length == 2 && TryInt(arguments[0], out var id)
                && TryInt(arguments[1], out var post) => new PropAction(PropActionKind.TacticalPosition, post, 0, id),

            "huntaholic_lobby_menu" => new PropAction(PropActionKind.HuntaholicLobby, 0, 0, 0),

            _ => PropAction.None
        };
    }

    private static string[] Split(string arguments) =>
        string.IsNullOrWhiteSpace(arguments) ? Array.Empty<string>() : arguments.Split(',');

    private static string ReadMarketName(string script, int open)
    {
        var close = script.IndexOf(')', open + 1);
        var value = close < 0 ? script[(open + 1)..] : script[(open + 1)..close];

        // The server scripts quote the name, open_market( 'flat_sum_deva_equip' ), and the catalogue keeps
        // their spelling: the quotes are not part of the market's name.
        return value.Trim().Trim('\'', '"').Trim();
    }

    private static bool TryTeleport(string[] arguments, out long cost, out int x, out int y)
    {
        cost = 0;
        x = y = 0;
        return arguments.Length == 3 &&
               long.TryParse(arguments[0].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out cost) &&
               cost >= 0 && TryInt(arguments[1], out x) && TryInt(arguments[2], out y);
    }

    private static bool TryInt(string value, out int result) =>
        int.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out result);
}
