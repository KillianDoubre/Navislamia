using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Game;

namespace Navislamia.Game.Services.GmCommands;

public partial class GmCommandService
{
    private async Task<bool> RunOfficialAsync(GameClient client, GmCommandDefinition definition,
        GmCommandLine line, IEnumerable<GameClient> everyone)
    {
        var info = client.ConnectionInfo;
        var args = line.Args;
        GameClient Find(string name) => FindTarget(client, name, everyone);
        switch (definition.Command)
        {
            case GmCommand.CShop:
                // onOpenItemShop (GameMessage.cpp:5061): the client asks with /cshop, only when started with /cash.
                _itemShop?.OpenShop(client);
                return true;

            case GmCommand.CStorage:
                // onOpenCommercialItemStorage (GameMessage.cpp:5054): the list alone, the Item Box window asks for it.
                if (_commercialStorage is not null) await _commercialStorage.SendListAsync(client);
                return true;

            case GmCommand.Cash:
                if (_itemShop is null) { Reply(client, "The Item Shop is closed."); return true; }
                Reply(client, $"Item Shop points: {ItemShop.ItemShopPages.Points(await _itemShop.GetPointsAsync(info.AccountId))}");
                return true;

            case GmCommand.AddCash:
                if (args.Length is < 1 or > 2 || !long.TryParse(args[0], NumberStyles.AllowLeadingSign,
                        CultureInfo.InvariantCulture, out var points) || points == 0)
                { Usage(client, definition); return true; }
                if (_itemShop is null) { Reply(client, "The Item Shop is closed."); return true; }
                var payee = args.Length == 2 ? Find(args[1]) : client;
                if (payee is null) { Reply(client, "Player not found."); return true; }
                var balance = await _itemShop.AddPointsAsync(payee.ConnectionInfo.AccountId, points);
                if (balance is null) { Reply(client, "The balance cannot go below zero or past its ceiling."); return true; }
                Reply(client, $"{payee.ConnectionInfo.CharacterName}: {ItemShop.ItemShopPages.Points(balance.Value)} points.");
                if (payee != client)
                {
                    payee.Connection.Send(GameChatPackets.BuildChat(SystemSender,
                        (byte)Network.Packets.Enums.ChatType.System,
                        $"Item Shop points: {ItemShop.ItemShopPages.Points(balance.Value)}"));
                }

                return true;

            case GmCommand.ChangeName:
                if (args.Length != 1) { Usage(client, definition); return true; }
                await new CharacterRenamer(_characterService, _auctions, _parties, _guildService, _friends)
                    .RenameAsync(client, args[0]);
                return true;

            case GmCommand.BlockChat:
                if (args.Length is < 1 or > 2) { Usage(client, definition); return true; }
                var blocked = Find(args[0]);
                if (blocked is null) { Reply(client, "Player not found."); return true; }
                if (args.Length == 1)
                { Reply(client, $"Chat block: {blocked.ConnectionInfo.ChatBlockRemaining(ServerClock.Now)} seconds."); return true; }
                if (!int.TryParse(args[1], out var minutes) || minutes is < 0 or > 144000)
                { Usage(client, definition); return true; }
                var blockedName = blocked.ConnectionInfo.CharacterName; var blockedHandle = blocked.ConnectionInfo.CharacterHandle;
                if (!await _characterService.SaveChatBlockTimeAsync(blockedName, minutes * 60))
                { Reply(client, "Chat block save failed."); return true; }
                if (blocked.ConnectionInfo.CharacterName != blockedName || blocked.ConnectionInfo.CharacterHandle != blockedHandle) return true;
                blocked.ConnectionInfo.ChatBlockUntil = minutes == 0 ? 0 : unchecked(ServerClock.Now + (uint)(minutes * 6000));
                Reply(client, $"Chat block: {blockedName}, {minutes} minutes.");
                return true;

            case GmCommand.CheckAutoUser:
                if (args.Length != 1) { Usage(client, definition); return true; }
                var checkedPlayer = Find(args[0]);
                Reply(client, checkedPlayer is null ? "Player not found." : $"auto_user: {(checkedPlayer.ConnectionInfo.AutoUsed ? 1 : 0)}");
                return true;

            case GmCommand.ForceWarp:
                if (args.Length == 1)
                {
                    var destination = Find(args[0]);
                    if (destination is null) { Reply(client, "Player not found."); return true; }
                    var p = destination.ConnectionInfo.PositionAt(ServerClock.Now);
                    _warpService.Warp(client, p.X, p.Y, destination.ConnectionInfo.Layer);
                }
                else if (args.Length is 2 or 3
                    && float.TryParse(args[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var x)
                    && float.TryParse(args[1], NumberStyles.Float, CultureInfo.InvariantCulture, out var y)
                    && float.IsFinite(x) && float.IsFinite(y) && x >= 0 && y >= 0)
                {
                    var victim = args.Length == 2 ? client : Find(args[2]);
                    if (victim is null) { Reply(client, "Player not found."); return true; }
                    _warpService.Warp(victim, x, y);
                }
                else Usage(client, definition);
                return true;

            case GmCommand.Invisible:
                if (args.Length == 0) { Reply(client, $"Invisible : {(info.IsInvisible ? "true" : "false")}"); return true; }
                if (args.Length != 1 || args[0] is not ("1" or "2")) { Usage(client, definition); return true; }
                info.IsInvisible = args[0] == "1";
                if (info.IsInvisible) _combatService.DropAggro(client);
                client.SendActorStatus();
                return true;

            case GmCommand.Kick:
                if (args.Length != 1) { Usage(client, definition); return true; }
                var kicked = Find(args[0]);
                if (kicked is null) Reply(client, "Player not found.");
                else kicked.Connection.Disconnect(); // existing disconnect owns saving and world cleanup
                return true;

            case GmCommand.Rebirth:
                if (args.Length != 0) { Usage(client, definition); return true; }
                _resurrection?.Rebirth(client);
                return true;

            case GmCommand.Revive:
                if (args.Length > 1) { Usage(client, definition); return true; }
                if (_resurrection is null) { Reply(client, "Resurrection is not available."); return true; }
                var revived = args.Length == 1 ? Find(args[0]) : client;
                if (revived is null) { Reply(client, "Player not found."); return true; }
                if (IsAlive(revived.ConnectionInfo))
                {
                    Reply(client, revived == client
                        ? "You are already alive."
                        : $"{revived.ConnectionInfo.CharacterName} is already alive.");
                    return true;
                }

                _resurrection.Rebirth(revived);
                if (revived == client)
                {
                    Reply(client, "Revived.");
                }
                else
                {
                    Reply(client, $"Revived {revived.ConnectionInfo.CharacterName}.");
                    revived.Connection.Send(GameChatPackets.BuildChat(SystemSender,
                        (byte)Network.Packets.Enums.ChatType.System, "You have been revived."));
                }

                return true;

            case GmCommand.Lv:
                if (args.Length != 1 || !int.TryParse(args[0], out var level) || level < 1
                    || level > _levelingService.MaxLevel) { Usage(client, definition); return true; }
                if (!_levelingService.SetLevel(client, level)) Reply(client, "Level curve unavailable.");
                return true;
            case GmCommand.SetRole:
                await SetRoleAsync(client, definition, args, everyone);
                return true;
            case GmCommand.GrantTitle:
            case GmCommand.RevokeTitle:
                await ChangeTitleAsync(client, definition, args, everyone, definition.Command == GmCommand.GrantTitle);
                return true;
            default: return false;
        }
    }

    /// <summary>
    /// <c>/setrole &lt;name&gt; &lt;player|mod|gm|admin&gt;</c>, an ADMIN's tool: it changes the role of a player of a
    /// lower tier, online or not, up to GM. The ADMIN role is granted from the server console only
    /// (<c>DevConsole --set-role</c>), and nobody changes their own role, so no command can lock the staff out or
    /// make a second ADMIN. The database is written first; an online session follows, with its <c>permission</c>
    /// property and its status, and is told in its system line.
    /// </summary>
    private async Task SetRoleAsync(GameClient client, GmCommandDefinition definition, string[] args,
        IEnumerable<GameClient> everyone)
    {
        var caller = client.ConnectionInfo;
        if (args.Length != 2 || !StaffRoles.TryParse(args[1], out var role)) { Usage(client, definition); return; }
        if (role == StaffRole.Admin) { Reply(client, "The ADMIN role is granted from the server console only."); return; }
        if (string.Equals(args[0], caller.CharacterName, StringComparison.OrdinalIgnoreCase))
        { Reply(client, "You cannot change your own role."); return; }

        var online = FindOnline(args[0], everyone);
        var name = online?.ConnectionInfo.CharacterName ?? args[0];
        var current = online is not null ? online.ConnectionInfo.CharacterPermission
            : await _characterService.GetPermissionAsync(name);
        if (current is null || !StaffRoles.CanTarget(caller.CharacterPermission, current.Value))
        { Reply(client, "Player not found."); return; }

        var permission = (int)role;
        if (!await _characterService.SavePermissionAsync(name, permission)) { Reply(client, "Role save failed."); return; }

        // Looked up again after the save: a character that entered the world meanwhile read the old value.
        var session = FindOnline(name, everyone);
        if (session is not null) ApplyRole(session, permission);

        Reply(client, $"{name} is now {StaffRoles.Name(role)}.");
        _auditLog.Warning("{account} {caller} set the role of {target} from {from} to {to}", caller.AccountName,
            caller.CharacterName, name, current.Value, permission);
    }

    /// <summary>A role just written, in the session it concerns: the commands, the powers, the look, and the player told.</summary>
    private void ApplyRole(GameClient session, int permission)
    {
        var info = session.ConnectionInfo;
        // The other of /setrole and StaffRoleWatch was first.
        if (info.CharacterPermission == permission) return;
        info.CharacterPermission = permission;
        TakePowersBack(session);
        session.Connection.Send(GameStatPackets.BuildProperty(info.CharacterHandle, "permission", permission));
        session.SendActorStatus();
        session.Connection.Send(GameChatPackets.BuildChat(SystemSender, (byte)Network.Packets.Enums.ChatType.System,
            $"Your role is now {StaffRoles.Name(StaffRoles.Of(permission))}."));
    }

    public async Task RefreshRolesAsync(IEnumerable<GameClient> everyone)
    {
        var staff = everyone.Select(client => (Client: client, Info: client.ConnectionInfo))
            .Select(one => (one.Client, one.Info, Handle: one.Info.CharacterHandle, Name: one.Info.CharacterName))
            .Where(one => one.Handle != 0 && one.Name is not null && one.Info.CharacterPermission != 0).ToArray();
        if (staff.Length == 0) return;
        // One read for all of them; only a role that changed is read again, in its turn with whoever writes it.
        var stored = await _characterService.GetPermissionsAsync(staff.Select(one => one.Name).ToArray());
        foreach (var (client, info, handle, name) in staff)
        {
            if (!stored.TryGetValue(name, out var role) || role == info.CharacterPermission) continue;
            await PeriodicLoop.StepAsync("staff-roles", () => _characterService.RefreshPermissionAsync(name, permission =>
            {
                // Gone to the lobby, or back with another character, while the row was read.
                if (info.CharacterHandle != handle || info.CharacterPermission == permission) return;
                _auditLog.Warning("{account} {name} goes from {from} to {to}, changed outside the game", info.AccountName, name,
                    info.CharacterPermission, permission);
                ApplyRole(client, permission);
            }));
        }
    }

    /// <summary>
    /// What a lost role had switched on: the commands that switch it off are gone with the role, and it would last until
    /// the player leaves.
    /// </summary>
    private void TakePowersBack(GameClient client)
    {
        var info = client.ConnectionInfo;
        bool Lost(GmCommand command) =>
            !GmCommandRules.CanUse(GmCommandCatalog.All.First(definition => definition.Command == command), info.CharacterPermission);

        if (Lost(GmCommand.Immortal)) info.IsImmortal = false;
        // The caller sends the status, which shows the player again.
        if (Lost(GmCommand.Invisible)) info.IsInvisible = false;
        if (info.MoveSpeedOverride is not null && Lost(GmCommand.Speed))
        {
            info.MoveSpeedOverride = null;
            SendStats(client);
        }
    }

    private static GameClient FindOnline(string name, IEnumerable<GameClient> everyone) =>
        everyone.FirstOrDefault(c => c.ConnectionInfo.CharacterHandle != 0
            && string.Equals(c.ConnectionInfo.CharacterName, name, StringComparison.OrdinalIgnoreCase));
    /// <summary>
    /// The player a staff command names, by name in any case. A player of the caller's tier or above answers like
    /// an absent one (<see cref="StaffRoles.CanTarget"/>), so a command can neither act on a superior nor reveal
    /// that one is online; the caller may always name themselves. Every command that names a player goes here.
    /// </summary>
    private static GameClient FindTarget(GameClient caller, string name, IEnumerable<GameClient> everyone)
    {
        var target = everyone.Append(caller).FirstOrDefault(c => c.ConnectionInfo.CharacterHandle != 0
            && string.Equals(c.ConnectionInfo.CharacterName, name, StringComparison.OrdinalIgnoreCase));
        return target is null || target == caller
            || StaffRoles.CanTarget(caller.ConnectionInfo.CharacterPermission, target.ConnectionInfo.CharacterPermission)
            ? target : null;
    }
}

/// <summary>The checks and lines of <c>StructPlayer::ChangeName</c> and <c>DB_ChangeCharacterName</c>.</summary>
public static class NameChangeRules
{
    public const string Invalid = "@128", SameName = "@118", AlreadyChanged = "@130", Taken = "@18", Success = "@131";

    /// <summary>The checks before the database, in the official order; null when the name may be tried.</summary>
    public static string Check(string current, string requested, string reformatted)
    {
        if (string.IsNullOrEmpty(requested) || requested.Length is < 4 or > 18 || !CharacterNameRules.Valid(requested))
            return Invalid;
        if (requested == current) return SameName;
        // GameRule::ReformatName: the name the rules would write, offered back with @734.
        return !string.IsNullOrEmpty(reformatted) && reformatted != requested ? $"@734\v#@correct_name@#\v{reformatted}" : null;
    }

    /// <summary>The database's refusals: a banned word is @128, a second change @130, anything else @18.</summary>
    public static string Refusal(ResultCode code) => code switch
    {
        ResultCode.InvalidText => Invalid,
        ResultCode.AccessDenied => AlreadyChanged,
        _ => Taken
    };
}
