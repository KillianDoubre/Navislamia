using System;

namespace Navislamia.Game.Services.GmCommands;

/// <summary>
/// The staff tiers, on the official permission scale of <c>Characters.Permission</c> (<c>GameRule.h</c>
/// <c>PERMISSION_FOR_*</c>: 0 player, 50 D, 60 C, 70 B, 80 A, 100 S). The value is the lowest permission of the tier.
/// </summary>
public enum StaffRole
{
    Player = 0,
    Moderator = 50,
    GameMaster = 80,
    Admin = 100
}

/// <summary>
/// Who outranks whom. A permission belongs to the highest tier it reaches, so an official 60 or 70 is a moderator;
/// a value outside 0..100 is a player, as <c>SCheatCommand::CanRun</c> refuses everything outside that range.
/// </summary>
public static class StaffRoles
{
    public const int Moderator = (int)StaffRole.Moderator;
    public const int GameMaster = (int)StaffRole.GameMaster;
    public const int Admin = (int)StaffRole.Admin;

    public static StaffRole Of(int permission) => permission switch
    {
        < 0 or > Admin => StaffRole.Player,
        Admin => StaffRole.Admin,
        >= GameMaster => StaffRole.GameMaster,
        >= Moderator => StaffRole.Moderator,
        _ => StaffRole.Player
    };

    /// <summary>
    /// Whether a command of <paramref name="caller"/> may act on another player of <paramref name="target"/>: only on a
    /// strictly lower tier. The caller acting on themselves is the command's own business, not this rule's.
    /// </summary>
    public static bool CanTarget(int caller, int target) => Of(target) < Of(caller);

    /// <summary><c>player</c>, <c>mod</c>, <c>gm</c> or <c>admin</c>, any case.</summary>
    public static bool TryParse(string name, out StaffRole role)
    {
        role = StaffRole.Player;
        switch (name?.ToLowerInvariant())
        {
            case "player": role = StaffRole.Player; return true;
            case "mod": role = StaffRole.Moderator; return true;
            case "gm": role = StaffRole.GameMaster; return true;
            case "admin": role = StaffRole.Admin; return true;
            default: return false;
        }
    }

    public const string SetRoleOption = "--set-role";

    /// <summary>Whether the server was started as the console tool <c>--set-role</c> rather than as a server.</summary>
    public static bool IsSetRole(string[] args) => args is { Length: > 0 } && args[0] == SetRoleOption;

    /// <summary><c>--set-role &lt;character&gt; &lt;player|mod|gm|admin&gt;</c>, the only way to make an ADMIN.</summary>
    public static bool TryReadSetRole(string[] args, out string name, out StaffRole role)
    {
        name = null;
        role = StaffRole.Player;
        if (args is not { Length: 3 } || args[0] != SetRoleOption || string.IsNullOrWhiteSpace(args[1]))
        {
            return false;
        }

        name = args[1];
        return TryParse(args[2], out role);
    }

    public static string Name(StaffRole role) => role switch
    {
        StaffRole.Moderator => "MOD",
        StaffRole.GameMaster => "GM",
        StaffRole.Admin => "ADMIN",
        _ => "player"
    };
}
