using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Services.Progression;

namespace Navislamia.Game.Services.GmCommands;

/// <summary>
/// The title commands. The 7.3 client has no title window and no title packet: the chat is the only place a player
/// sees their titles, so <c>/titles</c> names them, gives their effects and their progress.
/// </summary>
public partial class GmCommandService
{
    private async Task ShowTitlesAsync(GameClient client, GmCommandDefinition definition, string[] args)
    {
        if (_titles is null) { Reply(client, "Titles are not available."); return; }
        var progress = args.Length == 1 && string.Equals(args[0], "progress", StringComparison.OrdinalIgnoreCase);
        var detail = 0;
        if (args.Length > 1 || args.Length == 1 && !progress
            && !(int.TryParse(args[0], NumberStyles.None, CultureInfo.InvariantCulture, out detail) && detail > 0))
        {
            Usage(client, definition);
            return;
        }

        var catalog = _titles.Catalog;
        var sheet = await _titles.GetSheetAsync(client);
        var info = client.ConnectionInfo;
        if (detail > 0) { ShowTitle(client, catalog, sheet, detail); return; }
        if (progress)
        {
            var underway = sheet.Opened.Where(id => !sheet.Owned.Contains(id)).OrderBy(id => id).ToArray();
            if (underway.Length == 0) { Reply(client, "No title under way."); return; }
            Reply(client, $"Under way ({underway.Length}):");
            foreach (var id in underway)
            {
                var conditions = TitleTexts.Progress(catalog, id, sheet.Counters);
                Reply(client, conditions.Length == 0 ? TitleTexts.Label(catalog, id) : $"{TitleTexts.Label(catalog, id)}: {conditions}");
            }

            return;
        }

        if (sheet.Owned.Count == 0)
        {
            Reply(client, "You own no title yet. /titles progress shows the titles under way.");
            return;
        }

        Reply(client, $"Titles ({sheet.Owned.Count}):");
        foreach (var id in sheet.Owned.OrderBy(id => id))
            Reply(client, $"{TitleTexts.Label(catalog, id)}: {TitleTexts.Effects(catalog?.GetEffects(id))}{Worn(info, id)}");
        Reply(client, "/title <id> wears one, /subtitle <slot> <id> adds a secondary one, /titles <id> details one.");
    }

    private static string Worn(ConnectionInfo info, int id)
    {
        if (info.MainTitleId == id) return " [main]";
        var slot = Array.IndexOf(info.SubTitleIds ?? Array.Empty<int>(), id);
        return slot >= 0 ? $" [secondary {slot + 1}]" : "";
    }

    private void ShowTitle(GameClient client, TitleCatalog catalog, TitleSheet sheet, int id)
    {
        if (catalog is null || !catalog.Titles.ContainsKey(id)) { Reply(client, $"Unknown title {id}."); return; }
        Reply(client, $"{TitleTexts.Label(catalog, id)}, rate {catalog.RateOf(id)}: {TitleTexts.Effects(catalog.GetEffects(id))}.");
        var info = client.ConnectionInfo;
        string state;
        if (sheet.Owned.Contains(id))
        {
            var worn = Worn(info, id);
            state = worn.Length == 0 ? "Owned." : worn == " [main]" ? "Owned, worn as main title."
                : $"Owned, worn as {worn.Trim(' ', '[', ']')} title.";
        }
        else if (sheet.Opened.Contains(id))
        {
            var conditions = TitleTexts.Progress(catalog, id, sheet.Counters, achieve: true);
            state = conditions.Length == 0 ? "Under way." : $"Under way: {conditions}.";
        }
        else
        {
            var conditions = TitleTexts.Progress(catalog, id, sheet.Counters, achieve: false);
            state = conditions.Length == 0 ? "Not opened yet." : $"Not opened yet: {conditions}.";
        }

        Reply(client, state);
    }

    /// <summary>
    /// <c>/granttitle</c> and <c>/revoketitle</c> (ADMIN): an online player below the caller's tier, through
    /// <see cref="FindTarget"/>. A revoked title whose conditions are still met comes back at the next evaluation.
    /// </summary>
    private async Task ChangeTitleAsync(GameClient client, GmCommandDefinition definition, string[] args,
        IEnumerable<GameClient> everyone, bool grant)
    {
        if (args.Length != 2 || !int.TryParse(args[1], NumberStyles.None, CultureInfo.InvariantCulture, out var id) || id <= 0)
        {
            Usage(client, definition);
            return;
        }

        if (_titles is null) { Reply(client, "Titles are not available."); return; }
        var target = FindTarget(client, args[0], everyone);
        if (target is null) { Reply(client, "Player not found."); return; }
        var name = target.ConnectionInfo.CharacterName;
        var label = TitleTexts.Label(_titles.Catalog, id);
        var choice = grant ? await _titles.GrantAsync(target, id) : await _titles.RevokeAsync(target, id);
        Reply(client, (grant, choice) switch
        {
            (true, TitleChoice.Done) => $"{name} now owns {label}.",
            (true, TitleChoice.AlreadyOwned) => $"{name} already owns {label}.",
            (false, TitleChoice.Done) => $"{name} no longer owns {label}. It comes back if its conditions are still met.",
            (false, TitleChoice.NotOwned) => $"{name} does not own {label}.",
            _ => $"{label} is not available."
        });
        if (choice == TitleChoice.Done)
            _auditLog.Warning("{Caller} {Action} title {Title} of {Target}", client.ConnectionInfo.CharacterName,
                grant ? "granted" : "revoked", id, name);
    }
}
