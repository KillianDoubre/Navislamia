using System.Collections.Frozen;
using System.Collections.Generic;
using System.Linq;

namespace Navislamia.Game.Services.GmCommands;

public enum GmCommand
{
    Help,
    Hold,
    Titles,
    Title,
    Position,
    Sitdown,
    Standup,
    Battle,
    Normal,
    Walk,
    KillAll,
    Notice,
    Warp,
    Item,
    Gold,
    Level,
    Heal,
    Die,
    Exp,
    Jp,
    JobLevel,
    Learn,
    Buff,
    Immortal,
    Pk,
    Home,
    Target,
    Save,
    Chaos,
    Rate,
    Rates,
    GameTime,
    Backup,
    Ride,
    Unride,
    Speed,
    SubTitle, ChangeName, BlockChat, CheckAutoUser, ForceWarp, Invisible, Kick, Rebirth, Lv,
    Job, Race, MaxSkills,
    CShop, CStorage, Cash, AddCash,
    SetRole,
    GrantTitle,
    RevokeTitle,
    Favor,
    PetLevel,
    PetEvolve,
    ResetSkills,
    PetResetSkills,
    Revive,
    PetRevive,
    ResetCooldowns,
    SkillCard,
    Tame,
    EventState, WorldState, EventDrop, EventSupply, DungeonRate, SetAutoUser
}

/// <summary>
/// One command: its chat name, the lowest staff tier that may run it, and the usage line <c>/help</c> prints.
/// <see cref="Origin"/> says where the command comes from, so nobody mistakes an addition of this repository
/// for a port.
/// </summary>
public sealed record GmCommandDefinition(GmCommand Command, string Name, StaffRole MinRole, string Usage,
    string Origin)
{
    /// <summary>Whether a player without a staff tier is refused it.</summary>
    public bool Privileged => MinRole > StaffRole.Player;
}

/// <summary>
/// The commands the server answers. NGemity's table (<c>AllowedCommandInfo.cpp:34-39</c>) is the model for
/// the unprivileged half and for the permission rule; the privileged toolbox reuses the effect of the
/// reference's Lua functions (<c>warp</c>, <c>insert_item</c>, <c>insert_gold</c>...) as plain commands: no command
/// runs Lua.
/// </summary>
public static class GmCommandCatalog
{
    public const string FromNgemity = "NGemity";
    public const string FromLua = "NGemity Lua";
    public const string FromRepository = "Navislamia";
    public const string FromOfficial = "Official server (GameMessage.cpp command table)";

    public static IReadOnlyList<GmCommandDefinition> All { get; } = new[]
    {
        new GmCommandDefinition(GmCommand.ChangeName, "change_name", StaffRole.Player, "/change_name <name>", FromOfficial),
        new GmCommandDefinition(GmCommand.BlockChat, "block_chat", StaffRole.Moderator, "/block_chat <name> [minutes 0-144000]", FromOfficial),
        new GmCommandDefinition(GmCommand.CheckAutoUser, "check_auto_user", StaffRole.Moderator, "/check_auto_user <name>", FromOfficial),
        new GmCommandDefinition(GmCommand.ForceWarp, "force_warp", StaffRole.GameMaster, "/force_warp <name> | <x> <y> [name]", FromOfficial),
        new GmCommandDefinition(GmCommand.Invisible, "invisible", StaffRole.GameMaster, "/invisible [1|2]", FromOfficial),
        new GmCommandDefinition(GmCommand.Kick, "kick", StaffRole.Moderator, "/kick <name>", FromOfficial),
        new GmCommandDefinition(GmCommand.Rebirth, "rebirth", StaffRole.GameMaster, "/rebirth", FromOfficial),
        new GmCommandDefinition(GmCommand.Revive, "revive", StaffRole.GameMaster, "/revive [name]", FromRepository),
        new GmCommandDefinition(GmCommand.PetRevive, "petrevive", StaffRole.GameMaster, "/petrevive [slot 1-6]", FromRepository),
        new GmCommandDefinition(GmCommand.ResetCooldowns, "resetcd", StaffRole.GameMaster, "/resetcd", FromRepository),
        new GmCommandDefinition(GmCommand.Lv, "lv", StaffRole.Admin, "/lv <level>", FromOfficial),
        new GmCommandDefinition(GmCommand.CShop, "cshop", StaffRole.Player, "/cshop", FromOfficial),
        new GmCommandDefinition(GmCommand.CStorage, "cstorage", StaffRole.Player, "/cstorage", FromOfficial),
        new GmCommandDefinition(GmCommand.Cash, "cash", StaffRole.Player, "/cash", FromRepository),
        new GmCommandDefinition(GmCommand.AddCash, "addcash", StaffRole.Admin, "/addcash <points> [character]", FromRepository),
        new GmCommandDefinition(GmCommand.SetRole, "setrole", StaffRole.Admin, "/setrole <name> <player|mod|gm|admin>",
            FromRepository),
        new GmCommandDefinition(GmCommand.Help, "help", StaffRole.Player, "/help", FromRepository),
        new GmCommandDefinition(GmCommand.Hold, "hold", StaffRole.Player, "/hold [summon handle] [on|off]", FromRepository),
        new GmCommandDefinition(GmCommand.Titles, "titles", StaffRole.Player, "/titles [progress|<id>]", FromRepository),
        new GmCommandDefinition(GmCommand.Favor, "favor", StaffRole.Player, "/favor", FromRepository),
        new GmCommandDefinition(GmCommand.GrantTitle, "granttitle", StaffRole.Admin, "/granttitle <name> <id>", FromRepository),
        new GmCommandDefinition(GmCommand.RevokeTitle, "revoketitle", StaffRole.Admin, "/revoketitle <name> <id>", FromRepository),
        new GmCommandDefinition(GmCommand.Title, "title", StaffRole.Player, "/title <id|0>", FromRepository),
        new GmCommandDefinition(GmCommand.SubTitle, "subtitle", StaffRole.Player, "/subtitle <slot 1-5> <id|0>", FromOfficial),
        new GmCommandDefinition(GmCommand.Position, "position", StaffRole.Player, "/position", FromNgemity),
        new GmCommandDefinition(GmCommand.Sitdown, "sitdown", StaffRole.Player, "/sitdown", FromNgemity),
        new GmCommandDefinition(GmCommand.Ride, "ride", StaffRole.Player, "/ride <summon handle>", FromOfficial),
        new GmCommandDefinition(GmCommand.Unride, "unride", StaffRole.Player, "/unride", FromOfficial),
        new GmCommandDefinition(GmCommand.Standup, "standup", StaffRole.Player, "/standup", FromNgemity),
        new GmCommandDefinition(GmCommand.Battle, "battle", StaffRole.Player, "/battle <handle>", FromOfficial),
        new GmCommandDefinition(GmCommand.Normal, "normal", StaffRole.Player, "/normal <handle>", FromOfficial),
        new GmCommandDefinition(GmCommand.Walk, "walk", StaffRole.Player, "/walk [on|off]", FromNgemity),
        new GmCommandDefinition(GmCommand.KillAll, "doit", StaffRole.GameMaster, "/doit", FromNgemity),
        new GmCommandDefinition(GmCommand.Notice, "notice", StaffRole.Moderator, "/notice <text>", FromRepository),
        new GmCommandDefinition(GmCommand.Warp, "warp", StaffRole.GameMaster, "/warp <x> <y>", FromLua),
        new GmCommandDefinition(GmCommand.Item, "item", StaffRole.Admin, "/item <code> [count]", FromLua),
        new GmCommandDefinition(GmCommand.SkillCard, "skillcard", StaffRole.Admin,
            "/skillcard <skill id|card code> [enhance 1-100]", FromRepository),
        new GmCommandDefinition(GmCommand.Gold, "gold", StaffRole.Admin, "/gold <amount>", FromLua),
        new GmCommandDefinition(GmCommand.Level, "level", StaffRole.Admin, "/level <level>", FromRepository),
        new GmCommandDefinition(GmCommand.PetLevel, "petlevel", StaffRole.Admin, "/petlevel <level> [slot 1-6]", FromRepository),
        new GmCommandDefinition(GmCommand.PetEvolve, "petevolve", StaffRole.Admin, "/petevolve [slot 1-6]", FromRepository),
        new GmCommandDefinition(GmCommand.Tame, "tame", StaffRole.Admin, "/tame", FromRepository),
        new GmCommandDefinition(GmCommand.Heal, "heal", StaffRole.GameMaster, "/heal", FromRepository),
        new GmCommandDefinition(GmCommand.Die, "die", StaffRole.GameMaster, "/die", FromRepository),
        new GmCommandDefinition(GmCommand.Exp, "exp", StaffRole.Admin, "/exp <amount>", FromRepository),
        new GmCommandDefinition(GmCommand.Jp, "jp", StaffRole.Admin, "/jp <amount>", FromRepository),
        new GmCommandDefinition(GmCommand.JobLevel, "joblevel", StaffRole.Admin, "/joblevel <level>", FromRepository),
        new GmCommandDefinition(GmCommand.Job, "job", StaffRole.Admin, "/job <job id>", FromRepository),
        new GmCommandDefinition(GmCommand.Race, "race", StaffRole.Admin, "/race <deva|asura|gaia>", FromRepository),
        new GmCommandDefinition(GmCommand.MaxSkills, "maxskills", StaffRole.Admin, "/maxskills", FromRepository),
        new GmCommandDefinition(GmCommand.ResetSkills, "resetskills", StaffRole.Admin, "/resetskills", FromRepository),
        new GmCommandDefinition(GmCommand.PetResetSkills, "petresetskills", StaffRole.Admin, "/petresetskills [slot 1-6]", FromRepository),
        new GmCommandDefinition(GmCommand.Learn, "learn", StaffRole.Admin, "/learn <skill> [level]", FromLua),
        new GmCommandDefinition(GmCommand.Buff, "buff", StaffRole.GameMaster, "/buff <state> [level] [seconds]", FromLua),
        new GmCommandDefinition(GmCommand.Immortal, "immortal", StaffRole.GameMaster, "/immortal [on|off]", FromRepository),
        new GmCommandDefinition(GmCommand.Speed, "speed", StaffRole.GameMaster, "/speed [move speed, 120 base | nothing to reset]",
            FromRepository),
        new GmCommandDefinition(GmCommand.Pk, "pk", StaffRole.GameMaster, "/pk [on|off]", FromRepository),
        new GmCommandDefinition(GmCommand.Home, "home", StaffRole.GameMaster, "/home", FromRepository),
        new GmCommandDefinition(GmCommand.Target, "target", StaffRole.GameMaster, "/target", FromRepository),
        new GmCommandDefinition(GmCommand.Save, "save", StaffRole.GameMaster, "/save", FromLua),
        new GmCommandDefinition(GmCommand.Chaos, "chaos", StaffRole.Admin, "/chaos <amount>", FromRepository),
        new GmCommandDefinition(GmCommand.Rate, "rate", StaffRole.Admin,
            "/rate [<exp|jp|gold|drop|card|all> <multiplier> <duration> | reset [type]]", FromRepository),
        new GmCommandDefinition(GmCommand.Rates, "rates", StaffRole.Player, "/rates", FromRepository),
        new GmCommandDefinition(GmCommand.GameTime, "gametime", StaffRole.Admin, "/gametime [hours offset|0]", FromRepository),
        new GmCommandDefinition(GmCommand.Backup, "backup", StaffRole.Admin, "/backup", FromRepository),
        new GmCommandDefinition(GmCommand.EventState, "event_state", StaffRole.Admin,
            "/event_state [add <state> <level> | remove <state>]", FromLua),
        new GmCommandDefinition(GmCommand.WorldState, "world_state", StaffRole.Admin,
            "/world_state <state> <level> <duration>", FromLua),
        new GmCommandDefinition(GmCommand.EventDrop, "event_drop", StaffRole.Admin,
            "/event_drop [add <item> <total> <duration> | remove <id>]", FromRepository),
        new GmCommandDefinition(GmCommand.EventSupply, "event_supply", StaffRole.Admin,
            "/event_supply [add <item> <gifts> <duration> [min] [max] | remove <id>]", FromRepository),
        new GmCommandDefinition(GmCommand.DungeonRate, "dungeon_rate", StaffRole.Admin,
            "/dungeon_rate [<dungeon> <multiplier> <duration>]", FromRepository),
        new GmCommandDefinition(GmCommand.SetAutoUser, "set_auto_user", StaffRole.GameMaster,
            "/set_auto_user <name> <0|1>", FromLua)
    };

    private static readonly FrozenDictionary<string, GmCommandDefinition> ByName =
        All.ToFrozenDictionary(definition => definition.Name);

    /// <summary>
    /// Resolves a command name for a caller. An unknown name and a privileged command without the
    /// permission both answer false: like NGemity, the server does not reveal that a command exists to
    /// someone who may not use it.
    /// </summary>
    public static bool TryResolve(string name, int permission, out GmCommandDefinition definition)
    {
        if (name != null && ByName.TryGetValue(name, out definition) &&
            GmCommandRules.CanUse(definition, permission))
        {
            return true;
        }

        definition = null;
        return false;
    }

    /// <summary>Whether <paramref name="name"/> is a command at all, whatever the caller's permission.</summary>
    public static bool Exists(string name) => name != null && ByName.ContainsKey(name);

    /// <summary>The commands a caller may use, in table order, for <c>/help</c>.</summary>
    public static IEnumerable<GmCommandDefinition> AvailableTo(int permission) =>
        All.Where(definition => GmCommandRules.CanUse(definition, permission));
}
