using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Navislamia.Game.DataAccess.Entities.Telecaster;
using Navislamia.Game.DataAccess.Repositories.Interfaces;
using Navislamia.Game.Network.Clients;
using Navislamia.Game.Network.Packets;
using Navislamia.Game.Network.Packets.Enums;
using Navislamia.Game.Network.Packets.Game;
using Serilog;

namespace Navislamia.Game.Services;

/// <summary>
/// The commercial storage (item shop) container, derived from the dump because neither reference
/// implements it.
/// <para>
/// What it holds comes from the table <c>PaidItems</c>, which the item shop page writes (<see
/// cref="ItemShop.ItemShopService"/>). A takeout delivers through the ordinary inventory packets and answers
/// <c>TS_SC_RESULT(10005)</c> like the official <c>DB_TakeOutCommercialItem</c>.
/// </para>
/// </summary>
public class CommercialStorageService : ICommercialStorageService
{
    private readonly ILogger _logger = Log.ForContext<CommercialStorageService>();
    private readonly IPaidItemRepository _repository;
    private readonly ICharacterService _characterService;
    private readonly IItemSortCatalog _itemCatalog;
    private readonly IItemUseCatalog _useCatalog;
    private readonly IHiddenVillagePassService _pass;

    /// <summary>
    /// The gate <c>CharacterService</c> and <c>StorageService</c> take too, keyed by character. Every step
    /// of the takeout runs under it. It cannot span the whole sequence: <c>CharacterService.AddItemAsync</c>
    /// takes the very same stripe, and <see cref="CharacterGate"/> is a plain non-reentrant
    /// <c>SemaphoreSlim(1, 1)</c> — holding it across the delivery would deadlock the takeout forever
    /// (reserve).
    /// </summary>
    private readonly CharacterGate _gate;

    public CommercialStorageService(IPaidItemRepository repository, CharacterGate gate,
        ICharacterService characterService, IItemSortCatalog itemCatalog, IItemUseCatalog useCatalog = null,
        IHiddenVillagePassService pass = null)
    {
        _pass = pass;
        _useCatalog = useCatalog;
        _repository = repository;
        _gate = gate;
        _characterService = characterService;
        _itemCatalog = itemCatalog;
    }

    public Task SendInfoAsync(GameClient client) => SendAsync(client, info: true, list: false);

    public Task SendListAsync(GameClient client) => SendAsync(client, info: false, list: true);

    public Task SendContainerAsync(GameClient client) => SendAsync(client, info: true, list: true);

    private async Task SendAsync(GameClient client, bool info, bool list)
    {
        var characterName = client.ConnectionInfo.CharacterName;
        if (string.IsNullOrEmpty(characterName))
        {
            _logger.Warning("Refused to read a commercial storage on {clientTag}: no character in session",
                client.ClientTag);
            return;
        }

        try
        {
            // 10003 first, then 10004, at the position of the world entry sequence.
            var visible = await _gate.RunAsync(characterName, () => _repository.GetVisibleAsync(characterName));
            var emitted = CommercialStorageRules.EmittedRows(visible);
            if (emitted.Length != visible.Length)
            {
                _logger.Warning(
                    "Left {dropped} of {visible} commercial storage rows of {characterName} out of the frame " +
                    "(unaddressable id, unusable code, or over {max} lines)",
                    visible.Length - emitted.Length, visible.Length, characterName,
                    CommercialStorageRules.MaxEntries);
            }

            var entries = CommercialStorageRules.BuildEntries(visible);
            var counters = CommercialStorageRules.BuildCounters(emitted);

            if (info)
            {
                client.Connection.Send(
                    GameCommercialStoragePackets.BuildCommercialStorageInfo(counters.Total, counters.New));
            }

            if (list)
            {
                client.Connection.Send(GameCommercialStoragePackets.BuildCommercialStorageList(entries));
            }

            _logger.Debug("Commercial storage of {characterName}: {total} lines, {new} new", characterName,
                counters.Total, counters.New);
        }
        catch (Exception exception)
        {
            _logger.Error(exception, "Could not read the commercial storage of {characterName}", characterName);

            // The world entry sequence keeps its two frames: empty, exactly what it sent before the container
            // was read, rather than nothing at all.
            if (info) client.Connection.Send(GameCommercialStoragePackets.BuildCommercialStorageInfo(0, 0));
            if (list)
            {
                client.Connection.Send(GameCommercialStoragePackets.BuildCommercialStorageList(
                    Array.Empty<(uint Uid, int Code, ushort Count)>()));
            }
        }
    }

    public async Task HandleTakeoutAsync(GameClient client, GameActionPackets.TakeoutCommercialItemRequest request)
    {
        // One takeout at a time per session: resolve, deliver and consume are three steps that cannot share
        // the character gate (AddItemAsync takes it itself), so a second request arriving meanwhile would
        // resolve the still-full row and deliver it again. It is dropped instead; the client refreshes from
        // the 10003/10004 pair the first one sends.
        var info = client.ConnectionInfo;
        if (Interlocked.CompareExchange(ref info.CommercialTakeoutInProgress, 1, 0) != 0)
        {
            _logger.Debug("Dropped a commercial takeout of row {uid} for {clientTag}: one is already in progress",
                request.Uid, client.ClientTag);
            return;
        }

        try
        {
            await TakeoutAsync(client, request);
        }
        finally
        {
            Volatile.Write(ref info.CommercialTakeoutInProgress, 0);
        }
    }

    private async Task TakeoutAsync(GameClient client, GameActionPackets.TakeoutCommercialItemRequest request)
    {
        var characterName = client.ConnectionInfo.CharacterName;
        if (string.IsNullOrEmpty(characterName))
        {
            _logger.Warning("Refused a commercial item takeout on {clientTag}: no character in session",
                client.ClientTag);
            return;
        }

        // 2. Resolution, read only and owner-scoped: the uid alone never resolves a row.
        var row = await _gate.RunAsync(characterName, () => _repository.ResolveAsync(characterName, request.Uid));
        if (row is null)
        {
            // Not an error: an unknown, foreign or already emptied uid is one and the same answer.
            _logger.Debug("No commercial storage row {uid} for {characterName}: nothing taken", request.Uid,
                characterName);
            Deny(client);
            return;
        }

        // 3. Bounds: the requested quantity carries no bound of its own.
        if (!CommercialStorageRules.TryTakeable(row, request.Count, out var takeable))
        {
            _logger.Debug("Refused a takeout of {count} from row {uid} of {characterName}: 1..{takeable} takeable",
                request.Count, request.Uid, characterName, takeable);
            Deny(client);
            return;
        }

        // 4. The same catalogue guard the /item command uses: an unknown code would persist an item the
        // client cannot render and the stat catalogue cannot read.
        if (!_itemCatalog.Contains(row.ItemCode))
        {
            _logger.Warning("Refused a takeout of unknown item code {code} for {characterName}", row.ItemCode,
                characterName);
            Deny(client);
            return;
        }

        // 5. The goods go to the bag through the ordinary packet of the inventory. A joinable item is one stack; any
        // other comes one unit per item, the official loop over AllocItem(code, 1) (DB_CommercialItemStorage.cpp:296-321).
        var joinable = ItemObtainedNotice.IsJoinable(_useCatalog?.UseFlags(row.ItemCode) ?? 0,
            DataAccess.Entities.Enums.ItemFlag.None);
        var added = new List<ItemEntity>();
        long delivered = 0;
        if (_pass is not null && IsHiddenVillagePass(row.ItemCode) && await _pass.ExtendAsync(client, row.ItemCode, request.Count))
        {
            // The pass opens at once and nothing goes to the bag.
            delivered = request.Count;
        }
        else foreach (var units in CommercialStorageRules.DeliveryStacks(request.Count, joinable))
        {
            var item = await _characterService.AddItemAsync(characterName, row.ItemCode, units);
            if (item is null) break;
            added.Add(item);
            delivered += units;
        }

        if (delivered == 0)
        {
            _logger.Error("Could not add item {code} x{count} of the commercial storage of {characterName}; " +
                          "nothing was taken", row.ItemCode, request.Count, characterName);
            Deny(client);
            return;
        }

        client.SendResult((ushort)GamePackets.TM_CS_TAKEOUT_COMMERCIAL_ITEM, (ushort)ResultCode.Success, row.ItemCode);
        foreach (var packet in GameCharacterPackets.BuildInventory(added.Distinct().ToArray()))
        {
            client.Connection.Send(packet);
        }

        // 6. Consumption: the line keeps its trace, it is never deleted and confirmed is never written. Only what
        // reached the bag is taken off the line.
        var consumed = await _gate.RunAsync(characterName,
            () => _repository.ConsumeAsync(characterName, request.Uid, (ushort)delivered));
        if (consumed.Outcome != CommercialTakeoutOutcome.Consumed)
        {
            // The delivery (5) is not undone: the order keeps the loss on the server's side rather than on
            // the player's, and it is the atomicity assumed here.
            _logger.Error("Item {code} x{count} was handed to {characterName} but its row {uid} could not be " +
                          "consumed ({outcome})", row.ItemCode, delivered, characterName, request.Uid,
                consumed.Outcome);
        }

        // 7. Refresh, then the log of the takeout.
        await SendContainerAsync(client);

        _logger.Debug("{characterName} took {count} of item {code} from the commercial storage (row {uid})",
            characterName, delivered, row.ItemCode, request.Uid);
    }

    private bool IsHiddenVillagePass(int itemCode) => _useCatalog is not null && _useCatalog.TryGetUseFields(itemCode, out var fields)
        && ItemUseRules.IsHiddenVillagePass(fields);

    /// <summary>The official refusal of every failed takeout (DB_CommercialItemStorage.cpp:340, 346).</summary>
    private static void Deny(GameClient client) =>
        client.SendResult((ushort)GamePackets.TM_CS_TAKEOUT_COMMERCIAL_ITEM, (ushort)ResultCode.AccessDenied);
}
